"""Exercise the isolated Host + exact plugin through a private, four-port KnotLinkService build."""
import argparse
import contextlib
import gzip
import hashlib
import json
from pathlib import Path
import socket
import sqlite3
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


def create_fixture(args, root, ports, hotkey_mode=None):
    source = root / "seed"
    source.mkdir()
    (source / "level.dat").write_bytes(gzip.compress(b"\x0a\x00\x00\x0a\x00\x04Data\x03\x00\x0bDataVersion\x00\x00\x0e\x99\x00\x00"))
    (source / "session.lock").touch()
    (source / "marker.txt").write_text("before", encoding="utf-8")
    work = root / "work"
    request_file = root / "request.json"
    request_file.write_text(json.dumps(dict(Workspace=str(work), Phase="capture", Package=str(args.plugin.resolve()),
        PackageSha256=hashlib.sha256(args.plugin.read_bytes()).hexdigest(), SevenZip=str(args.sevenzip.resolve()),
        Source=str(source), SourceId=str(uuid.uuid4()), Encrypted=False, Incremental=hotkey_mode == "history",
        InteropPorts=ports, InteropHotkeyMode=hotkey_mode, InteropVerifyRestoreSafetySnapshot=hotkey_mode is None)))
    return work, request_file


def start_host(args, request_file, children):
    process = subprocess.Popen([str(args.host.resolve()), "--native-artifact-acceptance", str(request_file)],
        cwd=args.host.resolve().parent, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    children.append(process)
    return process


def wait_for_file(path, process):
    deadline = time.monotonic() + 60
    while not path.is_file():
        if process.poll() is not None or time.monotonic() >= deadline:
            raise RuntimeError("Host did not produce " + str(path))
        time.sleep(.05)
    return json.loads(path.read_text(encoding="utf-8-sig"))


def wait_for_endpoint(work, process):
    deadline = time.monotonic() + 60
    while not (endpoints := list((work / "interop/endpoints").glob("*.json"))):
        if process.poll() is not None or time.monotonic() >= deadline:
            raise RuntimeError("isolated fixture failed to publish its endpoint; see " + str(work))
        time.sleep(.05)
    return json.loads(endpoints[0].read_text(encoding="utf-8-sig"))


def expect_event(evidence, event, **fields):
    expected = dict(fields, event=event)
    for line in evidence["Events"]:
        values = dict(part.strip().split("=", 1) for part in line.split(";") if "=" in part)
        if all(values.get(key) == value for key, value in expected.items()):
            return values
    raise AssertionError((expected, evidence["Events"]))


def copy_payload(work):
    target = work / "backup/source"
    assert target.is_dir(), target
    files = {}
    for path in target.rglob("*"):
        stat = path.stat()
        files[path.relative_to(target).as_posix()] = (
            stat.st_ino, stat.st_mtime_ns,
            hashlib.sha256(path.read_bytes()).hexdigest() if path.is_file() else None,
        )
    return files


def copy_inventory(work, operation_id=None, *, discarded=False):
    database, = work.glob("appdata/**/folder-copies/*/state.sqlite")
    with contextlib.closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)) as connection:
        baseline = connection.execute("SELECT owner, source_identity, boundary, last_complete FROM binding").fetchall()
        published = connection.execute("SELECT * FROM entry ORDER BY slot, key").fetchall()
        intents = connection.execute("SELECT * FROM intent").fetchall()
        if operation_id is not None:
            phase = connection.execute("SELECT phase, installed FROM source_run WHERE run=?", (uuid.UUID(operation_id).hex,)).fetchone()
            assert phase == (("discarded-capture", 0) if discarded else None), phase
    return baseline, published, intents


def signal_fixture(path, value):
    command = path.with_suffix(".tmp")
    command.write_text(value, encoding="utf-8")
    command.replace(path)


