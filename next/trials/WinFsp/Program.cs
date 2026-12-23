using System.Text.Json;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

using DKDrive;
static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

static Process Server(string exe, string path, string type, int port, string password, params string[] args)
{
    var cmd = new ProcessStartInfo(exe) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true };
    foreach (var key in cmd.Environment.Keys.Where(k => k.StartsWith("RCLONE_")).ToList()) cmd.Environment.Remove(key);
    cmd.Environment["RCLONE_PASS"] = password;
    foreach (var a in new[] { "serve", type, path, "--addr", $"127.0.0.1:{port}", "--config", "NUL", "--user", "test" }.Concat(args))
        cmd.ArgumentList.Add(a);
    return Process.Start(cmd)!;
}

static string Key(string file)
{
    using var rsa = RSA.Create(2048);
    File.WriteAllText(file, rsa.ExportRSAPrivateKeyPem());
    using var data = new MemoryStream();
    void Part(byte[] part)
    {
        data.Write(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(part.Length)));
        data.Write(part);
    }
    var key = rsa.ExportParameters(false);
    Part("ssh-rsa"u8.ToArray());
    Part(key.Exponent!);
    Part([0, .. key.Modulus!]);
    return "ssh-rsa " + Convert.ToBase64String(data.ToArray());
}



if (args is ["worker"])
{
    JsonSerializer.Deserialize<Session>(Console.ReadLine()).Run();
    return;
}
if (args is ["partial-read", var endpoint])
{
    int port = int.Parse(endpoint);
    using var reader = new Reader(port, "trial");
    using var cancel = new CancellationTokenSource();
    var fetch = Task.Run(() => reader.FetchRemote("item", Path.GetFullPath("complete"), 131072,
        "dk" + Guid.NewGuid().ToString("N") + ":/", port, "trial", cancel.Token));
    Check(Console.ReadLine() == "cancel" && !fetch.IsCompleted, "partial body accepted");
    cancel.Cancel();
    try
    {
        await fetch.WaitAsync(TimeSpan.FromSeconds(2));
        throw new InvalidOperationException("partial body accepted");
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested && fetch.IsCompleted) { }
    return;
}

