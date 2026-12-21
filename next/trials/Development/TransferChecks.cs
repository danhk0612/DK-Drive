using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DKDrive;

// Simulate the local read-only RC object endpoint. Both versions have the
// same timestamp and length, and differ in just one byte in the middle.
static class TransferChecks
{
    internal static async Task Run()
    {
        foreach (int size in new[] { 65536, 65537 })
        foreach (string mode in new[] { "stable", "retry", "changing", "cancel", "disconnect" })
            await Check(size, mode);
    }

    static async Task Check(int size, string mode)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var previous = new byte[size];
        var current = new byte[size];
        current[size / 2] = 77;
        int requests = mode is "retry" or "changing" or "disconnect" ? 4 : 2;
        async Task Serve()
        {
            string first = null;
            for (int i = 0; i < requests; i++)
            {
                using var client = await server.AcceptTcpClientAsync(timeout.Token);
                using var stream = client.GetStream();
                using var header = new StreamReader(stream, leaveOpen: true);
                var line = await header.ReadLineAsync(timeout.Token);
                if (line == null || !line.StartsWith("GET /") || line != (first ??= line))
                    throw new IOException("request did not reopen the same object");
                while (await header.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
                var response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {size}\r\n" +
                    "Last-Modified: Sun, 04 Oct 2026 12:13:14 GMT\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response, timeout.Token);
                if (i == 1 && mode is "cancel" or "disconnect")
                {
                    await stream.WriteAsync(current.AsMemory(0, 1), timeout.Token);
                    if (mode == "disconnect") continue;
                    cancel.Cancel();
                    return;
                }
                bool stale = mode == "changing" && i % 2 == 0 || mode == "retry" && i == 0;
                await stream.WriteAsync(stale ? previous : current, timeout.Token);
            }
        }

        var temp = Directory.CreateTempSubdirectory("dk-transfer-");
        try
        {
            string Area(string name) => temp.CreateSubdirectory(name).FullName;
            string stage = Area("stage"), reads = Area("reads");
            var profile = new Profile { Drive = "U:", User = "test", Host = "test.invalid" };
            string remote = $"dk{profile.Id:N}:/";
            using var reader = new Reader(port, "test") { VerifyDownloads = true };
            var fs = new PcDrive.EditVolume(stage, Area("history"), new Receipts(temp.FullName, profile.Id),
                _ => [new Entry("object", false, size)], (name, length, refresh) =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(refresh, cancel.Token);
                    string file = Path.Combine(reads, Guid.NewGuid().ToString("N"));
                    return new Downloaded(file, reader.FetchRemote(name, file, length, remote, port, "test", linked.Token));
                }, profile)
            {
                FetchSmall = (name, length) => reader.FetchSmall(name, length, remote, port, "test", cancel.Token),
                ReportChanges = _ => { },
                CacheLimit = 1 << 20
            };
            fs.LoadRoot();
            var serving = Serve();
            try
            {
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
                    try
                    {
                        var hash = handle is byte[] bytes ? SHA256.HashData(bytes) : SHA256.HashData((Stream)handle);
                        if (!hash.SequenceEqual(SHA256.HashData(current))) throw new IOException("stale contents");
                    }
                    finally { fs.Close(node, handle); }
                }
            }
            finally
            {
                timeout.Cancel();
                fs.ReleaseReads();
            }
            if (Directory.EnumerateFiles(reads).Any() || Directory.EnumerateFiles(stage).Any())
                throw new IOException("read or edit left behind");
            Console.WriteLine($"PASS verified transfer {mode}, size={size}, GETs={requests}");
        }
        finally { temp.Delete(true); }
    }
}
