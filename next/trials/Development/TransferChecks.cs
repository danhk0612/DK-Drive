using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DKDrive;

// Simulate the local read-only RC object endpoint. Both versions have the
// same timestamp and length, and differ in just one byte in the middle.
static class TransferChecks
{
    internal static async Task Recovery()
    {
        foreach (int size in new[] { 65536, 65537 }) await Check(size, "recovery");
    }

    internal static async Task Run()
    {
        foreach (string change in new[] { "modified", "replaced", "retire", "held" }) CheckDiskCache(change);
        foreach (int size in new[] { 65536, 65537 })
        foreach (string mode in new[] { "view", "stable", "retry", "changing", "cancel", "disconnect", "resize", "empty",
            "parallel-cancel", "parallel-disconnect" })
            await Check(size, mode);
        await Check(0, "resize");
    }

    static void CheckDiskCache(string change)
    {
        var temp = Directory.CreateTempSubdirectory("dk-cache-check-");
        try
        {
            var reads = temp.CreateSubdirectory("reads");
            var data = new byte[65537];
            string first = Path.Combine(reads.FullName, "1");
            int calls = 0;
            var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
                temp.CreateSubdirectory("history").FullName, null, _ => [new Entry("data", false, data.Length)],
                (_, _, _) =>
                {
                    string path = Path.Combine(reads.FullName, (++calls).ToString());
                    File.WriteAllBytes(path, data);
                    return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
                }, new Profile { DirTime = 120 }) { CacheLimit = 1 << 20, ReportChanges = _ => { } };
            fs.LoadRoot();
            if (fs.Open(@"\data", 0, 1, out var n, out var d, out _, out _) != 0) throw new IOException("initial read");
            bool held = change is "held" or "replaced";
            if (!held) fs.Close(n, d);
            var changed = (byte[])data.Clone();
            changed[^1] = 93;
            try
            {
                if (change == "held")
                {
                    try
                    {
                        using var writer = File.Open(first, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        throw new InvalidOperationException("active cache permits in-place writes");
                    }
                    catch (IOException e) when ((e.HResult & 65535) == 32) { }
                }
                else
                {
                    var stamp = File.GetLastWriteTimeUtc(first);
                    if (held) File.Move(first, first + ".moved");
                    File.WriteAllBytes(first, changed);
                    File.SetLastWriteTimeUtc(first, stamp);
                    if (change != "retire")
                    {
                        int status = fs.Open(@"\data", 0, 1, out var node, out var file, out _, out _);
                        if (status >= 0)
                        {
                            fs.Close(node, file);
                            throw new IOException("accepted " + change + " cache");
                        }
                        if (file != null || fs.Open(@"\data", 0, 1, out node, out file, out _, out _) != 0)
                            throw new IOException("cannot recover cache miss");
                        try
                        {
                            if (calls != 2 || !SHA256.HashData((Stream)file).SequenceEqual(SHA256.HashData(data)))
                                throw new IOException("stale retry");
                        }
                        finally { fs.Close(node, file); }
                    }
                }
                if (held && !SHA256.HashData((Stream)d).SequenceEqual(SHA256.HashData(data)))
                    throw new IOException("previous handle changed");
            }
            finally
            {
                if (held) fs.Close(n, d);
                fs.ReleaseReads();
            }
            if (change == "held" ? reads.GetFiles().Length != 0 : !File.ReadAllBytes(first).SequenceEqual(changed))
                throw new IOException("cache ownership mismatch");
            Console.WriteLine($"PASS disk cache {change} preserves ownership and verified bytes");
        }
        finally { temp.Delete(true); }
    }