static void Check(bool ok, string step) { if (!ok) throw new IOException(step); }
static void CheckListing()
{
    static Entry[] Parse(string path, string name, long size, string stamp = null)
    {
        var body = new { list = new[] { new { Path = path, Name = name, Size = size, IsDir = false, ModTime = stamp } } };
        using var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body));
        return Reader.ParseListing(json, "가");
    }
    Check(Parse("가/한글 # %2F.txt", "한글 # %2F.txt", 0).Single() == new Entry("한글 # %2F.txt", false, 0), "literal path");
    var modified = Parse("가/x", "x", 1, "2026-12-21T09:00:00+09:00").Single().LastWrite;
    Check(modified == (ulong)new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc(), "SFTP modification time");
    Check(Parse("가/x", "x", 1, "0001-01-01T00:00:00Z").Single().LastWrite == 0, "unknown modification time");
    foreach (var (path, name, size) in new[] { ("나/x", "x", 1), ("가/y/x", "y/x", 1),
        ("가/..", "..", 0), ("가/x", "x", -1), ("가/x", "X", 1) })
    {
        try { Parse(path, name, size); throw new InvalidOperationException("invalid listing accepted"); }
        catch (IOException) { }
    }
    using var reader = new Reader(0, "");
    string remote = $"dk{Guid.NewGuid():N}:";
    foreach (var (fs, name) in new[] { (remote, @"..\escape"), (remote, @"\root"), (remote, @"a\\b"),
        (remote, "x/y"), (remote + "]", "file"), ("local:", "file") })
    {
        try { reader.FetchRemote(name, "", 0, fs, 0, ""); throw new InvalidOperationException("invalid read accepted"); }
        catch (IOException e) when (e.Message == "Invalid read path") { }
    }
    Console.WriteLine("PASS literal names and rejection of wrong parents, nested paths and invalid sizes");
}
static void CheckAttributes()
{
    var temp = Directory.CreateTempSubdirectory("dk-attributes-");
    try
    {
        int downloads = 0;
        var fs = new TrialDrive(temp.FullName, "", temp.FullName, null,
            _ => [new Entry("한글.txt", false, 3), new Entry("large", false, 1L << 33)],
            (_, _) => throw new IOException("unexpected download"), _ => throw new IOException(),
            () => { }, 60000, 0)
        {
            FetchSmall = (_, _) => { downloads++; return [1, 2, 3]; }
        };
        foreach (uint access in new uint[] { 0x80, 0x100080, 0x8, 0x20000, 0x20080, 0x120088, 0x100000 })
        foreach (var (name, size) in new[] { (@"\한글.txt", 3UL), (@"\large", 1UL << 33) })
        {
            Check(fs.Open(name, 0, access, out var node, out var handle, out var info, out _) == 0 &&
                info.FileSize == size && downloads == 0, "attributes fetched contents");
            byte[] descriptor = null;
            Check(fs.GetSecurity(node, handle, ref descriptor) == 0 && descriptor is { Length: > 0 } &&
                downloads == 0, "security query fetched contents");
            Check(fs.Read(node, handle, IntPtr.Zero, 0, 0, out var bytes) < 0 && bytes == 0 &&
                fs.Write(node, handle, IntPtr.Zero, 0, 0, false, false, out _, out _) < 0 &&
                fs.Overwrite(node, handle, 0, false, 0, out _) < 0 &&
                fs.Rename(node, handle, name, @"\other", false) < 0, "attribute access");
            fs.Close(node, handle);
        }
        Check(fs.Open(@"\한글.TXT", 0, 0x80, out var alias, out var meta, out _, out var spelling) == 0 &&
            spelling == @"\한글.txt" && downloads == 0, "attribute name differs from listing");
        fs.Close(alias, meta);
        Check(fs.Open(@"\한글.TXT", 0, 0x81, out var n, out var d, out _, out spelling) == 0 &&
            spelling == @"\한글.txt" &&
            downloads == 1 && d is byte[] { Length: 3 }, "missing content after attributes");
        fs.Close(n, d);
        Check(fs.Open(@"\한글.txt", 0, 0x120089, out n, out d, out _, out _) == 0 &&
            d is byte[] { Length: 3 } && downloads == 1, "generic read lost data access");
        fs.Close(n, d);
        Console.WriteLine("PASS attribute and security handles skip downloads and preserve data opens");
    }
    finally { temp.Delete(); }
}
static void CheckDiskReadBounds()
{
    var temp = Directory.CreateTempSubdirectory("dk-bounds-");
    try
    {
        var fs = new TrialDrive(temp.FullName, "", temp.FullName, null, _ => [],
            (_, _) => throw new IOException(), _ => throw new IOException(), () => { }, 60000, 0);
        string path = Path.Combine(temp.FullName, "input");
        byte[] data = Enumerable.Range(0, 97).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(path, data);
        using var file = File.OpenRead(path);
        byte[] result = new byte[64];
        var buffer = Marshal.AllocHGlobal(result.Length);
        try
        {
            foreach (int offset in new[] { 7, 92, 97 })
            {
                Array.Fill(result, (byte)255);
                Marshal.Copy(result, 0, buffer, result.Length);
                int status = fs.Read(null, file, buffer, (ulong)offset, 19, out uint count);
                int expected = Math.Min(19, data.Length - offset);
                Check(count == expected && (expected == 0 ? status < 0 : status == 0), "disk read count");
                Marshal.Copy(buffer, result, 0, result.Length);
                Check(result.AsSpan(0, expected).SequenceEqual(data.AsSpan(offset, expected)) &&
                    result.AsSpan(expected).IndexOfAnyExcept((byte)255) < 0, "disk read exceeded returned bytes");
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        Console.WriteLine("PASS disk read offset, bounded buffer, short tail and EOF");
    }
    finally { temp.Delete(true); }
}
CheckDiskReadBounds();
static void CheckReadReservation()
{
    // Re-enter while the last 64 KiB is in flight, without relying on thread timing.
    var temp = Directory.CreateTempSubdirectory("dk-read-limit-");
    try
    {
        int memory = 0, disk = 0;
        TrialDrive fs = null;
        void Open(int i)
        {
            Check(fs.Open(@"\" + i, 0, 1, out var n, out var d, out _, out _) == 0, "cache boundary open");
            fs.Close(n, d);
        }
        fs = new TrialDrive(temp.FullName, "", temp.FullName, null,
            _ => Enumerable.Range(0, 65).Select(i => new Entry(i.ToString(), false, 65536)).ToArray(),
            (_, _) =>
            {
                disk++;
                var path = Path.Combine(temp.FullName, "cached");
                var data = new byte[65536];
                File.WriteAllBytes(path, data);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
            }, _ => throw new IOException(), () => { }, 60000, 0)
        {
            FetchSmall = (name, _) =>
            {
                memory++;
                if (name == "63") Open(64);
                return new byte[65536];
            }
        };
        for (int i = 0; i < 64; i++) Open(i);
        Open(63);
        Open(64);
        fs.ReleaseReads();
        Check(memory == 64 && disk == 1, "missing or overcommitted read cache");
        Console.WriteLine("PASS in-flight bytes reserve cache capacity and both originals survive");
    }
    finally { temp.Delete(true); }
}
static void CheckReadSpace()
{
    var temp = Directory.CreateTempSubdirectory("dk-free-space-");
    try
    {
        const int full = unchecked((int)0xC000007F);
        long free = 69631;
        int downloads = 0;
        var fs = new TrialDrive(temp.FullName, "", temp.FullName, null,
            _ => [new Entry("file", false, 65537)], (_, _) =>
            {
                downloads++;
                var data = new byte[65537];
                string path = Path.Combine(temp.FullName, "cached");
                File.WriteAllBytes(path, data);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
            }, _ => throw new IOException(), () => { }, 60000, 0)
        { AvailableSpace = () => free };
        int Open(uint access)
        {
            int status = fs.Open(@"\file", 0, access, out var n, out var d, out _, out _);
            if (status == 0) fs.Close(n, d);
            return status;
        }
        Check(Open(1) == full && downloads == 0, "insufficient space for download");
        Check(fs.LastSpaceIssue == TrialDrive.SpaceIssue.Disk, "physical disk warning");
        free = 2 * 69632 - 1;
        Check(Open(3) == full && downloads == 0, "insufficient space for both copies");
        free = 69632;
        Check(Open(1) == 0 && downloads == 1, "one read copy should fit");
        free--;
        Check(Open(3) == full && Open(1) == 0 && downloads == 1, "preview refusal lost existing read");
        Check(fs.LastSpaceIssue == TrialDrive.SpaceIssue.Disk, "read hid failed preview");
        fs.ReleaseReads();
        Console.WriteLine("PASS low space blocks uncached reads and previews without discarding verified bytes");
    }
    finally { temp.Delete(true); }
}
CheckReadSpace();
static void CheckSharedBudget()
{
    var temp = Directory.CreateTempSubdirectory("dk-shared-budget-");
    try
    {
        const int full = unchecked((int)0xC000007F);
        var reads = temp.CreateSubdirectory("reads");
        var preview = temp.CreateSubdirectory("preview");
        var history = temp.CreateSubdirectory("history");
        var stage = temp.CreateSubdirectory("stage");
        foreach (var area in new[] { reads, preview, history })
            File.WriteAllBytes(Path.Combine(area.FullName, "old"), []);
        int calls = 0;
        var fs = new TrialDrive(stage.FullName, "", history.FullName, null,
            _ => [new Entry("file", false, 65537)], (_, _) =>
            {
                string path = Path.Combine(reads.FullName, (++calls).ToString());
                var data = new byte[65537];
                File.WriteAllBytes(path, data);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
            }, _ => throw new IOException(), () => { }, 60000, 1 << 20)
        { CacheLimit = 3 * 4096 + 69632 };
        fs.CountExistingCopies(reads.FullName, preview.FullName);
        Check(fs.Open(@"\file", 0, 3, out _, out _, out _, out _) == full && calls == 0, "double allocation");
        Check(fs.LastSpaceIssue == TrialDrive.SpaceIssue.Cache, "cache quota warning");
        Check(fs.Open(@"\file", 0, 1, out var n, out var d, out _, out _) == 0, "exact read budget");
        Check(fs.LastSpaceIssue == TrialDrive.SpaceIssue.Cache, "read hid cache quota warning");
        fs.RequestRefresh();
        Check(fs.Open(@"\file", 0, 1, out _, out _, out _, out _) == full && calls == 1, "open copy still charged");
        fs.Close(n, d);
        Check(fs.Open(@"\file", 0, 1, out n, out d, out _, out _) == 0 && calls == 2, "closed copy released");
        fs.Close(n, d);
        fs.ReleaseReads();
        Check(fs.LastSpaceIssue == TrialDrive.SpaceIssue.None, "successful retry kept obsolete warning");
        Check(temp.GetFiles("old", SearchOption.AllDirectories).Length == 3, "old data retained");
        Console.WriteLine("PASS shared budget counts old copies and retired reads until final close");
    }
    finally { temp.Delete(true); }
}
CheckSharedBudget();
static void CheckStaleReads()
{
    var temp = Directory.CreateTempSubdirectory("dk-stale-reads-");
    try
    {
        const int full = unchecked((int)0xC000007F);
        var stage = temp.CreateSubdirectory("stage");
        var history = temp.CreateSubdirectory("history");
        var reads = temp.CreateSubdirectory("reads");
        var old = Path.Combine(reads.FullName, "old");
        File.WriteAllText(old, "prior session");
        bool removed = false;
        int calls = 0;
        var fs = new TrialDrive(stage.FullName, "", history.FullName, null,
            dir => dir != "" ? [new Entry("data", false, 65537)] :
                removed ? [new Entry("next", false, 65537)] :
                [new Entry("folder", true, 0), new Entry("next", false, 65537)],
            (_, _) =>
            {
                var path = Path.Combine(reads.FullName, (++calls).ToString());
                var data = new byte[65537];
                File.WriteAllBytes(path, data);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
            }, _ => throw new IOException(), () => { }, 60000, 1 << 20)
        { CacheLimit = 4096 + 69632 };
        fs.CountExistingCopies(reads.FullName, temp.CreateSubdirectory("preview").FullName);
        Check(fs.Open(@"\folder\data", 0, 1, out var n, out var d, out _, out _) == 0, "nested read");
        fs.Close(n, d);
        Check(fs.Open(@"\next", 0, 1, out _, out _, out _, out _) == full && calls == 1, "current read evicted");
        Check(fs.Open(@"\folder\data", 0, 1, out n, out d, out _, out _) == 0 && calls == 1, "cache hit");
        removed = true;
        fs.RequestRefresh();
        Check(fs.Open(@"\next", 0, 1, out _, out _, out _, out _) == full &&
            ((FileStream)d).ReadByte() == 0, "open read must count through refresh");
        fs.Close(n, d);
        Check(fs.Open(@"\next", 0, 1, out n, out d, out _, out _) == 0 && calls == 2,
            "removed folder consumed cache after final close");
        fs.Close(n, d);
        Check(!File.Exists(Path.Combine(reads.FullName, "1")) && File.ReadAllText(old) == "prior session",
            "wrong copy retired");
        fs.ReleaseReads();
        removed = false;
        var mixed = new TrialDrive(stage.FullName, "", history.FullName, null,
            dir => dir != "" ? [new Entry("editing", false, 65537), new Entry("a", false, 65537), new Entry("b", false, 65537)] :
                removed ? [new Entry("next", false, 65537)] :
                [new Entry("folder", true, 0), new Entry("next", false, 65537)],
            (name, _) =>
            {
                var path = Path.Combine(reads.FullName, Path.GetFileName(name));
                var data = new byte[65537];
                File.WriteAllBytes(path, data);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
            }, _ => throw new IOException(), () => { }, 60000, 1 << 20)
        { CacheLimit = 4096 + 4 * 69632 };
        mixed.CountExistingCopies(reads.FullName, temp.CreateSubdirectory("preview").FullName);
        Check(mixed.Open(@"\folder\editing", 0, 3, out var writer, out var preview, out _, out _) == 0,
            "open preview");
        foreach (var leaf in new[] { "a", "b" })
        {
            Check(mixed.Open(@"\folder\" + leaf, 0, 1, out n, out d, out _, out _) == 0, "other reads");
            mixed.Close(n, d);
        }
        removed = true;
        mixed.RequestRefresh();
        Check(mixed.Open(@"\next", 0, 3, out n, out d, out _, out _) == 0, "two obsolete reads needed");
        Check(File.Exists(Path.Combine(reads.FullName, "editing")) && ((FileStream)preview).ReadByte() == 0 &&
            !File.Exists(Path.Combine(reads.FullName, "a")) && !File.Exists(Path.Combine(reads.FullName, "b")) &&
            File.ReadAllText(old) == "prior session", "active preview lost its seed");
        mixed.Close(n, d);
        mixed.Close(writer, preview);
        mixed.ReleaseReads();
        Console.WriteLine("PASS cache pressure preserves the active writer seed while reclaiming two obsolete reads");
        Console.WriteLine("PASS obsolete nested read released under pressure after final close");
    }
    finally { temp.Delete(true); }
}
CheckStaleReads();
static void CheckLockedRead(string change)
{
    var temp = Directory.CreateTempSubdirectory("dk-locked-read-");
    try
    {
        const int full = unchecked((int)0xC000007F);
        var reads = temp.CreateSubdirectory("reads");
        string prior = Path.Combine(reads.FullName, "prior");
        File.WriteAllText(prior, "other session");
        var data = new byte[65537];
        int calls = 0;
        var fs = new TrialDrive(temp.CreateSubdirectory("stage").FullName, "",
            temp.CreateSubdirectory("history").FullName, null,
            _ => [new Entry("data", false, data.Length)], (_, _) =>
            {
                var path = Path.Combine(reads.FullName, (++calls).ToString());
                File.WriteAllBytes(path, data);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
            }, _ => throw new IOException(), () => { }, 60000, 1 << 20)
        { CacheLimit = 4096 + 69632 };
        fs.CountExistingCopies(reads.FullName, temp.CreateSubdirectory("preview").FullName);
        Check(fs.Open(@"\data", 0, 1, out var node, out var handle, out _, out _) == 0, "initial read");
        fs.Close(node, handle);
        string first = Path.Combine(reads.FullName, "1");
        if (change == "before")
        {
            File.Move(first, first + ".moved");
            File.WriteAllBytes(first, data);
            fs.RequestRefresh();
        }
        else using (var locked = File.Open(first, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            fs.RequestRefresh();
            Check(fs.Open(@"\data", 0, 1, out _, out _, out _, out _) == full && calls == 1 &&
                locked.ReadByte() == 0, "locked copy lost or no longer charged");
        }
        if (change == "replaced")
        {
            // Even identical content does not authorize deleting a different file.
            File.Move(first, first + ".moved");
            File.WriteAllBytes(first, data);
        }
        if (change == "modified")
        {
            var stamp = File.GetLastWriteTimeUtc(first);
            data[^1] = 42;
            File.WriteAllBytes(first, data);
            File.SetLastWriteTimeUtc(first, stamp);
        }
        if (change == "gone") File.Delete(first);
        if (change is "retry" or "gone")
        {
            data[0] = 17;
            Check(fs.Open(@"\data", 0, 1, out node, out handle, out _, out _) == 0 && calls == 2,
                "unlocked read still charged");
            Check(((FileStream)handle).ReadByte() == 17 && !File.Exists(first), "stale read after retry");
            fs.Close(node, handle);
        }
        else if (change != "detach")
            Check(fs.Open(@"\data", 0, 1, out _, out _, out _, out _) == full && calls == 1,
                "external copy no longer charged");
        fs.ReleaseReads();
        if (change is "modified" or "replaced" or "before")
            Check(File.ReadAllBytes(first).SequenceEqual(data), "external copy removed");
        else Check(reads.GetFiles().Length == 1, "retired read left on disk");
        Check(File.ReadAllText(prior) == "other session", "prior cache removed");
        Console.WriteLine($"PASS locked read {change} preserves ownership and quota");
    }
    finally { temp.Delete(true); }
}
foreach (string change in new[] { "retry", "detach", "modified", "replaced", "gone", "before" }) CheckLockedRead(change);

static void CheckDiskRefresh(int cancelled)
{
    // A manual refresh while downloading must invalidate even a same-size copy.
    var temp = Directory.CreateTempSubdirectory("dk-read-generation-");
    try
    {
        int calls = 0;
        TrialDrive fs = null;
        fs = new TrialDrive(temp.FullName, "", temp.FullName, null,
            _ => [new Entry("remote.bin", false, 65537)], (_, _) =>
            {
                var data = new byte[65537];
                data[0] = (byte)++calls;
                if (calls <= cancelled)
                {
                    fs.RequestRefresh();
                    return null;
                }
                string path = Path.Combine(temp.FullName, calls.ToString());
                File.WriteAllBytes(path, data);
                if (calls == 1) fs.RequestRefresh();
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
            }, _ => throw new IOException(), () => { }, 60000, 0);
        if (cancelled == 2)
        {
            Check(fs.Open(@"\remote.bin", 0, 1, out _, out _, out _, out _) < 0 && calls == 2 &&
                !temp.EnumerateFiles().Any(), "repeated refresh exceeded the retry limit");
            Console.WriteLine("PASS repeated refresh stopped after one retry without publishing partial bytes");
        }
        Check(fs.Open(@"\remote.bin", 0, 1, out var node, out var handle, out _, out _) == 0,
            "disk refresh failed");
        try
        {
            Check(calls == (cancelled == 2 ? 3 : 2) && ((FileStream)handle).ReadByte() == calls &&
                !File.Exists(Path.Combine(temp.FullName, "1")), "stale disk bytes");
        }
        finally { fs.Close(node, handle); fs.ReleaseReads(); }
        Check(!temp.EnumerateFiles().Any(), "abandoned disk copy");
        Console.WriteLine($"PASS manual refresh retained the new bytes after {cancelled} cancellations");
    }
    finally { temp.Delete(true); }
}
[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
static extern bool GetProcessIoCounters(IntPtr handle, [System.Runtime.InteropServices.Out] long[] counters);
static long Writes(Process process)
{
    long[] counters = new long[6];
    if (!GetProcessIoCounters(process.Handle, counters)) throw new System.ComponentModel.Win32Exception();
    return counters[4]; // IO_COUNTERS.WriteTransferCount
}

static async Task CheckCancelledBody(bool terminate)
{
    var temp = Directory.CreateTempSubdirectory("dk-read-cancel-");
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var start = new ProcessStartInfo(Environment.ProcessPath!)
    {
        WorkingDirectory = temp.FullName, UseShellExecute = false,
        CreateNoWindow = true, RedirectStandardInput = true
    };
    if (Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(Session).Assembly.Location);
    start.ArgumentList.Add("partial-read");
    start.ArgumentList.Add(((IPEndPoint)listener.LocalEndpoint).Port.ToString());
    using var worker = Process.Start(start)!;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    try
    {
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        using var socket = client.GetStream();
        using var request = new StreamReader(socket, leaveOpen: true);
        while (await request.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
        // Delete-pending files may be hidden. Observe writes by the reader
        // alone, after its request, before sending the rest of the body.
        long before = Writes(worker);
        await socket.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 131072\r\n\r\n"u8.ToArray(), deadline.Token);
        await socket.WriteAsync(new byte[65536], deadline.Token);
        while (Writes(worker) - before < 32768)
            await Task.Delay(10, deadline.Token);
        if (terminate) worker.Kill();
        else await worker.StandardInput.WriteLineAsync("cancel");
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        if (!terminate) Check(worker.ExitCode == 0, "cancel failed");
        // The last kernel file reference may outlive process termination.
        if (terminate)
            for (int i = 0; i < 100 && temp.EnumerateFiles().Any(); i++) await Task.Delay(20);
        Check(!temp.EnumerateFiles().Any(), "interrupted read left an incomplete copy");
        Console.WriteLine(terminate ? "PASS interrupted download removed when reader process exits"
            : "PASS cancel in response body retires partial copy before timeout");
    }
    finally
    {
        if (!worker.HasExited) { worker.Kill(); worker.WaitForExit(); }
        temp.Delete(true);
    }
}
await CheckCancelledBody(false);
await CheckCancelledBody(true);
foreach (int cancelled in new[] { 0, 1, 2 }) CheckDiskRefresh(cancelled);
CheckReadReservation();
CheckListing();
CheckAttributes();
static void CheckNestedLookup()
{
    var temp = Directory.CreateTempSubdirectory("dk-nested-");
    try
    {
        int lists = 0;
        bool visible = true;
        var fs = new TrialDrive(temp.FullName, "", temp.FullName, null, dir =>
        {
            lists++;
            return dir switch
            {
                "" => [new Entry("Parent", true, 0)],
                "Parent" => [new Entry("Child", visible, 0)],
                @"Parent\Child" => [new Entry("문서.txt", false, 17)],
                _ => throw new IOException("invalid path")
            };
        }, (_, _) => throw new IOException("unexpected download"), _ => throw new IOException(),
            () => { }, 60000, 0);
        bool Open(string path)
        {
            if (fs.Open(path, 0, 0x80, out var node, out var handle, out var info, out var spelling) != 0) return false;
            fs.Close(node, handle);
            Check(spelling == @"\Parent\Child\문서.txt" && info.FileSize == 17, "wrong cached file");
            return true;
        }
        const string path = @"\PARENT\child\문서.TXT";
        Check(Open(path) && Open(path) && lists == 3, "duplicate listing");
        Check(!Open(@"\Parent\Child\..\Child\문서.txt") && !Open(@"\Parent\\Child\문서.txt"), "ambiguous path");
        visible = false;
        fs.RequestRefresh();
        Check(!Open(path) && !Open(path) && lists == 5, "stale file below replaced directory");
        visible = true;
        fs.RequestRefresh();
        Check(Open(path) && lists == 8, "restored directory");
        Console.WriteLine("PASS cached nested lookup respects aliases and parent replacement");
    }
    finally { temp.Delete(); }
}
CheckNestedLookup();
static void CheckFolderMembership()
{
    var temp = Directory.CreateTempSubdirectory("dk-folder-membership-");
    try
    {
        var state = temp.CreateSubdirectory(new string('a', 64)).FullName;
        var stage = Directory.CreateDirectory(Path.Combine(state, "stage")).FullName;
        var history = Directory.CreateDirectory(Path.Combine(state, "history")).FullName;
        bool refresh = false;
        var fs = new TrialDrive(stage, "", history, new Receipts(state, Guid.NewGuid()), dir => dir switch
        {
            "" => [new Entry("A", true, 0), new Entry(refresh ? "b" : "B", true, 0), new Entry("empty", true, 0)],
            "A" => refresh ? [new Entry("NEW", false, 9)] : [new Entry("last", false, 7), new Entry("first", false, 1)],
            "B" => [new Entry("last", false, 3)],
            "b" => [new Entry("changed", false, 5)],
            "empty" => [],
            _ => throw new IOException("unexpected lookup")
        }, (_, _) => throw new IOException("unexpected download"), _ => throw new IOException(), () => { }, 60000, 65536);
        string[] List(string folder, string marker = null)
        {
            Check(fs.Open(@"\" + folder, 0, 1, out var n, out var d, out _, out _) == 0, "open folder");
            object cursor = null;
            var names = new List<string>();
            while (fs.ReadDirectoryEntry(n, d, null, marker, ref cursor, out var leaf, out var info))
                names.Add($"{leaf}:{info.FileSize}");
            fs.Close(n, d);
            return names.ToArray();
        }
        Check(List("empty").Length == 0 && List("B").SequenceEqual(["last:3"]), "sibling folder");
        Check(fs.Open(@"\A", 0, 1, out var a, out var ad, out _, out _) == 0, "first cursor");
        object cursor = null;
        Check(fs.ReadDirectoryEntry(a, ad, null, null, ref cursor, out var first, out _) && first == "first", "order");
        Check(fs.Create(@"\A\tmp", 0, 3, 0, null, 0, out var n, out var d, out _, out _) == 0, "create");
        Check(List("A", "FIRST").SequenceEqual(["last:7", "tmp:0"]), "marker after create");
        Check(fs.Rename(n, d, @"\A\tmp", @"\A\last", true) == 0, "replace");
        fs.Cleanup(n, d, @"\A\last", 0);
        fs.Close(n, d);
        Check(fs.ReadDirectoryEntry(a, ad, null, null, ref cursor, out var last, out var prior) &&
            last == "last" && prior.FileSize == 7 && !fs.ReadDirectoryEntry(a, ad, null, null, ref cursor, out _, out _),
            "old cursor changed");
        fs.Close(a, ad);
        Check(List("a").SequenceEqual(["first:1", "last:0"]) && List("B").SequenceEqual(["last:3"]), "replacement leaked");
        refresh = true;
        fs.RequestRefresh();
        Check(List("B").SequenceEqual(["changed:5"]) && List("A").SequenceEqual(["last:0", "NEW:9"]) &&
            List("empty").Length == 0, "refresh lost local file or retained obsolete names");
        Console.WriteLine("PASS folder membership isolates siblings, preserves cursors and refreshes renamed folders");
    }
    finally { temp.Delete(true); }
}
CheckFolderMembership();
static void CheckReusedNames()
{
    var temp = Directory.CreateTempSubdirectory("dk-reuse-");
    try
    {
        var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test" };
        var plan = new MountPlan("", temp.FullName, "");
        var state = plan.CachePath(profile);
        var stage = Directory.CreateDirectory(Path.Combine(state, "stage")).FullName;
        var history = Directory.CreateDirectory(Path.Combine(state, "history")).FullName;
        string[] names = ["created", "moved", "returned", "continuous"];
        var listing = names.Append("dir").ToArray();
        var fs = new TrialDrive(stage, "", history, new Receipts(state, profile.Id),
            dir => dir == "dir" ? [new Entry("child", false, 1)] :
                listing.Select(name => new Entry(name, name == "dir", 1)).ToArray(),
            (_, _) => throw new IOException(), _ => throw new IOException(), () => { }, 60000, 65536)
        { FetchSmall = (_, _) => [42] };
        foreach (var name in names.Append(@"dir\child"))
        {
            Check(fs.Open(@"\" + name, 0, 1, out var n, out var d, out _, out _) == 0, "read origin");
            fs.Close(n, d);
        }
        listing = ["continuous"];
        fs.RequestRefresh();
        Check(fs.Open(@"\returned", 0, 1, out _, out _, out _, out _) < 0, "removed name");
        listing = ["returned", "continuous", "dir"];
        fs.RequestRefresh();
        void Save(string name, string dest)
        {
            string path = @"\" + name;
            Check(fs.Create(path, 0, 3, 0, null, 0, out var n, out var d, out _, out _) == 0, "create");
            if (dest != null) Check(fs.Rename(n, d, path, @"\" + dest, true) == 0, "replace");
            fs.Cleanup(n, d, path, 0);
            fs.Close(n, d);
        }
        Save("created", null);
        Save("tmp", "moved");
        Save("tmp", "returned");
        Save("tmp", "continuous");
        Save(@"dir\tmp", @"dir\child");
        var edits = PendingCache.ForReview(plan.WriteRoot(profile), state);
        Check(edits.Count == names.Length + 1 && edits.All(edit => edit.Complete && edit.Receipt != null &&
            (edit.Receipt.Baseline != null) == (edit.Name == "continuous")), "reused name inherited old baseline");
        Console.WriteLine("PASS fresh and reappearing names never inherit a prior server baseline");
    }
    finally { temp.Delete(true); }
}
CheckReusedNames();
static void CheckEditRefresh(bool duringCopy, int interruptions, bool reading = false)
{
    var temp = Directory.CreateTempSubdirectory("dk-edit-refresh-");
    try
    {
        var stage = temp.CreateSubdirectory("stage");
        var history = temp.CreateSubdirectory("history");
        var reads = temp.CreateSubdirectory("reads");
        int calls = 0;
        TrialDrive fs = null;
        Downloaded Fetch(string name, long size)
        {
            var data = new byte[size];
            data[0] = (byte)++calls;
            string path = Path.Combine(reads.FullName, calls.ToString());
            File.WriteAllBytes(path, data);
            if (!duringCopy && calls <= interruptions) fs.RequestRefresh();
            return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
        }
        fs = new RefreshingPreview(stage.FullName, history.FullName, Fetch,
            () => { if (duringCopy && calls <= interruptions) fs.RequestRefresh(); })
        { CacheLimit = 2 * 69632 };
        const string path = @"\target";
        int status = fs.Open(path, 0, reading ? 1u : 3u, out var n, out var d, out _, out _);
        Check(calls == 2, "unexpected open retry count");
        if (interruptions == 2)
            Check(status < 0 && d == null, "accepted a second superseded copy");
        else
        {
            Check(status == 0 && ((FileStream)d).ReadByte() == 2, "opened obsolete bytes");
            fs.Cleanup(n, d, path, 0);
            fs.Close(n, d);
        }
        fs.ReleaseReads();
        Check(!temp.EnumerateFiles("*", SearchOption.AllDirectories).Any(), "unclaimed edit data");
        Console.WriteLine($"PASS refresh during {(reading ? "cache verification" : duringCopy ? "copy" : "download")} interrupted {interruptions} times");
    }
    finally { temp.Delete(true); }
}
foreach (int interruptions in new[] { 1, 2 })
{
    CheckEditRefresh(false, interruptions);
    CheckEditRefresh(true, interruptions);
    CheckEditRefresh(true, interruptions, reading: true);
}

static void CheckEditSeed(string damage)
{
    var temp = Directory.CreateTempSubdirectory("dk-edit-seed-");
    try
    {
        var stage = temp.CreateSubdirectory("stage").FullName;
        var history = temp.CreateSubdirectory("history").FullName;
        var data = new byte[65537];
        string cache = null;
        int downloads = 0;
        var fs = new TrialDrive(stage, "", history, new Receipts(temp.FullName, Guid.NewGuid()),
            _ => [new Entry("target", false, data.Length)], (_, _) =>
            {
                cache = Path.Combine(temp.FullName, (++downloads).ToString());
                File.WriteAllBytes(cache, data);
                return new Downloaded(cache, Convert.ToHexString(SHA256.HashData(data)));
            }, _ => throw new IOException(), () => { }, 60000, 1 << 20)
        { CacheLimit = 2 * 69632 };
        const string path = @"\target";
        Check(fs.Open(path, 0, 1, out var n, out var d, out _, out _) == 0, "prime disk read");
        fs.Close(n, d);
        if (damage == "missing") File.Delete(cache);
        else if (damage == "short") File.WriteAllBytes(cache, [1]);
        else
        {
            using var external = File.OpenWrite(cache);
            external.Position = data.Length - 1;
            external.WriteByte(99);
        }
        Check(fs.Open(path, 0, 3, out _, out _, out _, out _) < 0, "accepted damaged edit seed");
        Check(!File.Exists(cache) && !Directory.EnumerateFiles(stage).Any() &&
            !Directory.EnumerateFiles(Path.Combine(temp.FullName, "preview")).Any(), "unexpected pending copy");
        // Reopening can see a different server version. Validate that download's own digest.
        data[0] = 77;
        Check(fs.Open(path, 0, 3, out n, out d, out _, out _) == 0 && downloads == 2, "retry after cache damage");
        Check(((FileStream)d).ReadByte() == 77, "stale edit seed");
        fs.Cleanup(n, d, path, 0);
        fs.Close(n, d);
        fs.ReleaseReads();
        Console.WriteLine($"PASS rejected {damage} disk cache before editing and reopened fresh bytes");
    }
    finally { temp.Delete(true); }
}
foreach (string damage in new[] { "same-size", "short", "missing" }) CheckEditSeed(damage);

static void CheckSharedPreview()
{
    var temp = Directory.CreateTempSubdirectory("dk-shared-preview-");
    try
    {
        var stage = temp.CreateSubdirectory("stage").FullName;
        var history = temp.CreateSubdirectory("history").FullName;
        int downloads = 0;
        var fs = new TrialDrive(stage, "", history, new Receipts(temp.FullName, Guid.NewGuid()),
            _ => [new Entry("target", false, 1)], (_, _) => throw new IOException(),
            _ => throw new IOException(), () => { }, 60000, 65536)
        { FetchSmall = (_, _) => [++downloads == 1 ? (byte)42 : (byte)77] };
        const string path = @"\target";
        void Read(byte expected)
        {
            Check(fs.Open(path, 0, 1, out var n, out var d, out _, out _) == 0, "shared read");
            Check((d is byte[] data ? data[0] : ((FileStream)d).ReadByte()) == expected, "wrong version");
            fs.Cleanup(n, d, path, 0);
            fs.Close(n, d);
        }
        Read(42);
        Check(fs.Open(path, 0, 3, out var writer, out var handle, out _, out _) == 0, "open writer");
        Read(42);
        fs.RequestRefresh();
        Read(42);
        Check(downloads == 1, "fetched while writer open");
        fs.Cleanup(writer, handle, path, 0);
        fs.Close(writer, handle);
        Read(77);
        Check(downloads == 2 && !Directory.EnumerateFiles(stage).Any(), "unchanged preview persisted");
        Console.WriteLine("PASS shared preview survives refresh and releases without a pending edit");
    }
    finally { temp.Delete(true); }
}
CheckSharedPreview();
static void CheckFlushedHistory()
{
    var temp = Directory.CreateTempSubdirectory("dk-flushed-");
    try
    {
        var stage = temp.CreateSubdirectory("stage").FullName;
        var history = temp.CreateSubdirectory("history").FullName;
        var fs = new TrialDrive(stage, "", history, new Receipts(temp.FullName, Guid.NewGuid()),
            _ => [], (_, _) => throw new IOException(), _ => throw new IOException(), () => { }, 60000, 4096);
        const string path = @"\target";
        Check(fs.Create(path, 0, 3, 0, null, 0, out var n, out var d, out _, out _) == 0, "writer");
        try
        {
            void Resize(ulong size)
            {
                Check(fs.SetFileSize(n, d, size, false, out _) == 0, "resize");
                Check(fs.Flush(n, d, out _) == 0, "flush");
            }
            Resize(4);
            Resize(8);
            Check(!Directory.EnumerateFiles(history, "*", SearchOption.AllDirectories).Any(), "growth copied");
            Resize(1);
            var backup = Directory.GetFiles(history, "*", SearchOption.AllDirectories).Single();
            Check(new FileInfo(backup).Length == 8, "flushed version lost");
            Check(fs.Overwrite(n, d, 0, false, 0, out _) != 0 &&
                fs.LastSpaceIssue == TrialDrive.SpaceIssue.Cache && ((FileStream)d).Length == 1, "unsafe overwrite");
            Check(fs.SetFileSize(n, d, 0, false, out _) != 0, "retry bypassed backup");
            Console.WriteLine("PASS flushed history before truncate, no growth copy, quota blocks retry");
        }
        finally { fs.Cleanup(n, d, path, 0); fs.Close(n, d); }
    }
    finally { temp.Delete(true); }
}
CheckFlushedHistory();
static void CheckInterruptedReuse(string mode)
{
    var temp = Directory.CreateTempSubdirectory("dk-old-receipt-");
    try
    {
        var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test" };
        var plan = new MountPlan("", temp.FullName, "");
        var state = plan.CachePath(profile);
        var stage = Directory.CreateDirectory(Path.Combine(state, "stage")).FullName;
        var history = Directory.CreateDirectory(Path.Combine(state, "history")).FullName;
        var receipts = new Receipts(state, profile.Id);
        var fs = new TrialDrive(stage, "", history, receipts,
            _ => mode == "create" ? [] : [new Entry("target", false, 1)],
            (_, _) => throw new IOException(), _ => throw new IOException(), () => { }, 60000, 65536)
        { FetchSmall = (_, _) => [42] };
        string path = Path.Combine(stage, "target");
        using (var prior = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
        {
            prior.WriteByte(77);
            receipts.Seal("target", prior, Convert.ToHexString(SHA256.HashData(new byte[] { 42 })));
        }
        File.Move(path, Path.Combine(temp.FullName, "moved"));
        string record = receipts.Record("target");
        byte[] saved = File.ReadAllBytes(record);
        object n, d;
        if (mode == "preview")
        {
            Check(fs.Open(@"\target", 0, 1, out n, out d, out _, out _) == 0, "read origin");
            fs.Close(n, d);
            Check(fs.Open(@"\target", 0, 3, out n, out d, out _, out _) == 0, "open preview");
            Check(fs.Overwrite(n, d, 0, false, 0, out _) == 0, "overwrite");
        }
        else
        {
            if (mode == "create")
            {
                using var held = File.OpenRead(record);
                Check(fs.Create(@"\target", 0, 3, 0, null, 0, out _, out _, out _, out _) < 0 &&
                    !File.Exists(path), "locked prior receipt must block creation");
            }
            Check(fs.Create(mode == "create" ? @"\target" : @"\tmp", 0, 3, 0, null, 0,
                out n, out d, out _, out _) == 0, "create");
        }
        ((FileStream)d).WriteByte(77);
        if (mode == "rename")
        {
            receipts.BeforeCommit = _ => throw new OperationCanceledException();
            try { fs.Rename(n, d, @"\tmp", @"\target", true); throw new IOException("missed interruption"); }
            catch (OperationCanceledException) { }
        }
        fs.Close(n, d); // No successful Cleanup for this file.
        var item = PendingCache.ForReview(plan.WriteRoot(profile), state).Single();
        Check(!item.Complete && item.Receipt == null && File.ReadAllBytes(path).SequenceEqual(new byte[] { 77 }),
            "obsolete receipt accepted");
        Check(Directory.EnumerateFiles(Path.GetDirectoryName(record)).Any(p => File.ReadAllBytes(p).SequenceEqual(saved)),
            "old record lost");
        Console.WriteLine($"PASS {mode} interrupted reuse preserves bytes without trusting a retired receipt");
    }
    finally { temp.Delete(true); }
}
foreach (var mode in new[] { "create", "preview", "rename" }) CheckInterruptedReuse(mode);
static void CheckRenameGuards()
{
    var temp = Directory.CreateTempSubdirectory("dk-rename-");
    try
    {
        var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test" };
        var plan = new MountPlan("", temp.FullName, "");
        var state = plan.CachePath(profile);
        var stage = Directory.CreateDirectory(Path.Combine(state, "stage")).FullName;
        var history = Directory.CreateDirectory(Path.Combine(state, "history"));
        var receipts = new Receipts(state, profile.Id);
        var fs = new TrialDrive(stage, "", history.FullName, receipts, _ => [],
            (_, _) => throw new IOException(), _ => throw new IOException(), () => { }, 60000, 65536);
        const string src = @"\draft.tmp", dst = @"\report.txt", wrong = @"\wrong.txt";
        const int sharing = unchecked((int)0xc0000043);
        void Finish(object node, object file, string path)
        {
            try { fs.Cleanup(node, file, path, 0); }
            finally { fs.Close(node, file); }
        }
        byte Read(string name)
        {
            using var file = File.Open(stage + name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Check(file.Length == 1, "unexpected file length");
            return (byte)file.ReadByte();
        }
        Check(fs.Create(dst, 0, 3, 0, null, 0, out var target, out var saved, out _, out _) == 0, "create target");
        ((FileStream)saved).WriteByte(11);
        Finish(target, saved, dst);
        string record = receipts.Record("report.txt");
        byte[] before = File.ReadAllBytes(record);

        Check(fs.Create(src, 0, 3, 0, null, 0, out var source, out var writer, out _, out _) == 0, "create draft");
        object move = null, handle = null;
        try
        {
            ((FileStream)writer).WriteByte(22);
            Check(fs.Open(src, 0x200020, 0x110080, out move, out handle, out _, out _) == 0, "open rename handle");
            Check(fs.Rename(move, handle, src, dst, true) == sharing, "rename accepted another handle's unfinished write");
            Check(fs.Rename(move, handle, src, wrong, false) == sharing, "unfinished write moved to unused name");
            Check(fs.Open(src, 0, 3, out var second, out var other, out _, out _) == 0, "second writer");
            try { Check(fs.Rename(source, writer, src, dst, true) == sharing, "second writer ignored"); }
            finally { Finish(second, other, src); }
            Check(Read(src) == 22 && Read(dst) == 11 && !File.Exists(stage + wrong) &&
                before.SequenceEqual(File.ReadAllBytes(record)) && !history.EnumerateFiles("*", SearchOption.AllDirectories).Any() &&
                !File.Exists(receipts.Record("draft.tmp")), "denied move changed data, history or receipt");
            Finish(source, writer, src);
            writer = null;

            Check(fs.Open(dst, 0, 3, out var busy, out var busyFile, out _, out _) == 0, "target writer");
            try { Check(fs.Rename(move, handle, src, dst, true) == sharing, "target writer ignored"); }
            finally { Finish(busy, busyFile, dst); }
            Check(fs.Rename(move, handle, @"\DRAFT.TMP", dst, true) == 0, "retry after writers close");
            Check(fs.Rename(move, handle, src, wrong, false) < 0 && !File.Exists(stage + wrong),
                "stale source name moved the current file");
        }
        finally
        {
            if (writer != null) Finish(source, writer, src);
            if (handle != null) fs.Close(move, handle);
        }
        var item = PendingCache.ForReview(plan.WriteRoot(profile), state).Single();
        var prior = history.EnumerateFiles("*", SearchOption.AllDirectories).Single();
        Check(item.Complete && item.Receipt != null && item.PathOnDisk == stage + dst &&
            !File.Exists(stage + src) && Read(dst) == 22 && File.ReadAllBytes(prior.FullName).SequenceEqual(new byte[] { 11 }),
            "retry lost the current edit or the previous version");
        Console.WriteLine("PASS rename waits for other writers, rejects stale names and preserves both versions");
    }
    finally { temp.Delete(true); }
}
CheckRenameGuards();
if (args is ["--no-mount"]) return;
var exe = Environment.GetEnvironmentVariable("DK_TEST_RCLONE");
if (!File.Exists(exe)) throw new IOException("Set DK_TEST_RCLONE to a local verified rclone binary");
foreach (var mode in new[] { "quota", "edge", "large", "normal", "saved", "gap", "partial" })
{
    var temp = Directory.CreateTempSubdirectory("dk-nested-");
    string At(string path) => Path.Combine(temp.FullName, path);
    var drive = Enumerable.Range('D', 20).Reverse().Select(c => (char)c + ":").Except(Environment.GetLogicalDrives().Select(s => s[..2])).First();
    var id = Guid.NewGuid();
    int port = FreePort(); int httpPort = FreePort(); while (port == httpPort) httpPort = FreePort();
    var session = new Session(temp.Name, port, Convert.ToHexString(RandomNumberGenerator.GetBytes(20)), id, drive, "dk" + id.ToString("N"), mode, httpPort, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
    string Remote(string relative) => At(Path.Combine("server", relative));
    string serverDir = Path.GetDirectoryName(Remote(session.First));
    Directory.CreateDirectory(serverDir);
    Directory.CreateDirectory(Path.GetDirectoryName(Remote(session.Second)));
    File.WriteAllText(Remote(session.First), "first!");
    File.WriteAllText(Remote(session.Second), "second");
    for (int i = 0; i < 100; i++) File.WriteAllText(Path.Combine(serverDir, $"sample{i:000}.txt"), "x");
    if (mode == "large")
    {
        using var large = File.Open(Remote(session.Large), FileMode.Truncate, FileAccess.Write);
        var block = new byte[1024 * 1024];
        var generator = new Random(26);
        for (int i = 0; i < 64; i++) { generator.NextBytes(block); large.Write(block); }
    }
    File.WriteAllText(session.Plan.KnownHosts, $"[127.0.0.1]:{session.Port} " + Key(At("key")) + "\n");
    File.WriteAllText(At("authorized"), "");
    using var server = Server(exe, At("server"), "sftp", session.Port, session.Password, "--dir-cache-time", "0s",
        "--key", At("key"), "--authorized-keys", At("authorized"));
    Process reader = null;
    try
    {
        await Task.Delay(650);
        Check(!server.HasExited, "server startup");
        var setup = Stopwatch.StartNew();
        var cmd = await session.Plan.Prepare(session.Profile with { Network = false, Name = "" }, session.Password);
        var a = cmd.ArgumentList;
        Check(a[0] == "mount" && a[2] == drive && a.Contains("--read-only"), "reader command");
        a[0] = "serve"; a[2] = a[1]; a[1] = "webdav";
        a.Add("--rc-serve");
        var rcReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        string rcSecret = cmd.Environment["RCLONE_RC_PASS"];
        // TrialDrive owns the read cache. Do not cache SFTP data twice.
        a[a.IndexOf("--vfs-cache-mode") + 1] = "off";
        a[a.IndexOf("--dir-cache-time") + 1] = session.Profile.DirTime + "s";
        foreach (var opt in new[] { "--addr", $"127.0.0.1:{httpPort}", "--user", "trial" }) a.Add(opt);
        cmd.Environment["RCLONE_PASS"] = session.Token;
        reader = Process.Start(cmd)!;
        cmd.Environment.Clear();
        reader.ErrorDataReceived += (_, e) =>
        {
            const string label = "Serving remote control on http://127.0.0.1:";
            if (e.Data is not string line) return;
            int start = line.IndexOf(label, StringComparison.Ordinal);
            if (start >= 0 && int.TryParse(line[(start + label.Length)..].TrimEnd('/'), out int value)) rcReady.TrySetResult(value);
        };
        reader.BeginErrorReadLine();
        reader.BeginOutputReadLine();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!reader.HasExited)
        {
            using var client = new TcpClient();
            try { await client.ConnectAsync(IPAddress.Loopback, httpPort, timeout.Token); break; }
            catch (SocketException) { await Task.Delay(25, timeout.Token); }
        }
        Check(!reader.HasExited, "reader startup");
        session = session with { Control = await rcReady.Task.WaitAsync(timeout.Token), ControlToken = rcSecret, RemoteSpec = a[2] };
        Console.WriteLine($"Read session startup {setup.Elapsed.TotalMilliseconds:F2}ms");
        var launch = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            launch.ArgumentList.Add(typeof(Session).Assembly.Location);
        launch.ArgumentList.Add("worker");
        using var child = Process.Start(launch)!;
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(session));
            Check(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) == "ready", "worker startup");
            session.Exercise(child, () => { reader.Kill(); reader.WaitForExit(); });
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(session.QuotaTest || mode is "normal" or "large" ? child.ExitCode == 0 : child.ExitCode != 0, "worker " + mode);
            if (mode == "normal")
            {
                // No live mount or reader. Reopen persisted receipts in this process.
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var files = PendingCache.ForReview(session.Plan.WriteRoot(session.Profile), session.Plan.CachePath(session.Profile));
                Check(files.Count == 2 && files.All(f => f.Complete), "app cannot verify closed PC edits");
                var uncertain = files.Single(x => x.Name == session.First);
                var known = files.Single(x => x.Name == session.Second);
                async Task Expect(RecoveryItem file, MountPlan.Comparison status)
                {
                    var actual = await session.Plan.CompareDetails(session.Profile, session.Password, file, deadline.Token);
                    Check(actual == status, $"expected {status}, observed {actual}");
                }
                await Expect(uncertain, MountPlan.Comparison.Unknown);
                await Expect(known, MountPlan.Comparison.LocalChanged);
                var target = Remote(session.Second);
                var stamp = File.GetLastWriteTimeUtc(target);
                File.WriteAllText(target, "remote");
                File.SetLastWriteTimeUtc(target, stamp);
                await Expect(known, MountPlan.Comparison.BothChanged);
                File.Move(target, target + ".moved");
                await Expect(known, MountPlan.Comparison.Unknown);
                File.WriteAllText(target, "local2");
                await Expect(known, MountPlan.Comparison.Same);
                File.WriteAllText(target, "second");
                Check(File.ReadAllText(known.PathOnDisk) == "local2", "comparison wrote local data");
                Console.WriteLine("PASS independent SFTP comparison after host exit: local, conflict, missing, equal, ambiguous");
            }
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
    }
    finally
    {
        if (reader != null) { if (!reader.HasExited) { reader.Kill(); await reader.WaitForExitAsync(); } reader.Dispose(); }
        if (!server.HasExited) { server.Kill(); await server.WaitForExitAsync(); }
    }
    for (int i = 0; i < 60 && Environment.GetLogicalDrives().Contains(drive + @"\"); i++) await Task.Delay(100);
    Check(!Environment.GetLogicalDrives().Contains(drive + @"\"), "mount cleanup");
    Check(File.ReadAllText(Remote(session.First)) == "first!" && File.ReadAllText(Remote(session.Second)) == "second" &&
        Directory.Exists(Path.Combine(serverDir, "하위 폴더")), "remote check");
    var plan = session.Plan;
    var state = plan.CachePath(session.Profile);
    var receipts = new Receipts(state, id);
    var pending = PendingCache.Inspect(plan.WriteRoot(session.Profile));
    Check(pending.Count == (mode == "normal" || session.QuotaTest ? 2 : 1), "pending count " + pending.Count);
    if (session.QuotaTest)
    {
        var files = PendingCache.ForReview(plan.WriteRoot(session.Profile), state);
        Check(files.Count == 2 && files.All(x => x.Complete) && pending.All(x => !x.Complete), "quota receipts");
        foreach (var item in files)
        {
            string copy = await item.Preserve(At("recovery"), id);
            Check(File.ReadAllText(copy) == (item.Name == session.First ? "saved2" : "draft3"), "quota recovery");
        }
        try { await plan.Prepare(session.Profile with { ReadOnly = false }, session.Password, false); throw new IOException("quota replay"); }
        catch (PendingCache hold) { Check(hold.Items.Count == 2, "quota hold"); }
        Console.WriteLine("PASS quota recovery after unmount, both edits verified and held");
        temp.Delete(true);
        continue;
    }
    if (mode == "large")
    {
        var edit = PendingCache.ForReview(plan.WriteRoot(session.Profile), state).Single();
        Check(!pending.Single().Complete && edit.Name == session.Large && edit.Complete, "large receipt");
        using (var remote = File.OpenRead(Remote(session.Large)))
            Check(edit.Receipt.Baseline == Convert.ToHexString(SHA256.HashData(remote)), "large baseline");
        Console.WriteLine("PASS 64 MiB closed edit verified, upload held");
        temp.Delete(true);
        continue;
    }
    var first = pending.Single(x => x.Name == session.First);
    string expected = mode == "partial" ? "half" : "edit19";
    Check(File.ReadAllText(first.PathOnDisk) == expected, "actual disk bytes");
    if (mode == "partial")
    {
        string folder = Path.Combine(state, "history", Path.GetFileName(receipts.Record(session.First)));
        Check(Directory.Exists(folder) && Directory.GetFiles(folder).Any(f => File.ReadAllText(f) == "edit19"),
            "last closed edit lost after interrupted overwrite");
        Console.WriteLine("PASS previous edit19 and interrupted half retained separately");
    }
    Check(pending.All(f => !f.Complete), "transport scan must stay unverified");
    if (mode is "partial" or "gap")
    {
        var reviewed = PendingCache.ForReview(plan.WriteRoot(session.Profile), state);
        Check(reviewed.Count == 2 && reviewed.Count(x => x.Complete) == 1, "missing previous revision");
        var previous = reviewed.Single(x => x.PreviousEdit);
        Check(plan.ComparisonPath(session.Profile, previous) == null, "history comparison");
        string copy = await previous.Preserve(At("recovery"), id);
        string saved = mode == "partial" ? "edit19" : "edit18";
        Check(File.ReadAllText(copy) == saved && File.ReadAllText(first.PathOnDisk) == expected, "recovery changed stage");
        Console.WriteLine($"PASS {mode} previous={saved} exported, current={expected} held");
    }
    RecoveryItem Review(string name) => PendingCache.ForReview(plan.WriteRoot(session.Profile), state)
        .Single(x => x.Name == name && !x.PreviousEdit);
    var verified = Review(session.First);
    Check(verified.Complete == (mode is "normal" or "saved"), "record status " + mode);
    if (verified.Complete)
    {
        string copy = await verified.Preserve(At("recovery"), id);
        Check(File.ReadAllText(copy) == expected, "recovery");
        if (mode == "normal")
        {
            var other = Review(session.Second);
            string secondCopy = await other.Preserve(At("recovery"), id);
            Check(copy != secondCopy && File.ReadAllText(secondCopy) == "local2", "separate recovery");
            var marker = receipts.Record(session.First);
            File.Copy(receipts.Record(session.Second), marker, true);
            Check(!Review(session.First).Complete, "swapped marker");
            File.WriteAllText(marker, "corrupt");
            Check(!Review(session.First).Complete, "malformed marker");
            File.Delete(marker);
            Check(!Review(session.First).Complete, "missing marker");
            Check(File.ReadAllText(copy) == expected, "previous recovery");
            foreach (var invalid in new[] { @"..\escape", @"\absolute", "test.", "test ", "CON.txt", "item:ads" })
            {
                try { Receipts.Child(state, invalid); throw new InvalidOperationException("bad path"); }
                catch (IOException) { }
            }
            Console.WriteLine("PASS swapped, damaged, missing receipts and unsafe paths rejected");
        }
    }
    try { await plan.Prepare(session.Profile with { ReadOnly = false }, session.Password, false); throw new IOException("replay"); }
    catch (PendingCache hold) { Check(hold.Items.Count == pending.Count, "hold"); }
    Console.WriteLine($"PASS {mode} disk={expected} verified={verified.Complete} replay=blocked");
    temp.Delete(true);
}

sealed class RefreshingPreview(string stage, string history, Func<string, long, Downloaded> fetch, Action interrupt)
    : TrialDrive(stage, "", history, null, _ => [new Entry("target", false, 65537)], fetch,
        _ => throw new IOException(), () => { }, 60000, 1 << 20)
{
    protected override bool VerifyRead(FileStream input, string expected)
    {
        bool valid = base.VerifyRead(input, expected);
        interrupt();
        return valid;
    }

    protected override bool CopyVerified(FileStream input, FileStream output, string expected, long length)
    {
        bool valid = base.CopyVerified(input, output, expected, length);
        interrupt();
        return valid;
    }
}