def invoke_hotkey(work, process, query, binding, peer, case, *, before_thaw=None):
    result_file = work / "hotkey-result.json"
    result_file.unlink(missing_ok=True)
    trigger = {"direct": "direct", "prefer-save-failed": "prefer", "cancel-copy": "cancel-copy"}.get(case, "global")
    signal_fixture(work / "hotkey-command", trigger)

    steps = []
    operation = None
    second_peer = None
    interrupted_stage = {"no-claim": "claim", "no-ack": "ack", "cancel-copy": "claim"}.get(case)
    save_failed = case in ("save-failed", "prefer-save-failed")
    deadline = time.monotonic() + 90
    while time.monotonic() < deadline and process.poll() is None:
        if peer is not None and operation is None and (pending := query("sync", peer)["operations"]):
            item, = pending
            operation = item["operationId"]
        state = query("get", dict(operationId=operation, sessionId=peer["sessionId"])) if operation else None
        if state and (step := state.get("step")) and (not steps or step["stepId"] != steps[-1][1]):
            kind = step["kind"]
            step_id = step["stepId"]
            assert step["sessionId"] == peer["sessionId"] and step["targetRef"] == binding["targetRef"], step
            req = dict(operationId=operation, sessionId=peer["sessionId"], stepId=step_id)
            if interrupted_stage is not None:
                assert not steps and kind == "saveAndFreeze", step
            if interrupted_stage != "claim":
                claimed = query("step", dict(req, verb="claim"))
                assert claimed["stepId"] == step_id and claimed["kind"] == kind, claimed
            if interrupted_stage is not None:
                if case == "cancel-copy":
                    signal_fixture(work / "hotkey-cancel", operation)
                ack = None
            elif kind == "saveAndFreeze":
                assert not steps, steps
                if case == "ambiguous-thaw":
                    second = dict(binding, sessionId=str(uuid.uuid4()))
                    second_peer = dict(sessionId=second["sessionId"], bindingId=query("bind", second)["bindingId"])
                outcome = "failed" if save_failed else "frozen"
                if outcome == "frozen":
                    (work / "source/marker.txt").write_text("saved by the simulated game: " + case, encoding="utf-8")
                ack = dict(req, verb="ack", outcome=outcome)
            else:
                assert kind == "thaw" and len(steps) == 1 and step["releasesStepId"] == steps[0][1], step
                ack = dict(req, verb="ack", outcome="thawed", continuous=case != "discontinuous")
                if case == "initial":
                    query("step", dict(ack, sessionId=str(uuid.uuid4())), error="step_expired")
                    original = query("get", dict(operationId=operation, sessionId=peer["sessionId"]))
                    assert original["step"]["stepId"] == step_id and original["step"]["status"] == "claimed", original
                if before_thaw is not None:
                    assert copy_payload(work) == before_thaw, "FolderCopy installed bytes before continuous thaw"
            if ack is not None:
                query("step", ack)
                query("step", ack)
            steps.append((kind, step_id))

        if not result_file.is_file():
            time.sleep(.05)
            continue
        evidence = wait_for_file(result_file, process)
        if case in ("direct", "no-active-world"):
            assert state is None and not steps, state
            assert not any("event=minecraft.backup.registration" in line and "outcome=registered" in line
                           for line in evidence["Events"]), evidence
            if case == "no-active-world":
                expect_event(evidence, "minecraft.hotkey", stage="target_selection",
                             reason="minerewind.command_active_world_not_found", outcome="Blocked")
            return None, evidence
        if case in ("no-binding", "unsupported-peer"):
            assert state is None and not steps, state
            operation = evidence["Task"]["OperationId"]
            expect_event(evidence, "operation.completed", type="Backup")
            expect_event(evidence, "minecraft.backup.registration", outcome="no_binding" if peer is None else "registered")
            rejection = expect_event(evidence, "minecraft.backup.step-rejected", stepKind="saveAndFreeze",
                                     reason="no_work" if peer is None else "unsupported_option")
            if peer is None:
                query("get", dict(operationId=rejection["operationId"]), error="result_unknown")
                assert evidence["Task"]["IsSuccess"] and evidence["Receipt"]["Outcome"] == "Warning", evidence
                completed = expect_event(evidence, "operation.completed", type="Backup", outcome="SuccessWithWarnings")
                assert "minerewind.consistency_raw_source" in completed["warningCodes"].split(","), completed
            else:
                state = query("get", dict(operationId=operation, sessionId=peer["sessionId"]))
                assert state["state"] == "finished" and state["result"]["outcome"] == "failed" and state["result"]["updatedFiles"] == 0, state
            return state, evidence
        assert operation is not None, ("global hotkey never published a bound step", evidence)
        state = query("get", dict(operationId=operation, sessionId=peer["sessionId"]))
        assert state["state"] == "finished", state
        if interrupted_stage == "claim":
            query("sync", peer, error="stale_binding")
        else:
            assert not query("sync", peer)["operations"], "finished hotkey left pending work"
        if second_peer is not None:
            assert not query("sync", second_peer)["operations"], "thaw was offered to the second session"
            query("leave", second_peer)
        expect_event(evidence, "operation.completed", type="Backup")
        expect_event(evidence, "minecraft.backup.registration", operationId=operation, outcome="registered")
        expected_steps = ["saveAndFreeze"]
        if interrupted_stage is None and not save_failed and case != "ambiguous-thaw":
            expected_steps.append("thaw")
        assert [kind for kind, _ in steps] == expected_steps, steps
        save_step = dict(operationId=operation, stepId=steps[0][1], stepKind="saveAndFreeze")
        if interrupted_stage is not None:
            expect_event(evidence, "minecraft.backup.step", **save_step, stage=interrupted_stage,
                         outcome="cancelled" if case == "cancel-copy" else "expired")
            if interrupted_stage == "ack":
                expect_event(evidence, "minecraft.backup.step", **save_step, stage="claim", outcome="accepted")
            query("step", dict(operationId=operation, stepId=steps[0][1], sessionId=peer["sessionId"],
                               verb="ack", outcome="frozen"), error="step_expired")
            assert query("get", dict(operationId=operation, sessionId=peer["sessionId"])) == state
        else:
            expect_event(evidence, "minecraft.backup.step", **save_step, stage="ack", outcome="failed" if save_failed else "frozen")
        if case == "ambiguous-thaw":
            expect_event(evidence, "minecraft.backup.step-rejected", operationId=operation, stepKind="thaw", reason="target_ambiguous")
        elif len(expected_steps) == 2:
            expect_event(evidence, "minecraft.backup.step", operationId=operation, stepKind="thaw",
                         stage="ack", outcome="thawed", continuous=str(case != "discontinuous").lower())
        return state, evidence

    raise TimeoutError("the hotkey fixture did not finish: " + str(work))