    static async Task Check(int size, string mode)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var previous = new byte[size];
        int listed = size;
        bool resized = mode is "resize" or "empty";
        var current = new byte[mode == "empty" ? 0 : mode == "resize" ? (size == 65537 ? 65536 : 65537) : size];
        if (current.Length > 0) current[current.Length / 2] = 77;
        bool parallel = mode.StartsWith("parallel-");
        var peer = new byte[size == 65536 ? 65537 : 65536];
        peer[peer.Length / 2] = 93;
        int requests = mode == "view" ? 1 : parallel || mode == "recovery" ? 6 : resized || mode is "retry" or "changing" or "disconnect" ? 4 : 2;
        var targets = new Dictionary<string, string>();
        int gets = 0;
        long sent = 0;
        async Task Reply(TcpClient client, string name, byte[] body, bool partial = false)
        {
            var stream = client.GetStream();
            using var header = new StreamReader(stream, leaveOpen: true);
            var line = await header.ReadLineAsync(timeout.Token);
            if (line == null || !line.StartsWith("GET /") || !line.EndsWith($"/{name} HTTP/1.1") ||
                !targets.TryAdd(name, line) && targets[name] != line)
                throw new IOException("request did not reopen the same object");
            while (await header.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
            var response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n" +
                "Last-Modified: Sun, 04 Oct 2026 12:13:14 GMT\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response, timeout.Token);
            int count = partial ? 1 : body.Length;
            await stream.WriteAsync(body.AsMemory(0, count), timeout.Token);
            sent += count;
            gets++;
        }

        async Task Serve()
        {
            for (int i = 0; i < requests; i++)
            {
                using var client = await server.AcceptTcpClientAsync(timeout.Token);
                bool interrupt = mode == "recovery" ? i == 3 : i == 1 && mode is "cancel" or "disconnect";
                bool stale = mode == "recovery" ? i < 4 : mode == "changing" && i % 2 == 0 || mode == "retry" && i == 0;
                if (resized && i == 1) Volatile.Write(ref listed, current.Length);
                await Reply(client, "object", stale || (resized && i == 0) ? previous : current, interrupt);
                if (interrupt && mode == "cancel") cancel.Cancel();
            }
        }

        var temp = Directory.CreateTempSubdirectory("dk-transfer-");
        try
        {
            string Area(string name) => temp.CreateSubdirectory(name).FullName;
            string stage = Area("stage"), reads = Area("reads");
            var profile = new Profile { Drive = "U:", User = "test", Host = "test.invalid" };
            string remote = $"dk{profile.Id:N}:/";
            using var reader = new Reader(port, "test") { VerifyDownloads = mode != "view" };
            CancellationToken Token(string name) => name == "peer" ? timeout.Token : cancel.Token;
            var fs = new PcDrive.EditVolume(stage, Area("history"), new Receipts(temp.FullName, profile.Id),
                _ => [new Entry("object", false, Volatile.Read(ref listed)), new Entry("peer", false, peer.Length)], (name, length, refresh) =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(refresh, Token(name));
                    string file = Path.Combine(reads, Guid.NewGuid().ToString("N"));
                    return new Downloaded(file, reader.FetchRemote(name, file, length, remote, port, "test", linked.Token));
                }, profile)
            {
                VerifyOnEdit = mode == "view",
                FetchSmall = (name, length) => reader.FetchSmall(name, length, remote, port, "test", Token(name)),
                ReportChanges = _ => { },
                CacheLimit = 1 << 20
            };
            fs.LoadRoot();
            void Verify(object node, object handle, byte[] expected)
            {
                try
                {
                    var hash = handle is byte[] bytes ? SHA256.HashData(bytes) : SHA256.HashData((Stream)handle);
                    if (!hash.SequenceEqual(SHA256.HashData(expected))) throw new IOException("stale contents");
                }
                finally { fs.Close(node, handle); }
            }

            async Task Recover()
            {
                var serving = Serve();
                if (fs.Create(@"\edit", 0, 3, 0, null, 0, out var local, out var writer, out _, out _) != 0)
                    throw new IOException("create local edit");
                try
                {
                    if (fs.SetFileSize(local, writer, 7, false, out _) != 0) throw new IOException("local resize");
                    fs.Cleanup(local, writer, @"\edit", 0);
                }
                finally { fs.Close(local, writer); }
                string edit = Path.Combine(stage, "edit");
                var saved = File.ReadAllBytes(edit);
                if (saved.Length != 7 || fs.Open(@"\object", 0, 1, out var old, out var prior, out _, out _) != 0)
                    throw new IOException("initial read");
                try
                {
                    fs.RefreshListing();
                    if (fs.Open(@"\object", 0, 1, out _, out var partial, out _, out _) >= 0 || partial != null)
                        throw new IOException("truncated verification accepted");
                    fs.RefreshListing();
                    if (fs.Open(@"\object", 0, 1, out var node, out var handle, out _, out _) != 0)
                        throw new IOException("recovery read");
                    Verify(node, handle, current);
                    await serving;
                    if (!fs.Edited || !saved.SequenceEqual(File.ReadAllBytes(edit)))
                        throw new IOException("local edit changed across recovery");
                }
                finally { Verify(old, prior, previous); }
            }

            async Task Single()
            {
                var serving = Serve();
                int status = fs.Open(@"\object", 0, 1, out var node, out var handle, out _, out _);
                if (mode == "disconnect")
                {
                    if (status >= 0 || handle != null || Directory.EnumerateFiles(reads).Any())
                        throw new IOException("interrupted verification retained the first response");
                    status = fs.Open(@"\object", 0, 1, out node, out handle, out _, out _);
                }
                await serving;
                if (mode is "changing" or "cancel")
                {
                    if (status >= 0 || handle != null || timeout.IsCancellationRequested)
                        throw new IOException("unverified response accepted or timed out");
                }
                else
                {
                    if (status != 0) throw new IOException("verified open failed");
                    Verify(node, handle, current);
                    if (mode == "view" && (fs.Open(@"\object", 0, 3, out _, out var writer, out _, out _) >= 0 || writer != null))
                        throw new IOException("view accepted without independent evidence");
                }
            }

            async Task Concurrent()
            {
                var oldPeer = new byte[peer.Length];
                void ReadPeer()
                {
                    if (fs.Open(@"\peer", 0, 1, out var n, out var d, out _, out _) != 0)
                        throw new IOException("independent read failed");
                    Verify(n, d, peer);
                }
                async Task SendPeer(byte[] body)
                {
                    using var client = await server.AcceptTcpClientAsync(timeout.Token);
                    await Reply(client, "peer", body);
                }

                var failing = Task.Run(() =>
                {
                    if (fs.Open(@"\object", 0, 1, out _, out var d, out _, out _) >= 0 || d != null)
                        throw new IOException("accepted interrupted verification");
                });
                using (var first = await server.AcceptTcpClientAsync(timeout.Token))
                    await Reply(first, "object", current);
                Task one, two;
                using (var held = await server.AcceptTcpClientAsync(timeout.Token))
                {
                    // Both objects are in verification when only the first fails.
                    await Reply(held, "object", current, partial: true);
                    one = Task.Run(ReadPeer);
                    await SendPeer(oldPeer);
                    using var verifying = await server.AcceptTcpClientAsync(timeout.Token);
                    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    two = Task.Run(() => { started.SetResult(); ReadPeer(); });
                    await started.Task.WaitAsync(timeout.Token);
                    if (mode == "parallel-cancel") cancel.Cancel();
                    else held.Close();
                    await failing.WaitAsync(timeout.Token);
                    await Reply(verifying, "peer", oldPeer);
                }
                // A failed open invalidates the generation. Both callers must share
                // one fresh pair of GETs and never see the verified but stale pair.
                await SendPeer(peer);
                await SendPeer(peer);
                await Task.WhenAll(one, two).WaitAsync(timeout.Token);
                await Task.Run(ReadPeer).WaitAsync(timeout.Token);
                if (Directory.EnumerateFiles(reads).Count() != (peer.Length > 65536 ? 1 : 0))
                    throw new IOException("interrupted transfer left an unexpected cache file");
            }
            try
            {
                if (parallel) await Concurrent();
                else if (mode == "recovery") await Recover();
                else await Single();
                if (gets != requests || server.Pending()) throw new IOException("unexpected GET count");
                long expected = mode switch
                {
                    "cancel" => size + 1,
                    "disconnect" => 3 * size + 1,
                    "recovery" => 5 * size + 1,
                    _ when resized => size + 3 * current.Length,
                    _ when parallel => size + 1 + 4 * peer.Length,
                    _ => requests * size
                };
                if (sent != expected) throw new IOException("unexpected response body volume");
            }
            finally
            {
                timeout.Cancel();
                fs.ReleaseReads();
            }
            if (Directory.EnumerateFiles(reads).Any() || Directory.EnumerateFiles(stage).Count() != (mode == "recovery" ? 1 : 0))
                throw new IOException("read or edit left behind");
            Console.WriteLine($"PASS verified transfer {mode}, size={size}, GETs={gets}, bodyBytes={sent}");
        }
        finally { temp.Delete(true); }
    }
}
