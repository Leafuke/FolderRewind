using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.History.Cloud;
using FolderRewind.Services;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace FolderRewind.Tests;

[TestClass]
[TestCategory("ExternalTool")]
public sealed class CloudRepositoryDiscoveryWebDavTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task RealReadOnlyWebDavWithoutHashesReportsSizeEvidenceOnly()
    {
        var executable = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        var root = Path.Combine(Path.GetTempPath(), "FolderRewindCloudWebDavEvidence", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var replica = ReplicaId.New();
            var key = HistoryRepositoryPaths.CreateReplicaObjectKey(replica);
            byte[] bytes = [1, 2, 3, 4];
            await using var server = new ReadOnlyWebDav(new Dictionary<string, byte[]> { ["/dav/_folderrewind/" + key] = bytes });
            using var credentials = await RcloneConnectionService.CreateWebDavAsync(executable!, Path.Combine(root, "connections"),
                server.Root + "dav/", ReadOnlyWebDav.User, ReadOnlyWebDav.Pass);
            using var connection = new RcloneExecutionContext(executable!, credentials.ConfigPath, root, credentials.RemoteRoot, Path.Combine(root, "tasks"));
            Assert.IsTrue(connection.IsDirectWebDav);
            var manifest = new HistoryReplicaManifest(RepresentationId.New(), replica, null, key, bytes.Length,
                Convert.ToHexString(SHA256.HashData(bytes)));
            var transport = new RcloneNativeHistoryTransport(connection, verifyAfterUpload: true);
            var available = await transport.VerifyRemoteAsync(manifest, null, default);
            Assert.IsTrue(available.Success);
            Assert.AreEqual(HistoryReplicaCheckKind.Size, available.Kind);
            var mismatch = await transport.VerifyRemoteAsync(manifest with { Size = bytes.Length + 1 }, null, default);
            Assert.IsFalse(mismatch.Success);
            Assert.AreEqual(HistoryReplicaCheckKind.Size, mismatch.Kind);
            Assert.IsTrue(server.Requests.All(r => ReadOnlyWebDav.IsRead(r.Method) && r.Authorized));
            Assert.IsFalse(server.Requests.Any(r => r.Method == "GET"));
            TestContext.WriteLine($"webDavReads={server.Requests.Count} writes=0 result={available.Kind} payloadDownloads=0 sizeMismatch=blocked");
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task RealReadOnlyWebDavListsAndPullsOnlySelectedMissingPacks()
    {
        var executable = Environment.GetEnvironmentVariable("FOLDERREWIND_TEST_RCLONE");
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable)) Assert.Inconclusive("Set FOLDERREWIND_TEST_RCLONE.");
        var root = Path.Combine(Path.GetTempPath(), "FolderRewindCloudDiscoveryWebDav", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var named = new HistoryConfigId(Guid.NewGuid().ToString("N"));
            var legacy = new HistoryConfigId("original legacy world");
            const string historyPrefix = "/dav/_folderrewind/history/";
            var namedRoot = historyPrefix + HistoryRepositoryPaths.EncodeConfigPathSegment(named) + "/";
            var legacyRoot = historyPrefix + HistoryRepositoryPaths.EncodeConfigPathSegment(legacy) + "/";
            var namedPack = CloudDiscoveryFixturePack.Create(named, "Unselected world");
            var legacyPack = CloudDiscoveryFixturePack.Create(legacy, "Selected old world");
            static string PackPathFor(string folder, PackId pack) => folder + "packs/" + pack.ToString()[..2] + "/" + pack + ".frpack";
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [namedRoot + "repository.json"] = HistoryRepositoryDescriptor.Create(named).ToCanonicalBytes(),
                [legacyRoot + "repository.json"] = HistoryRepositoryDescriptor.Create(legacy).ToCanonicalBytes(),
                [PackPathFor(namedRoot, namedPack.Id)] = namedPack.Bytes,
                [PackPathFor(legacyRoot, legacyPack.Id)] = legacyPack.Bytes,
                [namedRoot + "display.v1.json"] = JsonSerializer.SerializeToUtf8Bytes(new CloudRepositoryDisplay(1, named.Value,
                    "Published display name", namedPack.Version.ToString(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                    CloudDisplayJsonContext.Default.CloudRepositoryDisplay)
            };
            await using var server = new ReadOnlyWebDav(files);
            using var credentials = await RcloneConnectionService.CreateWebDavAsync(executable!, Path.Combine(root, "connections"),
                server.Root + "dav/", ReadOnlyWebDav.User, ReadOnlyWebDav.Pass);
            using var context = new RcloneExecutionContext(executable!, credentials.ConfigPath, root, credentials.RemoteRoot, Path.Combine(root, "tasks"));
            var target = CloudRepositoryDiscoveryTarget.FromConnection(context);
            var service = new CloudRepositoryDiscoveryService(Path.Combine(root, "cache"));
            var reader = new RcloneCloudRepositoryDiscoveryReader(context);

            var catalog = await service.RefreshAsync(target, reader, null, default);
            Assert.AreEqual(CloudDiscoveryFailure.None, catalog.Failure);
            Assert.HasCount(2, catalog.Repositories);
            Assert.AreEqual("Published display name", catalog.Repositories.Single(r => r.ConfigId == named).DisplayName);
            var selected = catalog.Repositories.Single(r => r.ConfigId == legacy);
            Assert.IsNull(selected.DisplayName);
            var afterDirectory = server.Requests.ToArray();
            Assert.IsFalse(afterDirectory.Any(r => r.Path.EndsWith(".frpack", StringComparison.Ordinal)));

            await using (var first = await service.OpenAsync(target, selected, reader, default))
            {
                Assert.AreEqual(CloudDiscoveryFailure.None, first.Observation.Failure);
                Assert.AreEqual(1, first.DownloadedPacks);
                Assert.AreEqual(legacyPack.Version, first.Versions.Single().VersionId);
            }
            var afterFirst = server.Requests.ToArray();
            await using (var again = await service.OpenAsync(target, selected, reader, default))
            {
                Assert.AreEqual(CloudDiscoveryFailure.None, again.Observation.Failure);
                Assert.AreEqual(0, again.DownloadedPacks);
                Assert.AreEqual(legacyPack.Version, again.Versions.Single().VersionId);
            }
            var final = server.Requests.ToArray();
            CollectionAssert.AreEqual(new[] { PackPathFor(legacyRoot, legacyPack.Id) },
                final.Where(r => r.Method == "GET" && r.Path.EndsWith(".frpack", StringComparison.Ordinal)).Select(r => r.Path).ToArray());
            Assert.IsFalse(final.Any(r => !ReadOnlyWebDav.IsRead(r.Method)), string.Join("\n", final.Select(r => r.Method + " " + r.Path)));
            Assert.IsFalse(final.Any(r => !r.Authorized));
            TestContext.WriteLine($"readOnlyWebDav allReads={final.Length} directoryReads={afterDirectory.Length} "
                + $"firstSelectedReads={afterFirst.Length - afterDirectory.Length} "
                + $"repeatSelectedReads={final.Length - afterFirst.Length} descriptorGets={final.Count(r => r.Method == "GET" && r.Path.EndsWith("repository.json"))} "
                + $"packGets=1 payloadGets=0 writes=0");
        }
        finally { Directory.Delete(root, true); }
    }

    internal sealed class ReadOnlyWebDav : IAsyncDisposable
    {
        internal const string User = "friend";
        internal const string Pass = "synthetic-read-only";
        private static readonly string Authorization = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(User + ":" + Pass));
        private readonly IReadOnlyDictionary<string, byte[]> _files;
        private readonly Func<string, string, bool>? _allowsRead;
        private readonly HashSet<string> _folders = new(StringComparer.Ordinal) { "/" };
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        internal string Root { get; }
        internal ConcurrentQueue<(string Method, string Path, bool Authorized)> Requests { get; } = new();

        internal ReadOnlyWebDav(IReadOnlyDictionary<string, byte[]> files, Func<string, string, bool>? allowsRead = null)
        {
            _files = files;
            _allowsRead = allowsRead;
            foreach (var path in files.Keys)
                for (var index = path.IndexOf('/', 1); index >= 0; index = path.IndexOf('/', index + 1))
                    _folders.Add(path[..(index + 1)]);
            using var portProbe = new TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
            portProbe.Stop();
            Root = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Root);
            _listener.Start();
            _loop = RespondAsync();
        }

        private async Task RespondAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                var request = context.Request;
                using var response = context.Response;
                var path = request.Url!.AbsolutePath;
                var authorized = request.Headers["Authorization"] == Authorization;
                Requests.Enqueue((request.HttpMethod, path, authorized));
                if (!authorized) { response.StatusCode = 401; continue; }
                if (!IsRead(request.HttpMethod) || _allowsRead?.Invoke(request.HttpMethod, path) == false) { response.StatusCode = 403; continue; }
                if (request.HttpMethod == "PROPFIND")
                {
                    var collection = path.EndsWith('/') ? path : path + "/";
                    var knownDirectory = _folders.Contains(collection);
                    if (!knownDirectory && !_files.ContainsKey(path)) { response.StatusCode = 404; continue; }
                    XNamespace dav = "DAV:";
                    var entries = new List<string> { knownDirectory ? collection : path };
                    if (knownDirectory && request.Headers["Depth"] == "1")
                        entries.AddRange(_folders.Concat(_files.Keys).Where(entry => IsDirectChild(collection, entry)));
                    var body = new XElement(dav + "multistatus", entries.Select(entry =>
                        new XElement(dav + "response", new XElement(dav + "href", entry),
                            new XElement(dav + "propstat",
                                new XElement(dav + "prop",
                                    new XElement(dav + "resourcetype", _folders.Contains(entry) ? new XElement(dav + "collection") : null),
                                    new XElement(dav + "getcontentlength", _files.GetValueOrDefault(entry)?.Length ?? 0),
                                    new XElement(dav + "getlastmodified", DateTime.UnixEpoch.ToString("R", CultureInfo.InvariantCulture))),
                                new XElement(dav + "status", "HTTP/1.1 200 OK")))));
                    response.StatusCode = 207;
                    response.ContentType = "application/xml";
                    var xml = Encoding.UTF8.GetBytes(body.ToString(SaveOptions.DisableFormatting));
                    response.ContentLength64 = xml.Length;
                    await response.OutputStream.WriteAsync(xml);
                }
                else if (request.HttpMethod is "GET" or "HEAD")
                {
                    if (!_files.TryGetValue(path, out var bytes)) { response.StatusCode = 404; continue; }
                    response.ContentLength64 = bytes.Length;
                    if (request.HttpMethod == "GET") await response.OutputStream.WriteAsync(bytes);
                }
            }
        }

        internal static bool IsRead(string method) => method is "GET" or "HEAD" or "OPTIONS" or "PROPFIND";
        private static bool IsDirectChild(string folder, string entry)
            => entry.StartsWith(folder, StringComparison.Ordinal) && entry.Length > folder.Length
                && !entry[folder.Length..].TrimEnd('/').Contains('/');

        public async ValueTask DisposeAsync()
        {
            _listener.Close();
            await _loop;
        }
    }
}
