"""Exercise the isolated Host + exact plugin through a private, four-port KnotLinkService build."""
import argparse
import contextlib
import gzip
import hashlib
import json
import os
from pathlib import Path
import socket
import struct
import subprocess
import time
import uuid


def read_exact(sock, size):
    data = bytearray()
    while len(data) < size:
        part = sock.recv(size - len(data))
        if not part:
            raise EOFError("peer closed before reply")
        data.extend(part)
    return bytes(data)


def call(port, instance, command, body):
    rid = str(uuid.uuid4())
    request = dict(v=3, rid=rid, instanceId=instance, type=command, body=body)
    wire = json.dumps(request, ensure_ascii=False).replace("&", r"\u0026").encode("utf-8")
    data = ("frmc3-q." + instance + "&*&").encode() + wire
    with socket.create_connection(("127.0.0.1", port), timeout=5) as sock:
        sock.sendall(b"KK\x00\x02" + struct.pack(">I", len(data)) + data)
        if read_exact(sock, 4) != b"KK\x00\x02":
            raise ValueError("unexpected frame")
        length, = struct.unpack(">I", read_exact(sock, 4))
        if not 0 < length <= 262144:
            raise ValueError("invalid reply length")
        reply = json.loads(read_exact(sock, length))
    assert reply["rid"] == rid and reply["instanceId"] == instance
    return reply