def check_hotkey(args, root, ports, children, mode):
    root = root / mode
    root.mkdir()
    work, request = create_fixture(args, root, ports, mode)
    process = start_host(args, request, children)
    instance = wait_for_endpoint(work, process)["instanceId"]
    baseline = wait_for_file(work / "hotkey-ready.json", process)

    def query(command, body, *, error=None):
        response = call(ports[2], instance, command, body)
        if error is not None:
            assert not response["ok"] and response["error"]["code"] == error, (command, response)
            return None
        assert response["ok"], (command, response)
        return response["body"]

    hello = query("hello", {})
    assert hello["pluginState"] == "active" and hello["minecraftInterop"] == "ready", hello
    copy = mode == "folder-copy"
    if copy:
        assert "folderCopy" in hello["capabilities"], hello
    world = work / "source"
    binding = dict(sessionId=str(uuid.uuid4()), environment="integrated", worldRoot=str(world))
    target, = query("match", binding)["targets"]
    assert target["scope"] == "world", target
    binding["targetRef"] = target["targetRef"]
    if copy:
        binding["folderCopy"] = True
    peer = dict(sessionId=binding["sessionId"], bindingId=query("bind", binding)["bindingId"])
    results = {}

    def invoke(case, before_thaw=None):
        state, observed = invoke_hotkey(work, process, query, binding, peer, case, before_thaw=before_thaw)
        results[case] = dict(snapshot=state, observation=observed)
        (work / "hotkey-cases.json").write_text(json.dumps(results, indent=2), encoding="utf-8")
        return state, observed

    with (world / "session.lock").open("rb"):
        if copy:
            frozen = copy_payload(work)
            result, observed = invoke("initial", before_thaw=frozen)
            copy_result = result["result"]
            assert copy_result["outcome"] == "succeeded" and copy_result["effect"] == "copied", copy_result
            assert copy_result["updatedFiles"] > 0 and "backupRef" not in copy_result, copy_result
            assert observed["Task"]["OperationId"] == result["operationId"] and observed["Task"]["IsSuccess"], observed
            assert (work / "backup/source/marker.txt").read_text(encoding="utf-8") == "saved by the simulated game: initial"

            published = copy_payload(work)
            inventory = copy_inventory(work)
            for case in ("discontinuous", "ambiguous-thaw"):
                failure, observed = invoke(case, before_thaw=published)
                assert failure["result"]["outcome"] == "failed" and failure["result"]["updatedFiles"] == 0, failure
                assert observed["Receipt"]["Outcome"] == "Failed", observed
                assert copy_payload(work) == published, case
                assert copy_inventory(work, failure["operationId"], discarded=True) == inventory, case
            canceled, observed = invoke("cancel-copy")
            assert canceled["result"]["outcome"] == "cancelled" and canceled["result"]["updatedFiles"] == 0, canceled
            assert observed["Receipt"]["Outcome"] == "Canceled", observed
            assert copy_payload(work) == published and copy_inventory(work, canceled["operationId"]) == inventory

            slot = work / "backup/source"
            slot_identity = slot.stat().st_ino
            marker = "disk progress with no linked game"
            (world / "marker.txt").write_text(marker, encoding="utf-8")
            peer = None
            _, observed = invoke("no-binding")
            assert slot.stat().st_ino == slot_identity and (slot / "marker.txt").read_text(encoding="utf-8") == marker
            assert copy_inventory(work)[0][0][:2] == inventory[0][0][:2]
            published = copy_payload(work)
            inventory = copy_inventory(work)

            legacy_binding = dict(binding, sessionId=str(uuid.uuid4()))
            del legacy_binding["folderCopy"]
            peer = dict(sessionId=legacy_binding["sessionId"], bindingId=query("bind", legacy_binding)["bindingId"])
            unsupported, observed = invoke("unsupported-peer")
            assert observed["Receipt"]["Outcome"] == "Failed", observed
            assert copy_payload(work) == published and copy_inventory(work, unsupported["operationId"]) == inventory
            query("leave", peer)

            binding = dict(binding, sessionId=str(uuid.uuid4()))
            peer = dict(sessionId=binding["sessionId"], bindingId=query("bind", binding)["bindingId"])
            recovery, _ = invoke("recovery", before_thaw=published)
            assert recovery["result"]["effect"] == "copied" and recovery["result"]["updatedFiles"] > 0, recovery
            assert (work / "backup/source/marker.txt").read_text(encoding="utf-8") == "saved by the simulated game: recovery"
            assert not list(work.glob("appdata/**/history/" + target["targetRef"].split("/")[0]))
        else:
            assert baseline["Versions"] == 1 and baseline["BranchUpdates"] == 1 and baseline["Representations"] == ["CoreFull"], baseline
            (world / "marker.txt").write_text("changed before direct command", encoding="utf-8")
            _, direct = invoke("direct")
            assert direct["DirectOutcome"] in ("Failed", "Blocked") and direct["History"] == baseline, direct
            result, observed = invoke("archive")
            assert result["result"]["outcome"] == "succeeded" and result["result"]["effect"] == "created", result
            assert not any(code.startswith("minerewind.consistency_") or code == "minerewind.freeze_unconfirmed"
                           for code in result.get("warningCodes", [])), result
            history = observed["History"]
            assert history["Versions"] == 2 and history["BranchUpdates"] == 2 and history["SafetySnapshots"] == 0, history
            assert history["Branch"] == baseline["Branch"] and history["Version"] == result["result"]["backupRef"], history
            assert history["Representations"] == ["CoreSmartDelta"], history
            for case in ("save-failed", "no-claim", "no-ack"):
                (world / "marker.txt").write_text("changed before " + case, encoding="utf-8")
                failure, observed = invoke(case)
                assert failure["result"]["outcome"] == "failed" and observed["History"] == history, observed
                if case == "no-claim":
                    binding = dict(binding, sessionId=str(uuid.uuid4()))
                    peer = dict(sessionId=binding["sessionId"], bindingId=query("bind", binding)["bindingId"])

            (world / "marker.txt").write_text("changed before preferred capture", encoding="utf-8")
            degraded, observed = invoke("prefer-save-failed")
            assert degraded["result"]["outcome"] == "succeeded" and degraded["result"]["effect"] == "created", degraded
            assert "minerewind.consistency_save_timeout" in degraded["warningCodes"], degraded
            preferred = observed["History"]
            assert preferred["Versions"] == 3 and preferred["BranchUpdates"] == 3 and preferred["SafetySnapshots"] == 0, preferred
            assert preferred["Branch"] == baseline["Branch"] and preferred["Version"] == degraded["result"]["backupRef"], preferred
            assert preferred["Relation"] == "Derived", preferred
            query("leave", peer)
            peer = None
            (world / "marker.txt").write_text("changed with no linked game", encoding="utf-8")
            _, observed = invoke("no-binding")
            history = observed["History"]
            assert history["Versions"] == 4 and history["BranchUpdates"] == 4 and history["Branch"] == preferred["Branch"], history

    if not copy:
        _, observed = invoke("no-active-world")
        assert observed["History"] == history, observed

    (work / "interop.done").touch()
    assert process.wait(timeout=20) == 0
    print("PASS registered MineRewind global hotkey:", mode)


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
    children = []
    try:
        with (root / "broker.log").open("wb") as log:
            children.append(subprocess.Popen([str(args.broker.resolve())], cwd=root, stdout=log, stderr=log,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)))
        if args.hotkey:
            check_hotkey(args, root, ports, children, "history")
            check_hotkey(args, root, ports, children, "folder-copy")
            return
        work, request_file = create_fixture(args, root, ports)
        descriptor = wait_for_endpoint(work, start_host(args, request_file, children))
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
        server_properties = world / "server.properties"
        server_properties.write_text("level-name=retired-world\n", encoding="utf-8")
        try:
            dedicated, = query("match", dict(binding, environment="dedicated"))["targets"]
            assert dedicated["targetRef"] == target["targetRef"] and dedicated["scope"] == "world", dedicated
        finally:
            server_properties.unlink()
        unrelated = root / "other-world"
        unrelated.mkdir()
        unverified = call(ports[2], instance, "match", dict(binding, worldRoot=str(unrelated)))
        assert not unverified["ok"] and unverified["error"]["code"] == "target_unverified", unverified
        (unrelated / "level.dat").write_bytes((world / "level.dat").read_bytes())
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
        assert visited.count("saveAndFreeze") == visited.count("thaw") == 2, visited
        (work / "interop.done").touch()
        assert children[-1].wait(timeout=20) == 0
        (work / "interop.done").unlink()
        request = json.loads(request_file.read_text())
        request["Phase"] = "reopen"
        request_file.write_text(json.dumps(request))
        descriptor = wait_for_endpoint(work, start_host(args, request_file, children))
        assert descriptor["instanceId"] != instance and descriptor["domainId"] == hello["domainId"]
        instance = descriptor["instanceId"]
        for op, result in finished:
            assert query("get", {"operationId":op})["result"] == result
        (work / "interop.done").touch()
        assert children[-1].wait(timeout=20) == 0
        print("PASS Host + exact MineRewind: binding, duplicate/conflicting submissions, backup, protection, restore with SafetySnapshot, reopen, and receipts after restart.", visited)
    finally:
        for p in reversed(children):
            if p.poll() is None:
                p.terminate()
                p.wait(timeout=10)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("host", "broker", "ports", "plugin", "sevenzip", "output"):
        parser.add_argument("--" + arg, type=Path, required=True)
    parser.add_argument("--hotkey", action="store_true", help="exercise the registered MineRewind global backup shortcut")
    run(parser.parse_args())
