using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DKDrive;

// Drive the development callbacks without a mounted volume, rclone or a real server.
static void Check(bool ok, string step)
{
    if (!ok) throw new IOException(step);
}

static void CheckRefresh(string stage, string history, string reads, Receipts receipts, Profile profile)
{
    const string name = @"\read.bin";
    byte[] remote = new byte[65537];
    var fs = new PcDrive.EditVolume(stage, history, receipts,
        _ => [new Entry("read.bin", false, remote.Length, 1)], (_, _, _) =>
        {
            var path = Path.Combine(reads, Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(path, remote);
            return new Downloaded(path, Convert.ToHexString(SHA256.HashData(remote)));
        }, profile)
    {
        FetchSmall = (_, _) => remote.ToArray(),
        ReportChanges = _ => { },
        CacheLimit = 4 << 20
    };
    fs.LoadRoot();
    static bool Matches(object handle, byte[] expected)
    {
        if (handle is byte[] bytes) return bytes.AsSpan().SequenceEqual(expected);
        var stream = (FileStream)handle;
        stream.Position = 0;
        return SHA256.HashData(stream).SequenceEqual(SHA256.HashData(expected));
    }
    foreach (int length in new[] { 65537, 65536, 65536, 0, 131072 })
    {
        Check(fs.Open(name, 0, 1, out var oldNode, out var old, out _, out _) == 0, "first open");
        try
        {
            var previous = remote;
            remote = new byte[length];
            if (length != 0)
                remote[0] = remote[length / 2] = remote[^1] = (byte)(previous.FirstOrDefault() + 1);
            fs.RefreshListing();
            Check(fs.Open(name, 0, 1, out var node, out var current, out var info, out _) == 0, "open after refresh");
            try
            {
                Check(info.FileSize == (ulong)length && Matches(current, remote) && Matches(old, previous),
                    "refresh mixed old and new contents");
            }
            finally { fs.Close(node, current); }
        }
        finally { fs.Close(oldNode, old); }
    }
    fs.ReleaseReads();
    Check(!Directory.EnumerateFiles(reads).Any() && !Directory.EnumerateFiles(stage).Any(), "read left a copy");
    Console.WriteLine("PASS refreshed memory and disk reads preserve open handles across five version changes");
}

var root = Directory.CreateTempSubdirectory("dk-development-");
try
{
    var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test" };
    var plan = new MountPlan("", Path.Combine(root.FullName, "store"), "");
    var state = plan.CachePath(profile);
    string Area(string name) => Directory.CreateDirectory(Path.Combine(state, name)).FullName;
    var stage = Area("stage");
    var history = Area("history");
    var reads = Area("reads");
    var receipts = new Receipts(state, profile.Id);
    CheckRefresh(stage, history, reads, receipts, profile);
    List<RecoveryItem> Pending() => PendingCache.ForReview(plan.WriteRoot(profile), state);
    const string draft = @"\draft.tmp", report = @"\report.txt";
    using var fetching = new ManualResetEventSlim();
    using var proceed = new ManualResetEventSlim();
    Downloaded Fetch(string name, long size, CancellationToken cancel)
    {
        Check(name == "report.txt" && size == 1, "unexpected download");
        fetching.Set();
        Check(proceed.Wait(TimeSpan.FromSeconds(10), cancel), "writer timed out");
        var path = Path.Combine(reads, Guid.NewGuid().ToString("N"));
        byte[] data = [41];
        File.WriteAllBytes(path, data);
        return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
    }
    PcDrive.EditVolume OpenVolume(List<RecoveryItem> resume = null, long limit = 65536)
    {
        var volume = new PcDrive.EditVolume(stage, history, receipts,
            _ => [new Entry("report.txt", false, 1)], Fetch, profile)
            { ReportChanges = _ => { }, CacheLimit = limit };
        volume.CountExistingCopies(reads, Area("preview"));
        if (resume != null) volume.RestoreLocal(resume);
        volume.LoadRoot();
        return volume;
    }
    var fs = OpenVolume();
    void Finish(object node, object handle, string path)
    {
        try { fs.Cleanup(node, handle, path, 0); }
        finally { fs.Close(node, handle); }
    }
    void SaveDraft(byte value)
    {
        Check(fs.Create(draft, 0, 3, 0, null, 0, out var n, out var d, out _, out _) == 0, "create draft");
        var buffer = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(buffer, value);
            Check(fs.Write(n, d, buffer, 0, 1, false, false, out var written, out _) == 0 && written == 1,
                "draft write");
        }
        finally { Marshal.FreeHGlobal(buffer); Finish(n, d, draft); }
    }
    int Replace()
    {
        Check(fs.Open(draft, 0x200020, 0x110080, out var n, out var d, out _, out _) == 0, "open for rename");
        try { return fs.Rename(n, d, draft, report, true); }
        finally { fs.Close(n, d); }
    }

    SaveDraft(77);
    var writer = Task.Run(() =>
    {
        Check(fs.Open(@"\REPORT.TXT", 0, 3, out var n, out var d, out _, out _) == 0, "writer open");
        try { return ((FileStream)d).ReadByte(); }
        finally { Finish(n, d, report); }
    });
    int status, seen;
    try
    {
        Check(fetching.Wait(TimeSpan.FromSeconds(10)), "writer never started");
        try { fs.ReserveQuit(); throw new IOException("quit during preparation"); }
        catch (IOException e) when (e.Message == PcDrive.PendingOperation) { }
        status = Replace();
    }
    finally { proceed.Set(); seen = await writer; }
    Check(status == unchecked((int)0xc0000043) && seen == 41 && File.Exists(stage + draft) &&
        !File.Exists(stage + report), "pending open was redirected to replacement");
    Check(Replace() == 0, "retry after close");
    var items = Pending();
    Check(PcDrive.CanResume(plan, profile, items) && File.ReadAllBytes(items.Single().PathOnDisk) is [77],
        "saved version cannot resume");
    Check(!PcDrive.CanResume(plan, profile with { Id = Guid.NewGuid() }, items) &&
        !PcDrive.CanResume(plan, profile with { Folder = "other" }, items), "wrong target resumed");
    Console.WriteLine("PASS writer keeps original bytes during preparation, retry and target checks");

    fs.ReleaseReads();
    fs = OpenVolume(items, 4095);
    Check(fs.Open(report, 0, 1, out var node, out var file, out _, out _) == 0, "reopen restored edit");
    try { Check(((FileStream)file).ReadByte() == 77, "restore showed remote bytes instead of the PC edit"); }
    finally { fs.Close(node, file); }
    SaveDraft(99);
    Check(Replace() < 0 && fs.LastSpaceIssue == TrialDrive.SpaceIssue.Cache &&
        File.ReadAllBytes(stage + report) is [77] && File.ReadAllBytes(stage + draft) is [99],
        "history quota failed to protect both files");
    items = Pending();
    Check(items.Count == 2 && PcDrive.CanResume(plan, profile, items), "quota damaged saved receipts");
    Console.WriteLine("PASS restored edit shadows remote file, history quota preserves both files");

    fs = OpenVolume(items);
    receipts.BeforeCommit = _ => throw new OperationCanceledException();
    try { Replace(); throw new IOException("receipt interruption missed"); }
    catch (OperationCanceledException) { }
    fs.ReleaseReads();

    items = Pending();
    Check(items.Count == 2 && !PcDrive.CanResume(plan, profile, items), "interrupted replacement resumed");
    var previous = items.Single(item => item.PreviousEdit);
    var incomplete = await items.Single(item => item.UnconfirmedStage(plan, profile)).InspectStage(plan, profile, default);
    string last = Path.Combine(root.FullName, "last.bin"), partial = Path.Combine(root.FullName, "partial.bin");
    await previous.CopyTo(last);
    await incomplete.ExportStage(plan, profile, partial, default);
    Check(File.ReadAllBytes(last) is [77] && File.ReadAllBytes(partial) is [99] &&
        !PcDrive.CanResume(plan, profile, Pending()), "export lost a version or enabled resume");
    Console.WriteLine("PASS interrupted replacement keeps both versions and remains on hold after export");
}
finally { root.Delete(true); }
