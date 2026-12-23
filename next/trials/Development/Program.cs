using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DKDrive;

// Drive the development callbacks without a mounted volume, rclone or a real server.
static void Check(bool ok, string step)
{
    if (!ok) throw new IOException(step);
}

static void CheckInterruptedSave(string mode)
{
    var temp = Directory.CreateTempSubdirectory("dk-save-");
    try
    {
        var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test" };
        var plan = new MountPlan("", temp.FullName, "");
        var state = plan.CachePath(profile);
        var stage = Directory.CreateDirectory(Path.Combine(state, "stage")).FullName;
        var history = Directory.CreateDirectory(Path.Combine(state, "history")).FullName;
        var receipts = new Receipts(state, profile.Id);
        bool space = mode.StartsWith("space-"), offline = false, failFlush = false;
        long free = long.MaxValue;
        string existing = Path.Combine(history, "old.partial");
        if (space) File.WriteAllBytes(existing, [55]);
        var fs = new PcDrive.EditVolume(stage, history, receipts, _ => offline ? throw new IOException("offline") : [],
            (_, _, _) => throw new IOException("unexpected download"), profile)
        {
            ReportChanges = _ => { }, CacheLimit = space ? 8192 : mode == "rejected" ? 4095 : long.MaxValue,
            HistorySpace = () => space || failFlush ? free : new DriveInfo(Path.GetPathRoot(history)).AvailableFreeSpace,
            BeforeHistoryFlush = () => { if (failFlush) throw new IOException("disk full", unchecked((int)0x80070070)); }
        };
        fs.LoadRoot();
        const string path = @"\report.txt", draft = @"\draft.tmp";
        List<RecoveryItem> Review() => PendingCache.ForReview(plan.WriteRoot(profile), state);
        void Write(object node, object handle, byte value)
        {
            var data = Marshal.AllocHGlobal(1);
            try
            {
                Marshal.WriteByte(data, value);
                Check(fs.Write(node, handle, data, 0, 1, false, false, out var written, out _) == 0 && written == 1,
                    "write failed");
            }
            finally { Marshal.FreeHGlobal(data); }
        }
        void Create(string name, byte value = 77)
        {
            Check(fs.Create(name, 0, 3, 0, null, 0, out var n, out var d, out _, out _) == 0, "create");
            try { Write(n, d, value); fs.Cleanup(n, d, name, 0); }
            finally { fs.Close(n, d); }
        }
        if (space)
        {
            Create(path);
            Create(draft, 99);
            string original = receipts.Record("report.txt"), incoming = receipts.Record("draft.tmp");
            var proof = File.ReadAllBytes(original);
            var otherProof = File.ReadAllBytes(incoming);
            string[] History() => Directory.GetFiles(history, "*", SearchOption.AllDirectories);
            byte ByteAt(string name)
            {
                using var input = File.Open(stage + name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Check(input.Length == 1, "length changed");
                return (byte)input.ReadByte();
            }
            void Intact()
            {
                Check(ByteAt(path) == 77 && ByteAt(draft) == 99 &&
                    File.ReadAllBytes(original).SequenceEqual(proof) && File.ReadAllBytes(incoming).SequenceEqual(otherProof),
                    "lost edit or receipt");
                Check(History() is [var only] && only == existing && File.ReadAllBytes(existing) is [55], "changed prior history");
            }
            bool rename = mode is "space-rename" or "space-offline";
            string name = rename ? draft : path;
            Check(fs.Open(name, 0, 3, out var n, out var d, out _, out _) == 0, "space open");
            int Save() => rename ? fs.Rename(n, d, draft, path, true) : mode == "space-shrink"
                ? fs.SetFileSize(n, d, 0, false, out _) : fs.Overwrite(n, d, 0, false, 0, out _);
            try
            {
                failFlush = mode == "space-flush";
                free = failFlush ? 4096 : 4095;
                Check(Save() == unchecked((int)0xC000007F) && fs.LastSpaceIssue == TrialDrive.SpaceIssue.Disk,
                    mode + " did not block mutation");
                Intact();
                free = 4096;
                failFlush = false;
                if (mode == "space-offline")
                {
                    void Probe(bool disconnected)
                    {
                        offline = disconnected;
                        fs.RefreshListing();
                        // Both edit names are local and intentionally bypass remote listing.
                        byte[] security = null;
                        fs.GetSecurityByName(@"\probe", out _, ref security);
                        Check(fs.Offline == disconnected, "unexpected connection state");
                    }
                    Probe(true);
                    Check(Save() < 0, "offline replacement");
                    Intact();
                    Probe(false);
                }
                Check(Save() == 0 && fs.LastSpaceIssue == TrialDrive.SpaceIssue.None, mode + " retry blocked");
                if (!rename) Write(n, d, 88);
                fs.Cleanup(n, d, path, 0);
            }
            finally { fs.Close(n, d); }
            Check(ByteAt(path) == (rename ? 99 : 88) && (rename ? !File.Exists(stage + draft) : ByteAt(draft) == 99) &&
                PcDrive.CanResume(plan, profile, Review()), "retry recovery");
            Check(File.ReadAllBytes(existing) is [55] && File.ReadAllBytes(History().Single(x => x != existing)) is [77],
                "wrong history after retry");
            Console.WriteLine($"PASS {mode} preserves history, both edits and receipts until retry");
            return;
        }
        if (mode == "replace-guard")
        {
            // Direct callback only. Never issue File.Replace on a mounted drive here.
            Create(path);
            Create(draft, 88);
            var original = File.ReadAllBytes(receipts.Record("report.txt"));
            var replacement = File.ReadAllBytes(receipts.Record("draft.tmp"));
            const uint reparse = 0x00200000, deleteAndWrite = 0x10002;
            foreach (var (opts, access) in new[] { (reparse, deleteAndWrite), (reparse, deleteAndWrite | 0x100081u),
                (0x01200060u, 0x0013008Au), (0x01200060u, 0x00130088u),
                (0x01001040u, 0x00010000u), (0x1000u, deleteAndWrite) })
            {
                int status = fs.Open(path, opts, access, out var n, out var d, out _, out _);
                Check(status == Fsp.FileSystemBase.STATUS_ACCESS_DENIED && n == null && d == null,
                    "unsafe open was not rejected before issuing a handle");
            }
            Check(fs.Create(@"\discard.tmp", 0x1000, deleteAndWrite, 0, null, 0,
                out var created, out var descriptor, out _, out _) == Fsp.FileSystemBase.STATUS_ACCESS_DENIED &&
                created == null && descriptor == null && !File.Exists(Path.Combine(stage, "discard.tmp")),
                "delete-on-close created a persistent file");
            Check(fs.Open(path, 0, 1, out var reopened, out var handle, out _, out _) == 0, "reopen after rejected swap");
            try { Check(((Stream)handle).ReadByte() == 77, "reopened wrong version"); }
            finally { fs.Close(reopened, handle); }
            Check(fs.BeginStop() && PcDrive.CanResume(plan, profile, Review()) &&
                File.ReadAllBytes(stage + path) is [77] && File.ReadAllBytes(stage + draft) is [88] &&
                File.ReadAllBytes(receipts.Record("report.txt")).SequenceEqual(original) &&
                File.ReadAllBytes(receipts.Record("draft.tmp")).SequenceEqual(replacement),
                "rejected open changed a file or recovery record");
            fs.ReleaseReads();
            var restored = new PcDrive.EditVolume(stage, history, new Receipts(state, profile.Id), _ => [],
                (_, _, _) => throw new IOException("unexpected download after restart"), profile)
                { ReportChanges = _ => { } };
            restored.RestoreLocal(Review());
            restored.LoadRoot();
            foreach (var (name, expected) in new[] { (path, 77), (draft, 88) })
            {
                Check(restored.Open(name, 0, 1, out var savedNode, out var savedFile, out _, out _) == 0,
                    "restart failed to reopen " + name);
                try
                {
                    var stream = (Stream)savedFile;
                    Check(stream.ReadByte() == expected && stream.ReadByte() == -1, "restart content mismatch");
                }
                finally { restored.Close(savedNode, savedFile); }
            }
            Check(restored.BeginStop() && Review().Count == 2 &&
                File.ReadAllBytes(receipts.Record("report.txt")).SequenceEqual(original) &&
                File.ReadAllBytes(receipts.Record("draft.tmp")).SequenceEqual(replacement),
                "restart changed recovery records");
            restored.ReleaseReads();
            Console.WriteLine("PASS replace guard preserves both versions and receipts across volume restart");
            return;
        }
        if (mode == "renamed")
        {
            Check(fs.Create(draft, 0, 3, 0, null, 0, out var a, out var first, out _, out _) == 0, "create");
            object b = null, second = null;
            try
            {
                Write(a, first, 77);
                Check(fs.Rename(a, first, draft, path, true) == 0, "writer rename");
                Check(fs.Open(path, 0, 3, out b, out second, out _, out _) == 0, "second writer");
                Write(b, second, 88);
            }
            finally { fs.Close(a, first); }
            try { fs.Cleanup(b, second, path, 0); }
            finally { fs.Close(b, second); }
            Check(PcDrive.CanResume(plan, profile, Review()) && File.ReadAllBytes(stage + path) is [88],
                "already sealed writer cancelled another save");
            Console.WriteLine("PASS closing a writer after successful rename preserves the next writer's save");
            return;
        }
        if (mode == "rejected")
        {
            Check(fs.Create(path, 0, 3, 0, null, 0, out var a, out var first, out _, out _) == 0, "create");
            try
            {
                Write(a, first, 77);
                Check(fs.Flush(a, first, out _) == 0, "flush");
                Check(fs.Open(path, 0, 3, out var b, out var second, out _, out _) == 0, "overwrite open");
                try { Check(fs.Overwrite(b, second, 0, false, 0, out _) < 0, "history limit ignored"); }
                finally { fs.Close(b, second); }
                fs.Cleanup(a, first, path, 0);
            }
            finally { fs.Close(a, first); }
            Check(PcDrive.CanResume(plan, profile, Review()) && File.ReadAllBytes(stage + path) is [77],
                "rejected overwrite invalidated another writer");
            Console.WriteLine("PASS rejected overwrite does not invalidate the successful writer");
            return;
        }
        Create(path);
        if (mode == "locked")
        {
            using (File.OpenRead(receipts.Record("report.txt")))
            {
                Check(fs.Open(path, 0, 3, out var n, out var d, out _, out _) == 0, "locked open");
                try { Check(fs.Overwrite(n, d, 0, false, 0, out _) < 0, "locked receipt ignored"); }
                finally { fs.Close(n, d); }
            }
            Check(PcDrive.CanResume(plan, profile, Review()) && File.ReadAllBytes(stage + path) is [77],
                "locked receipt lost the saved version");
            Console.WriteLine("PASS locked receipt prevents truncation and preserves the last save");
            return;
        }
        bool move = mode is "replace" or "writer-replace";
        bool close = mode is "close" or "shared-close";
        if (move) Create(draft);
        byte value = mode == "cleanup" ? (byte)99 : (byte)77;
        Check(fs.Open(move ? draft : path, 0, mode == "replace" ? 0x110080u : 3u, out var node, out var file, out _, out _) == 0,
            "reopen");
        object other = null, idle = null;
        if (mode == "shared-close")
            Check(fs.Open(path, 0, 3, out other, out idle, out _, out _) == 0, "second writer");
        receipts.BeforeCommit = _ => throw new OperationCanceledException();
        try
        {
            if (mode == "writer-replace") Write(node, file, value);
            if (move) fs.Rename(node, file, draft, path, true);
            else
            {
                Write(node, file, value);
                if (!close) fs.Cleanup(node, file, path, 0);
            }
            Check(close, "missed interruption");
        }
        catch (OperationCanceledException) when (!close) { }
        finally
        {
            receipts.BeforeCommit = null;
            if (mode == "writer-replace") fs.Cleanup(node, file, path, 0);
            fs.Close(node, file);
            if (idle != null) { fs.Cleanup(other, idle, path, 0); fs.Close(other, idle); }
        }
        void Held()
        {
            var items = Review();
            Check(items.Count == 2 && !PcDrive.CanResume(plan, profile, items) &&
                File.ReadAllBytes(items.Single(i => i.PreviousEdit).PathOnDisk) is [77] &&
                File.ReadAllBytes(items.Single(i => i.UnconfirmedStage(plan, profile)).PathOnDisk).Single() == value,
                mode + " reused a receipt after interruption");
        }
        Held();
        if (mode == "cleanup")
        {
            var saved = Review().Single(i => i.PreviousEdit).PathOnDisk;
            var folder = Path.GetDirectoryName(saved);
            string previous = receipts.Record("report.txt") + StageReceipt.PreviousSuffix;
            byte[] savedProof = File.ReadAllBytes(previous);
            failFlush = true;
            Check(fs.Open(path, 0, 3, out node, out file, out _, out _) == 0, "retry incomplete edit");
            try
            {
                Check(fs.Overwrite(node, file, 0, false, 0, out _) == unchecked((int)0xC000007F) &&
                    fs.LastSpaceIssue == TrialDrive.SpaceIssue.Disk, "retry ignored full disk");
                fs.Cleanup(node, file, path, 0);
            }
            finally { failFlush = false; fs.Close(node, file); }
            Held();
            Check(Directory.GetFiles(folder).Single() == saved && File.ReadAllBytes(previous).SequenceEqual(savedProof),
                "failed retry changed the last verified history");
            File.Copy(saved, Path.Combine(folder, Guid.NewGuid().ToString("N")));
            var copies = Directory.GetFiles(folder);
            Check(copies.Length == 2, "expected two recovery candidates");
            using (File.Open(copies[0], FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var available = Review();
                Check(available.Any(i => i.PreviousEdit && i.PathOnDisk == copies[1]) &&
                    !PcDrive.CanResume(plan, profile, available), "locked history hid a verified copy");
                using var secondLock = File.Open(copies[1], FileMode.Open, FileAccess.Read, FileShare.None);
                Check(Review().Single().UnconfirmedStage(plan, profile), "locked copies certified current bytes");
            }
            Held();
            Console.WriteLine("PASS locked snapshots do not hide another verified copy or certify the current edit");
        }
        Check(fs.Open(path, 0, 3, out node, out file, out _, out _) == 0, "no-op open");
        try { fs.Cleanup(node, file, path, 0); }
        finally { fs.Close(node, file); }
        Held();
        Check(fs.Open(path, 0, 0x110080, out node, out file, out _, out _) == 0, "rename-only open");
        try { Check(fs.Rename(node, file, path, draft, false) < 0, "rename certified an interrupted save"); }
        finally { fs.Close(node, file); }
        Held();
        Check(fs.Open(path, 0, 3, out node, out file, out _, out _) == 0, "retry open");
        try { Write(node, file, 88); fs.Cleanup(node, file, path, 0); }
        finally { fs.Close(node, file); }
        Check(PcDrive.CanResume(plan, profile, Review()) && File.ReadAllBytes(stage + path) is [88],
            "completed retry remained blocked");
        Console.WriteLine($"PASS {mode} interruption stays unconfirmed until an actual new save");
    }
    finally { temp.Delete(true); }
}

static void CheckRefresh(string stage, string history, string reads, Receipts receipts, Profile profile, int cycles)
{
    const string name = @"\read.bin";
    byte[] remote = new byte[65537];
    Action refreshDuringRead = null;
    byte[] Receive(CancellationToken cancel)
    {
        var data = remote.ToArray();
        if (refreshDuringRead != null)
        {
            refreshDuringRead();
            if (cancel.CanBeCanceled) Check(cancel.IsCancellationRequested, "obsolete download not cancelled");
        }
        // Emulate an old response that completed just before cancellation.
        return data;
    }
    var fs = new PcDrive.EditVolume(stage, history, receipts,
        _ => [new Entry("read.bin", false, remote.Length, 1)], (_, _, cancel) =>
        {
            var path = Path.Combine(reads, Guid.NewGuid().ToString("N"));
            var data = Receive(cancel);
            File.WriteAllBytes(path, data);
            return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
        }, profile)
    {
        FetchSmall = (_, _) => Receive(default),
        ReportChanges = _ => { },
        CacheLimit = 4 << 20
    };
    fs.LoadRoot();
    bool Matches(object node, object handle, byte[] expected)
    {
        // Exercise the actual read callback, including partial last blocks and EOF.
        const int block = 16381;
        var buffer = Marshal.AllocHGlobal(block);
        try
        {
            byte[] actual = new byte[expected.Length];
            for (int offset = 0; offset < actual.Length;)
            {
                int status = fs.Read(node, handle, buffer, (ulong)offset, block, out uint count);
                if (status != 0 || count == 0 || count > block || count > actual.Length - offset) return false;
                Marshal.Copy(buffer, actual, offset, (int)count);
                offset += (int)count;
            }
            return fs.Read(node, handle, buffer, (ulong)actual.Length, block, out var end) == unchecked((int)0xc0000011) &&
                end == 0 && SHA256.HashData(actual).SequenceEqual(SHA256.HashData(expected));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    int[] sizes = [65537, 65536, 65536, 0, 131072];
    for (int i = 0; i < cycles * sizes.Length; i++)
    {
        int length = sizes[i % sizes.Length];
        Check(fs.Open(name, 0, 1, out var oldNode, out var old, out _, out _) == 0, "first open");
        try
        {
            var previous = remote;
            remote = new byte[length];
            new Random(i).NextBytes(remote);
            fs.RefreshListing();
            Check(fs.Open(name, 0, 1, out var node, out var current, out var info, out _) == 0, "open after refresh");
            try
            {
                Check(info.FileSize == (ulong)length && Matches(node, current, remote) && Matches(oldNode, old, previous),
                    "refresh mixed old and new contents");
            }
            finally { fs.Close(node, current); }
        }
        finally { fs.Close(oldNode, old); }
    }
    foreach (int length in new[] { 65536, 65537 })
    {
        remote = new byte[length];
        fs.RefreshListing();
        int remaining = 2;
        refreshDuringRead = () =>
        {
            remote[0]++;
            fs.RefreshListing();
            if (--remaining == 0) refreshDuringRead = null;
        };
        Check(fs.Open(name, 0, 1, out _, out _, out _, out _) < 0 && remaining == 0,
            "second stale response was returned or retried indefinitely");
        Check(fs.Open(name, 0, 1, out var node, out var handle, out _, out _) == 0, "stable reopen");
        try { Check(Matches(node, handle, remote), "obsolete response became the cached copy"); }
        finally { fs.Close(node, handle); }
    }
    Console.WriteLine("PASS late memory and disk responses are discarded, retry is bounded and stable reopen succeeds");
    fs.ReleaseReads();
    Check(!Directory.EnumerateFiles(reads).Any() && !Directory.EnumerateFiles(stage).Any(), "read left a copy");
    Console.WriteLine($"PASS memory and disk read callbacks preserve open handles across {cycles * sizes.Length} changes");
}

static void CheckRemovedFolders(int changes, bool reuse = false, bool interrupt = false)
{
    var root = Directory.CreateTempSubdirectory("dk-folders-");
    try
    {
        string Area(string name) => root.CreateSubdirectory(name).FullName;
        string stage = Area("stage"), reads = Area("reads");
        var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test" };
        int version = 0;
        bool offline = false;
        string Folder() => "folder-" + (reuse ? version % 2 : version);
        Entry[] List(string dir) => dir switch
        {
            _ when offline => throw new IOException("listing interrupted"),
            "" => [new Entry(Folder(), true, 0)],
            _ when dir == Folder() => [new Entry("sub", true, 0)],
            _ when dir == Folder() + @"\sub" => [new Entry("item", false, 65537)],
            _ => throw new InvalidOperationException("queried a removed folder")
        };
        var fs = new PcDrive.EditVolume(stage, Area("history"), new Receipts(root.FullName, profile.Id),
            List, (_, _, _) =>
            {
                var path = Path.Combine(reads, Guid.NewGuid().ToString("N"));
                byte[] data = new byte[65537];
                data[0] = (byte)version;
                File.WriteAllBytes(path, data);
                return new Downloaded(path, Convert.ToHexString(SHA256.HashData(data)));
            }, profile) { ReportChanges = _ => { }, CacheLimit = 4 << 20 };
        fs.LoadRoot();
        using var process = Process.GetCurrentProcess();
        var timer = Stopwatch.StartNew();
        var cpu = process.TotalProcessorTime;
        for (int i = 0; i < changes; i++)
        {
            string name = @"\" + Folder() + @"\sub\item";
            Check(fs.Open(name, 0, 1, out var node, out var handle, out _, out _) == 0, "nested open");
            try
            {
                version++;
                if (interrupt)
                {
                    offline = true;
                    fs.RefreshListing();
                    Check(fs.Open(name, 0, 1, out _, out _, out _, out _) < 0 && fs.Offline,
                        "offline listing exposed a stale path");
                    offline = false;
                }
                fs.RefreshListing();
                Check(fs.Open(name, 0, 1, out _, out _, out _, out _) < 0, "removed file reopened");
                Check(((FileStream)handle).ReadByte() == (byte)i, "removed folder invalidated an open read");
            }
            finally { fs.Close(node, handle); }
            Check(!Directory.EnumerateFiles(reads).Any(), "removed folder retained a closed read");
            Check(fs.OriginCount == 0 && fs.OriginFolderCount == 0, "removed path retained in the live baseline map");
            if (changes > 1)
            {
                if (i == 49 || (i + 1) % 500 == 0)
                {
                    long managed = GC.GetTotalMemory(true);
                    process.Refresh();
                    Console.WriteLine($"folders={i + 1} reuse={reuse} origins={fs.OriginCount} elapsed={timer.Elapsed.TotalSeconds:F1}s " +
                        $"cpu={(process.TotalProcessorTime - cpu).TotalSeconds:F2}s handles={process.HandleCount} " +
                        $"managed={managed} private={process.PrivateMemorySize64}");
                }
                Thread.Sleep(40);
            }
        }
        fs.ReleaseReads();
        Check(!Directory.EnumerateFiles(stage).Any(), "remote read created an edit");
        Console.WriteLine($"PASS {changes} removed folders release closed reads and preserve active handles, offline={interrupt}");
    }
    finally { root.Delete(true); }
}

static void CheckOriginHistory()
{
    var temp = Directory.CreateTempSubdirectory("dk-origin-");
    try
    {
        var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test" };
        var plan = new MountPlan("", temp.FullName, "");
        var state = plan.CachePath(profile);
        string Area(string name) => Directory.CreateDirectory(Path.Combine(state, name)).FullName;
        string[] files = ["steady", "returned", "changed"];
        int pass = 0;
        var fs = new PcDrive.EditVolume(Area("stage"), Area("history"), new Receipts(state, profile.Id),
            _ => files.Where(name => pass != 1 || name != "returned")
                .Select(name => new Entry(name, false, 1, 1)).ToArray(),
            (_, _, _) => throw new InvalidOperationException("unexpected disk read"), profile)
        {
            ReportChanges = _ => { },
            FetchSmall = (name, _) => [name == "changed" && pass == 1 ? (byte)52 : (byte)41]
        };
        fs.LoadRoot();
        for (; pass < 4; pass++)
        {
            fs.RefreshListing();
            foreach (var name in files)
            {
                var status = fs.Open(@"\" + name, 0, 1, out var node, out var handle, out _, out _);
                if (name == "returned" && pass == 1) { Check(status < 0, "missing file visible"); continue; }
                Check(status == 0, "origin open");
                fs.Close(node, handle);
            }
            Check(fs.OriginCount == (pass == 0 ? 3 : 1), "ambiguous origin became trusted");
        }
        foreach (var name in files)
        {
            const string draft = @"\incoming.tmp";
            Check(fs.Create(draft, 0, 3, 0, null, 0, out var node, out var handle, out _, out _) == 0, "new edit");
            try
            {
                Check(fs.Rename(node, handle, draft, @"\" + name, true) == 0, "move edit");
                fs.Cleanup(node, handle, @"\" + name, 0);
            }
            finally { fs.Close(node, handle); }
        }
        var items = PendingCache.ForReview(plan.WriteRoot(profile), state);
        var expected = Convert.ToHexString(SHA256.HashData(new byte[] { 41 }));
        Check(items.Count == files.Length && items.All(i => i.Complete && i.Receipt != null &&
            i.Receipt.Baseline == (i.Name == "steady" ? expected : null)), "wrong receipt baseline");
        Console.WriteLine("PASS repeated names and reverted bytes stay ambiguous, steady baseline survives");
    }
    finally { temp.Delete(true); }
}

static async Task CheckOverlappingReads(bool obsolete)
{
    var temp = Directory.CreateTempSubdirectory("dk-refresh-");
    try
    {
        var profile = new Profile { DirTime = obsolete ? 120 : 0 };
        using var enteredA = new ManualResetEventSlim();
        using var enteredB = new ManualResetEventSlim();
        using var finishA = new ManualResetEventSlim();
        using var finishB = new ManualResetEventSlim();
        var wait = TimeSpan.FromSeconds(10);
        int a = 0, b = 0;
        var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
            temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id),
            _ => [new Entry("a", false, 1), new Entry("b", false, 1)],
            (_, _, _) => throw new InvalidOperationException("unexpected disk read"), profile)
        {
            ReportChanges = _ => { },
            FetchSmall = (name, _) =>
            {
                if (name == "a")
                {
                    Interlocked.Increment(ref a);
                    enteredA.Set();
                    Check(finishA.Wait(wait), "stalled old read");
                    if (obsolete) throw new OperationCanceledException();
                    return [11];
                }
                Interlocked.Increment(ref b);
                enteredB.Set();
                Check(finishB.Wait(wait), "stalled new read");
                return [22];
            }
        };
        fs.LoadRoot();
        int Open(string name)
        {
            int status = fs.Open(@"\" + name, 0, 1, out var node, out var handle, out _, out _);
            if (status < 0) return status;
            try { return ((byte[])handle).Single(); }
            finally { fs.Close(node, handle); }
        }
        var first = Task.Run(() => Open("a"));
        Task<int> second = null;
        try
        {
            Check(enteredA.Wait(wait), "first open missing");
            if (obsolete) fs.RefreshListing();
            second = Task.Run(() => Open("b"));
            Check(enteredB.Wait(wait), "second open missing");
            finishA.Set();
            int result = await first.WaitAsync(wait);
            Check(obsolete ? result < 0 : result == 11, "first open status");
        }
        finally { finishA.Set(); finishB.Set(); }
        Check(await second.WaitAsync(wait) == 22 && a == 1 && b == 1,
            $"overlap caused redundant transfers: obsolete={obsolete}, a={a}, b={b}");
        if (!obsolete)
            Check(Open("b") == 22 && b == 2, "zero directory lifetime ignored after reads finished");
        Console.WriteLine($"PASS overlapping readers survive {(obsolete ? "old cancellation" : "timer expiry")}");
    }
    finally { temp.Delete(true); }
}

if (args is ["--vm-review" or "--vm-review-list"])
{
    try { ReviewChecks.Run(args[0] == "--vm-review-list"); }
    catch (Exception e) { Console.Error.WriteLine(e); Environment.ExitCode = 1; }
    return;
}
if (args.Length != 0 && args[0] == "--vm-replace")
{
    Environment.ExitCode = ReplaceChecks.Run(args);
    return;
}
if (args.Length != 0 && args[0] is "--soak" or "--soak-reuse")
{
    int changes = 2000;
    if (args.Length > 2 || args.Length == 2 && (!int.TryParse(args[1], out changes) || changes < 1))
        throw new ArgumentException("Expected a positive folder count");
    CheckRemovedFolders(changes, reuse: args[0] == "--soak-reuse");
    return;
}
if (args.Length != 0 && args[0] == "--soak-watch")
{
    int rounds = 2000;
    if (args.Length > 2 || args.Length == 2 && (!int.TryParse(args[1], out rounds) || rounds < 1))
        throw new ArgumentException("Expected a positive watch count");
    WatchChecks.Repeat(rounds);
    return;
}
if (args is ["--verify-notifications"])
{
    NotificationChecks.Run();
    return;
}
if (args.Length != 0 && args[0] == "--soak-notifications")
{
    int rounds = 2000;
    if (args.Length > 2 || args.Length == 2 && (!int.TryParse(args[1], out rounds) || rounds < 1))
        throw new ArgumentException("Expected a positive notification count");
    NotificationChecks.Repeat(rounds);
    return;
}
if (args is ["--verify-watch"])
{
    WatchChecks.Run();
    return;
}
if (args is ["--verify-offline-changes"])
{
    OfflineChangeChecks.Run();
    return;
}
if (args is ["--verify-origins"])
{
    OriginChecks.Run();
    return;
}
if (args is ["--verify-edit-base"])
{
    EditBaseChecks.Run();
    return;
}
if (args is ["--verify-explorer-writes"])
{
    ExplorerWriteChecks.Run();
    return;
}
if (args is ["--verify-retention"])
{
    VerifiedRetentionChecks.Run();
    return;
}
if (args is ["--verify-bulk-stop"])
{
    BulkStopChecks.Run();
    return;
}
if (args is ["--many-folders"])
{
    FolderChecks.Run();
    return;
}
if (args is ["--verify-replace-guard"])
{
    CheckInterruptedSave("replace-guard");
    return;
}
if (args is ["--verify-recovery"])
{
    RecoveryChecks.Run();
    await TransferChecks.Recovery();
    return;
}
if (args is ["--verify-startup"])
{
    StartupChecks.Run();
    return;
}
if (args is ["--large-list"])
{
    ListingChecks.Run();
    return;
}
if (args.Length != 0 && args[0] == "--repeat-queue")
{
    int rounds = 100;
    if (args.Length > 2 || args.Length == 2 && (!int.TryParse(args[1], out rounds) || rounds < 1))
        throw new ArgumentException("Expected a positive queue test count");
    await QueuedReadChecks.Repeat(rounds);
    return;
}
if (args is ["--verify-queue"])
{
    await QueuedReadChecks.Run();
    return;
}
if (args.Length != 0 && args[0] is "--verify-crash" or "--crash-worker")
{
    Environment.ExitCode = await CrashChecks.Run(args);
    return;
}
if (args is ["--verify-space"])
{
    foreach (var mode in new[] { "space-flush", "space-overwrite", "space-shrink", "space-rename", "space-offline" })
        CheckInterruptedSave(mode);
    return;
}
if (args is ["--verify-batch"])
{
    CacheChecks.Batches();
    return;
}
if (args is ["--cache-cycles"])
{
    CacheCycleChecks.Run();
    return;
}
if (args is ["--verify-cache-race"])
{
    CacheRaceChecks.Run();
    return;
}
if (args is ["--verify-cache-history"])
{
    CacheCycleChecks.History();
    return;
}
if (args is ["--verify-fit"])
{
    CacheChecks.Fit();
    return;
}
if (args is ["--verify-reclaim"])
{
    CacheChecks.Reclaim();
    return;
}
if (args is ["--verify-pressure"])
{
    CacheChecks.Pressure();
    return;
}
if (args is ["--large-cache"])
{
    CacheChecks.Large();
    return;
}
if (args is ["--verify-first-read"])
{
    CacheChecks.FirstRead();
    return;
}
if (args is ["--candidate-cost"])
{
    CacheChecks.CandidateCost();
    return;
}
if (args is ["--profile-cache"])
{
    CacheChecks.ProfileCache();
    return;
}
if (args is ["--bulk-cache"] or ["--mixed-cache"])
{
    CacheChecks.Bulk(args[0] == "--mixed-cache");
    return;
}
if (args is ["--verify-cleanup"])
{
    CacheChecks.Concurrent();
    return;
}
if (args is ["--verify-cache"])
{
    CacheChecks.Run();
    return;
}
if (args is ["--verify-transfer"])
{
    await TransferChecks.Run();
    return;
}
CheckRemovedFolders(1, interrupt: true);
CheckRemovedFolders(1);
CheckOriginHistory();
await CheckOverlappingReads(true);
await CheckOverlappingReads(false);
foreach (string mode in new[] { "locked", "rejected", "renamed", "shared-close", "replace", "writer-replace", "cleanup", "close" })
    CheckInterruptedSave(mode);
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
    CheckRefresh(stage, history, reads, receipts, profile, args is ["--repeat-refresh"] ? 100 : 1);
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
    foreach (string change in new[] { "same-size", "missing-receipt", "extra-file" })
    {
        var cmd = new ProcessStartInfo();
        cmd.ArgumentList.Add("mount");
        cmd.ArgumentList.Add($"dk{profile.Id:N}:");
        cmd.Environment["RCLONE_RC_PASS"] = "test";
        using var session = new PcDrive(plan, profile, cmd, () => throw new IOException("timeout"))
            { ResumeItems = items };
        string record = receipts.Record("report.txt");
        byte[] proof = File.ReadAllBytes(record);
        try
        {
            session.PrepareVolume(1, (_, _) =>
            {
                if (change == "same-size") File.WriteAllBytes(stage + report, [78]);
                if (change == "missing-receipt") File.Delete(record);
                if (change == "extra-file") File.WriteAllBytes(stage + draft, [79]);
                return [new Entry("report.txt", false, 1)];
            });
            throw new IOException("accepted stale review: " + change);
        }
        catch (RecoveryChanged) { }
        if (change == "same-size") File.WriteAllBytes(stage + report, [77]);
        if (change == "missing-receipt") File.WriteAllBytes(record, proof);
        if (change == "extra-file") File.Delete(stage + draft);
    }
    Console.WriteLine("PASS resume rejects changed bytes, missing receipts and extra files during startup");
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
    // RestoreLocal has not opened the destination yet. Even if its first
    // replacement fails after retiring the receipt, a rename cannot seal it.
    using (File.Open(stage + report, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
    {
        Check(Replace() < 0, "locked destination was replaced");
    }
    Check(!PcDrive.CanResume(plan, profile, Pending()) && File.ReadAllBytes(stage + report) is [77] &&
        File.ReadAllBytes(stage + draft) is [99], "locked replacement lost a version");
    Check(fs.Open(report, 0, 0x110080, out node, out file, out _, out _) == 0, "restore rename open");
    try { Check(fs.Rename(node, file, report, @"\other.txt", false) < 0, "locked replacement certified by rename"); }
    finally { fs.Close(node, file); }
    Console.WriteLine("PASS locked destination keeps both files and cannot be confirmed by rename");
    receipts.BeforeCommit = _ => throw new OperationCanceledException();
    try { Replace(); throw new IOException("receipt interruption missed"); }
    catch (OperationCanceledException) { }
    fs.ReleaseReads();

    using (File.Open(stage + report, FileMode.Open, FileAccess.Read, FileShare.None))
        Check(Pending().Any(item => item.PreviousEdit), "locked edit hid the previous save");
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
    string archive = Path.Combine(root.FullName, "archive");
    string preserved = await previous.Preserve(archive, profile.Id);
    List<RecoveryItem> RemovedCopies()
    {
        var rows = new List<RecoveryItem> { previous with { RemovedProfileId = profile.Id } };
        RecoveryItem.AppendSavedCopies(archive, [], rows);
        return rows;
    }
    Check(RemovedCopies().Count == 1, "verified history appeared twice after profile removal");
    File.WriteAllBytes(preserved, [78]);
    Check(RemovedCopies().Count == 2 && File.ReadAllBytes(preserved) is [78],
        "edited archive copy was hidden or overwritten");
    Console.WriteLine("PASS verified history appears once and changed archive copies stay visible");
    foreach (string suffix in new[] { ".", " " })
    {
        string plain = Path.Combine(root.FullName, "ambiguous.txt");
        try
        {
            await plan.ExportLocalCopy(previous, plain + suffix, default);
            throw new InvalidOperationException("ambiguous recovery name accepted");
        }
        catch (IOException) { }
        Check(!File.Exists(plain), "export silently used a different file name");
        try
        {
            await incomplete.ExportStage(plan, profile, plain + suffix, default);
            throw new InvalidOperationException("ambiguous stage export accepted");
        }
        catch (IOException) { }
        Check(!File.Exists(plain), "stage export silently used a different file name");
    }
    Console.WriteLine("PASS local recovery export rejects trailing dots and spaces");
}
finally { root.Delete(true); }