def run(args):
    ports = json.loads(args.ports.read_text())
    ports = [ports[str(p)] for p in (6370, 6372, 6376, 6378)]
    if len(set(ports)) != 4 or any(not 49152 <= p <= 65535 for p in ports):
        raise ValueError("use a broker built with four distinct private ports")
    with contextlib.ExitStack() as sockets:
        for port in ports:
            sockets.enter_context(socket.socket()).bind(("127.0.0.1", port))
    root = args.output.resolve()
    root.mkdir(parents=True, exist_ok=False)
    source = root / "seed"
    source.mkdir()
    (source / "level.dat").write_bytes(gzip.compress(b"\x0a\x00\x00\x0a\x00\x04Data\x03\x00\x0bDataVersion\x00\x00\x0e\x99\x00\x00"))
    (source / "session.lock").touch()
    (source / "marker.txt").write_text("before", encoding="utf-8")
    work = root / "work"
    request_file = root / "request.json"
    request_file.write_text(json.dumps(dict(Workspace=str(work), Phase="capture", Package=str(args.plugin.resolve()),
        PackageSha256=hashlib.sha256(args.plugin.read_bytes()).hexdigest(), SevenZip=str(args.sevenzip.resolve()),
        Source=str(source), SourceId=str(uuid.uuid4()), Encrypted=False, Incremental=False, InteropPorts=ports)))
    children = []
    try:
        with (root / "broker.log").open("wb") as log:
            children.append(subprocess.Popen([str(args.broker.resolve())], cwd=root, stdout=log, stderr=log,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)))
        children.append(subprocess.Popen([str(args.host.resolve()), "--native-artifact-acceptance", str(request_file)],
            cwd=args.host.resolve().parent, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)))
        deadline = time.monotonic() + 60
        while not (endpoints := list((work / "interop/endpoints").glob("*.json"))):
            if any(p.poll() is not None for p in children) or time.monotonic() > deadline:
                raise RuntimeError("isolated fixture failed to publish its endpoint; see " + str(work))
            time.sleep(.1)
        descriptor = json.loads(endpoints[0].read_text(encoding="utf-8-sig"))
        instance = descriptor["instanceId"]
        def query(command, body):
            reply = call(ports[2], instance, command, body)
            assert reply["ok"], (command, reply)
            return reply["body"]
        hello = query("hello", {})
        assert hello["pluginState"] == "active" and hello["minecraftInterop"] == "ready"
        session = str(uuid.uuid4())
        world = work / "source"
        binding = dict(sessionId=session, environment="integrated", worldRoot=str(world))
        target, = query("match", binding)["targets"]
        assert target["scope"] == "world"
        unrelated = root / "other-world"
        unrelated.mkdir()
        assert query("match", dict(binding, worldRoot=str(unrelated)))["targets"] == []
        target_ref = target["targetRef"]
        bound = query("bind", dict(binding, targetRef=target_ref))
        peer = dict(sessionId=session, bindingId=bound["bindingId"])
        visited = []
        finished = []
        def operate(kind, options, game_lock):
            op = str(uuid.uuid4())
            submit = dict(peer, operationId=op, admissionRef=query("hello", {})["admissionRef"],
                          kind=kind, targetRef=target_ref, options=options)
            query("submit", submit)
            query("submit", submit)  # Lost first ACK, same intent.
            if kind == "backup":
                conflict = dict(submit, options=dict(options, comment="different intent"))
                assert call(ports[2], instance, "submit", conflict)["error"]["code"] == "request_conflict"
            limit = time.monotonic() + 95
            while time.monotonic() < limit:
                snap = query("get", dict(operationId=op, sessionId=session))
                if snap["state"] in {"finished", "unresolved"}:
                    assert snap["state"] == "finished" and snap["result"]["outcome"] == "succeeded", snap
                    finished.append((op,snap["result"]))
                    return snap["result"]
                step = snap.get("step")
                if step:
                    req = dict(operationId=op, sessionId=session, stepId=step["stepId"])
                    query("step", dict(req, verb="claim"))
                    k = step["kind"]
                    if k == "saveAndExit":
                        game_lock.close()
                    ack = dict(req, verb="ack", outcome={"saveAndFreeze":"frozen","thaw":"thawed",
                                                        "saveAndExit":"released","open":"opened"}[k])
                    if k == "thaw":
                        ack["continuous"] = True
                    query("step", ack)
                    query("step", ack)  # A repeated acknowledgement cannot run another world action.
                    visited.append(k)
                time.sleep(.05)
            raise TimeoutError(kind)
        with (world / "session.lock").open("rb") as game_lock:
            first = operate("backup", {"comment": "岩&*&矿"}, game_lock)
            assert first["effect"] == "created", first
            protected = operate("backup", {"protect":True}, game_lock)
            assert protected["important"] and protected["backupRef"]
            assert query("catalog",dict(view="importance",targetRef=target_ref,backupRef=protected["backupRef"]))["important"]
            (world / "marker.txt").write_text("after", encoding="utf-8")
            restored = operate("restore", {"backupRef":first["backupRef"]}, game_lock)
            assert restored["backupRef"] == first["backupRef"]
        assert (world / "marker.txt").read_text(encoding="utf-8") == "before"
        assert visited.count("saveAndExit") == 1 and visited.count("open") == 1, visited
        assert visited.count("saveAndFreeze") == visited.count("thaw") >= 2, visited
        (work / "interop.done").touch()
        assert children[-1].wait(timeout=20) == 0
        (work / "interop.done").unlink()
        request = json.loads(request_file.read_text())
        request["Phase"] = "reopen"
        request_file.write_text(json.dumps(request))
        children.append(subprocess.Popen([str(args.host.resolve()), "--native-artifact-acceptance", str(request_file)],
            cwd=args.host.resolve().parent, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)))
        deadline = time.monotonic() + 60
        while not (endpoints := list((work / "interop/endpoints").glob("*.json"))):
            if children[-1].poll() is not None or time.monotonic() >= deadline:
                raise RuntimeError("Host did not republish its endpoint on restart")
            time.sleep(.1)
        descriptor = json.loads(endpoints[0].read_text(encoding="utf-8-sig"))
        assert descriptor["instanceId"] != instance and descriptor["domainId"] == hello["domainId"]
        instance = descriptor["instanceId"]
        for op, result in finished:
            assert query("get", {"operationId":op})["result"] == result
        (work / "interop.done").touch()
        assert children[-1].wait(timeout=20) == 0
        print("PASS Host + exact MineRewind: binding, duplicate/conflicting submissions, backup, protection, restore, reopen, and receipts after restart.", visited)
    finally:
        for p in reversed(children):
            if p.poll() is None:
                p.terminate()
                p.wait(timeout=10)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("host", "broker", "ports", "plugin", "sevenzip", "output"):
        parser.add_argument("--" + arg, type=Path, required=True)
    run(parser.parse_args())
