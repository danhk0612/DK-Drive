using DKDrive;
using Fsp;
using System.Diagnostics;


sealed record Session(string Folder, int Port, string Password, Guid Id, string Drive, string Prefix, string Mode, int HttpPort, string Token, int Control = 0, string ControlToken = null, string RemoteSpec = null)
{
    public string Root => Path.Combine(Path.GetTempPath(), Folder);
    public Profile Profile => new() { Id = Id, Drive = Drive, Name = "DK trial", Host = "127.0.0.1", Port = Port, User = "test", Timeout = 4, DirTime = Mode == "normal" ? 3 : 30 };
    public MountPlan Plan => new(Environment.GetEnvironmentVariable("DK_TEST_RCLONE"), Root, Path.Combine(Root, "trust"));
    public string First => Path.Combine(Prefix, "가", "작업.txt");
    public string Large => Path.Combine(Prefix, "가", "sample000.txt");
    public string Second => Path.Combine(Prefix, "나", "작업.txt");

    public bool QuotaTest => Mode is "quota" or "edge";

    public void Run()
    {
        if (!Folder.StartsWith("dk-nested-") || Folder != Path.GetFileName(Folder) ||
            !ProfileStore.ValidDrive(Drive) || Environment.GetLogicalDrives().Contains(Drive + @"\") ||
            Prefix != "dk" + Id.ToString("N")) throw new IOException("Unexpected trial scope");
        var state = Plan.CachePath(Profile);
        var stage = Directory.CreateDirectory(Path.Combine(state, "stage")).FullName;
        var reads = Directory.CreateDirectory(Path.Combine(state, "reads")).FullName;
        var history = Directory.CreateDirectory(Path.Combine(state, "history")).FullName;
        if (QuotaTest) File.WriteAllText(Path.Combine(history, "prior.partial"), "older");
        var receipts = new Receipts(state, Id);
        int downloads = 0;
        using var reader = new Reader(HttpPort, Token);
        Downloaded Fetch(string name, long size)
        {
            string path = Receipts.Child(reads, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var digest = reader.FetchRemote(name, path, size, RemoteSpec, Control, ControlToken);
            downloads++;
            return new Downloaded(path, digest);
        }
        void Mkdir(string name)
        {
            SftpCreate.Create(Plan, Profile, Password, name, true, CancellationToken.None);
            reader.Invalidate(Path.GetDirectoryName(name), Control, ControlToken);
        }
        if (RemoteSpec != $"dk{Id:N}:") throw new IOException("Unexpected trial remote");
        Entry[] List(string relative) => reader.ListRemote(relative, RemoteSpec, Control, ControlToken);
        byte[] FetchSmall(string name, long size)
        {
            var data = reader.FetchSmall(name, size, RemoteSpec, Control, ControlToken);
            downloads++;
            return data;
        }
        var fs = new TrialDrive(stage, Prefix, history, receipts, List, Fetch, Mkdir,
            () => reader.Invalidate(null, Control, ControlToken), Profile.DirTime * 1000L,
            Mode switch { "quota" => 3 * 4096, "edge" => 4 * 4096 - 1, _ => (long)Profile.SizeGB << 30 })
        {
            FetchSmall = QuotaTest || Mode == "saved" ? FetchSmall : null
        };
        using var host = new FileSystemHost(fs)
        {
            SectorSize = 512,
            SectorsPerAllocationUnit = 8,
            FileInfoTimeout = 0,
            CasePreservedNames = true,
            FlushAndPurgeOnCleanup = true,
            FileSystemName = "DKTrial"
        };

        int commits = 0;

        if (Mode == "gap")
            receipts.BeforeCommit = name =>
            {
                if (name == First && ++commits == 20)
                {
                    Console.WriteLine("gap");
                    Thread.Sleep(TimeSpan.FromSeconds(15));
                    throw new TimeoutException();
                }
            };
        if (host.Mount(Drive, null, true, 0) < 0) throw new IOException("mount");
        try
        {
            Console.WriteLine("ready");
            while (Console.ReadLine() is string command)
            {
                if (command == "refresh")
                {
                    fs.RequestRefresh();
                    Console.WriteLine("queued");
                }
                else if (command == "state") Console.WriteLine(fs.Offline ? "offline" : "online");
                else if (command == "stats") Console.WriteLine($"{fs.MetadataRequests}/{downloads}");
                else if (command == "builds") Console.WriteLine(fs.ListingBuilds);
                else if (command == "hits") Console.WriteLine(fs.MemoryHits);
                else throw new IOException("Unknown test command");
            }
            if (fs.Failed) throw new IOException("callback");
        }
        finally { host.Unmount(); }
    }

    // Never issue blocking Windows I/O from the process serving that same volume.
    public void Exercise(Process child, Action disconnect)
    {
        string On(string path) => Drive + @"\" + path;
        static void Check(bool ok, string text) { if (!ok) throw new IOException(text); }
        void StopPoint()
        {
            child.Kill();
            if (!child.WaitForExit(8000)) throw new TimeoutException("worker stop");
        }
        string parent = Path.GetDirectoryName(First);
        var clock = Stopwatch.StartNew();
        Check(Directory.GetFiles(On(parent)).Length == 101, "cold count");
        double cold = clock.Elapsed.TotalMilliseconds;
        string Stats()
        {
            child.StandardInput.WriteLine("stats");
            return child.StandardOutput.ReadLine();
        }
        string queries = Stats();
        var repeated = new List<double>();
        for (int i = 0; i < 5; i++)
        {
            clock.Restart();
            Check(Directory.GetFiles(On(parent)).Length == 101, "repeat count");
            repeated.Add(clock.Elapsed.TotalMilliseconds);
        }
        Check(queries == "3/0" && Stats() == queries, "folder cache");
        child.StandardInput.WriteLine("builds");
        Check(child.StandardOutput.ReadLine() == "1", "same listing sorted repeatedly");
        Console.WriteLine($"WIN32 first={cold:F2}ms warmMedian={repeated.Order().ElementAt(2):F2}ms no extra directory requests");
        Check(File.ReadAllText(On(First)) == "first!" && File.ReadAllText(On(Second)) == "second" && Stats() == "4/2", "siblings");
        using (var cached = File.OpenRead(On(First)))
        {
            cached.Position = 3;
            Check(cached.ReadByte() == 's' && cached.Length == 6, "memory seek");
            cached.Position = 6;
            Check(cached.ReadByte() == -1, "memory EOF");
        }
        child.StandardInput.WriteLine("hits");
        Check(int.Parse(child.StandardOutput.ReadLine()) > 0 && Stats() == "4/2", "repeat read missed memory");
        Console.WriteLine("PASS cached seek and EOF without another download");
        if (QuotaTest || Mode == "saved")
        {
            Check(!Directory.EnumerateFiles(Path.Combine(Plan.CachePath(Profile), "reads")).Any(), "small read touched disk");
            Console.WriteLine("PASS small reads without disk staging");
        }
        Check(!PendingCache.HasPending(Plan.WriteRoot(Profile)), "read-only access must not create pending edits");
        string sub = Path.Combine(parent, "하위 폴더");
        clock.Restart(); Directory.CreateDirectory(On(sub));
        Check(Directory.Exists(On(sub)) && Directory.GetFiles(On(sub)).Length == 0, "child mkdir");
        Console.WriteLine($"WIN32 mkdir+list {clock.Elapsed.TotalMilliseconds:F2}ms");
        Check(!PendingCache.HasPending(Plan.WriteRoot(Profile)), "empty remote folder incorrectly staged");
        Console.WriteLine("PASS nested mkdir, two distinct same-name files, no phantom edits");
        void Refresh()
        {
            child.StandardInput.WriteLine("refresh");
            Check(child.StandardOutput.ReadLine() == "queued", "refresh request");
        }
        string Remote(string relative) => Receipts.Child(Path.Combine(Root, "server"), relative);
        void NoPreview()
        {
            string previewRoot = Path.Combine(Plan.CachePath(Profile), "preview");
            Check(!Directory.Exists(previewRoot) || !Directory.EnumerateFileSystemEntries(previewRoot).Any(),
                "unused preview retained");
        }
        if (Mode == "normal")
        {
            string sample = Path.Combine(parent, "sample009.txt");
            using (var preview = File.Open(On(sample), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                Check(preview.ReadByte() == 'x', "preview read");
                preview.SetLength(preview.Length);
                preview.Flush(true);
                Check(!PendingCache.HasPending(Plan.WriteRoot(Profile)), "unmodified open reported pending");
                File.WriteAllText(Remote(sample), "y");
                Refresh();
                Check(File.Exists(On(sample)), "preview disappeared during refresh");
                preview.Position = 0;
                Check(preview.ReadByte() == 'x', "preview revision changed");
            }
            NoPreview();
            Check(!PendingCache.HasPending(Plan.WriteRoot(Profile)), "preview close left pending edit");
            Check(File.ReadAllText(On(sample)) == "y", "preview shadowed refreshed server");
            File.WriteAllText(Remote(sample), "x");
            Refresh();
            Check(File.ReadAllText(On(sample)) == "x", "sample not refreshed");
            Console.WriteLine("PASS read-write preview, same length and flush left no pending data after refresh");
        }
        if (QuotaTest)
        {
            string target = On(First);
            string next = On(Path.Combine(parent, "new.tmp"));
            File.WriteAllText(target, "saved1");
            File.WriteAllText(next, "saved2");
            File.Move(next, target, true);
            File.WriteAllText(next, "draft3");
            static void Full(Action change)
            {
                try { change(); }
                catch (IOException e) when ((e.HResult & 0xffff) == 112) { return; }
                throw new IOException("history limit did not refuse edit");
            }
            Full(() => File.WriteAllText(target, "lost"));
            Full(() => File.AppendAllText(target, "!"));
            Full(() => { using var file = File.OpenWrite(target); file.SetLength(1); });
            Full(() => File.Move(next, target, true));
            Full(() => File.WriteAllText(On(Second), "rejected"));
            Check(File.ReadAllText(On(Second)) == "second", "rejected first edit changed original");
            Check(PendingCache.CountPending(Plan.WriteRoot(Profile)) == 2, "rejected first edit entered stage");
            NoPreview();
            Check(File.ReadAllText(target) == "saved2" && File.ReadAllText(next) == "draft3", "quota changed edits");
            string history = Path.Combine(Plan.CachePath(Profile), "history");
            var actual = Directory.GetFiles(history, "*", SearchOption.AllDirectories).Select(File.ReadAllText).Order().ToArray();
            Check(actual.SequenceEqual(new[] { "first!", "older", "saved1" }), "history changed at quota");
            Console.WriteLine($"PASS {Mode} existing partial counted, overwrite/append/truncate/replace refused");
            child.StandardInput.Close();
            return;
        }
        if (Mode == "large")
        {
            const int size = 64 * 1024 * 1024;
            string state = Plan.CachePath(Profile);
            string history = Path.Combine(state, "history", Path.GetFileName(new Receipts(state, Id).Record(Large)));
            string[] Cached() => Directory.GetFiles(Path.Combine(state, "reads")).Where(x => new FileInfo(x).Length == size).ToArray();
            static string Digest(Stream stream)
            {
                stream.Position = 0;
                return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
            }
            using var previous = File.Open(On(Large), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] expected = File.ReadAllBytes(Remote(Large));
            string original = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected));
            Check(Digest(previous) == original && Cached().Length == 1, "large cached read");
            string prior = original;
            for (int i = 0; i < 2; i++)
            {
                int offset = size / 2 + i;
                expected[offset] ^= 0xff;
                clock.Restart();
                using (var file = File.Open(On(Large), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    file.Position = offset;
                    file.WriteByte(expected[offset]);
                    file.Flush(true);
                }
                double elapsed = clock.Elapsed.TotalMilliseconds;
                var snapshots = Directory.GetFiles(history);
                Console.WriteLine($"64MiB save={i + 1} ms={elapsed:F2} cache={Cached().Length} history={snapshots.Length}");
                Check(Cached().Length == 0, "duplicate read cache after first edit");
                Check(snapshots.Length == i + 1 && snapshots.Any(path =>
                {
                    using var saved = File.OpenRead(path);
                    return Digest(saved) == prior;
                }), "previous large revision lost");
                prior = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected));
                using var current = File.OpenRead(On(Large));
                Check(Digest(current) == prior && Digest(previous) == original, "large handle isolation");
            }
            previous.Dispose();
            Refresh();
            Check(File.Exists(On(Large)) && Directory.GetFiles(history).Length == 2, "refresh removed history");
            child.StandardInput.Close();
            return;
        }
        if (Mode == "normal")
        {
            var added = Path.Combine(parent, "변경 #1 ] %2F.txt");
            var removed = Path.Combine(parent, "sample000.txt");
            Check(File.ReadAllText(On(removed)) == "x", "read before deletion");
            File.Move(Remote(removed), Remote(added));
            using var prior = File.Open(On(First), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var stamp = File.GetLastWriteTimeUtc(Remote(First));
            File.WriteAllText(Remote(First), "fresh!");
            File.SetLastWriteTimeUtc(Remote(First), stamp);
            Refresh();
            var after = Directory.GetFiles(On(parent));
            Check(after.Contains(On(added)) && !after.Contains(On(removed)) && !File.Exists(On(removed)), "stale listing");
            Check(File.ReadAllText(On(First)) == "fresh!", "equal-size equal-time read");
            var bytes = new byte[6];
            prior.ReadExactly(bytes);
            Check(bytes.AsSpan().SequenceEqual("first!"u8), "previous open version changed");
            Check(File.ReadAllText(On(added)) == "x" && !PendingCache.HasPending(Plan.WriteRoot(Profile)), "read polluted stage");
            File.WriteAllText(Remote(First), "first!");
            Refresh();
            Check(File.ReadAllText(On(First)) == "first!", "restored server contents");
            Console.WriteLine("PASS server add/remove and equal-size equal-time external edit");
            // Simulate a concurrent growth between listing and open.
            File.WriteAllText(Remote(added), "changed-length");
            Check(File.ReadAllText(On(added)) == "changed-length", "partial data or failed first open");
            Check(Directory.GetFiles(On(parent)).Contains(On(added)) && new FileInfo(On(added)).Length == 14, "refreshed length");
            Console.WriteLine("PASS first open after growth: rejected stale length and read all 14 bytes");
            Refresh();
            Check(Directory.GetFiles(On(parent)).Contains(On(added)), "missing file before shrink");
            File.WriteAllBytes(Remote(added), []);
            Check(File.ReadAllBytes(On(added)).Length == 0 && new FileInfo(On(added)).Length == 0, "shrink to empty");
            Refresh();
            Check(Directory.GetFiles(On(parent)).Contains(On(added)), "missing empty file");
            File.WriteAllText(Remote(added), "nonempty");
            Check(File.ReadAllText(On(added)) == "nonempty", "empty file grew before open");
            Console.WriteLine("PASS shrink to empty and growth from zero, literal # ] and %2F");
            var large = Path.Combine(parent, "임시 32MiB.bin");
            using (var output = File.Open(Remote(large), FileMode.CreateNew, FileAccess.Write))
            {
                var block = new byte[1024 * 1024];
                for (int i = 0; i < 32; i++)
                {
                    block[0] = (byte)i;
                    block[^1] = (byte)(i + 1);
                    output.Write(block);
                }
            }
            Thread.Sleep(TimeSpan.FromSeconds(Profile.DirTime + 0.1));
            Check(Directory.GetFiles(On(parent)).Contains(On(large)), "expiry did not refresh");
            using (var remote = File.OpenRead(Remote(large)))
            using (var mounted = File.OpenRead(On(large)))
            {
                Check(mounted.Length == 32L * 1024 * 1024, "length");
                mounted.Seek(-1, SeekOrigin.End);
                Check(mounted.ReadByte() == 32, "end seek");
                mounted.Position = 0;
                Check(System.Security.Cryptography.SHA256.HashData(remote).SequenceEqual(
                    System.Security.Cryptography.SHA256.HashData(mounted)), "streamed file");
            }
            File.Move(Remote(large), Remote(Path.Combine(Prefix, "보관.bin")));
            Refresh();
            Check(!File.Exists(On(large)) && !PendingCache.HasPending(Plan.WriteRoot(Profile)), "large read left pending data");
            Console.WriteLine("PASS expiry, 32 MiB seek and full SHA256 readback");
        }
        var draft = On(Path.Combine(parent, "draft.tmp"));
        for (int i = 0; i < 20; i++)
        {

            File.WriteAllText(draft, $"edit{i:00}");
            if (i == 19 && Mode == "gap")
            {
                var operation = Task.Run(() => File.Move(draft, On(First), true));
                Check(child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult() == "gap", "record gap");
                StopPoint();
                try { operation.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); throw new InvalidOperationException("cancelled rename returned success"); }
                catch (Exception e) when (e is OperationCanceledException or IOException) { Console.WriteLine($"PASS interrupted rename returned {e.GetType().Name}"); }
                return;
            }
            File.Move(draft, On(First), true);
            if (i == 19 && Mode == "saved") { StopPoint(); return; }
            Check(File.ReadAllText(On(First)) == $"edit{i:00}", "view mismatch");
        }
        if (Mode == "normal")
        {
            var before = Stats();
            Refresh();
            Check(File.ReadAllText(On(First)) == "edit19" && Stats() == before, "staged reopen queried server");
            Console.WriteLine("PASS staged reopen after refresh without another listing or download");
        }
        if (Mode == "partial")
        {
            using var writing = File.Open(On(First), FileMode.Create, FileAccess.Write);
            writing.Write("half"u8);
            writing.Flush(true);
            StopPoint(); return;
        }
        Check(File.ReadAllText(On(Second)) == "second", "sibling was replaced");
        using (var held = File.Open(On(Second), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            string otherDraft = On(Path.Combine(Path.GetDirectoryName(Second), "draft.tmp"));
            File.WriteAllText(otherDraft, "draft2");
            Check(Directory.GetFiles(Path.GetDirectoryName(otherDraft)).Contains(otherDraft), "listing after create");
            try { File.Move(otherDraft, On(Second), true); throw new InvalidOperationException("open writer replaced"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Refresh();
            Check(File.Exists(On(Second)), "writer lost during refresh");
            // Change the read cache after opening the writer, keeping the same length.
            string seed = Directory.GetFiles(Path.Combine(Plan.CachePath(Profile), "reads"))
                .Single(path => new FileInfo(path).Length == 6 && File.ReadAllText(path) == "second");
            File.WriteAllText(seed, "stale!");
            held.Write("writer"u8);
            held.Flush(true);
            held.Position = 0;
            byte[] latest = new byte[6];
            held.ReadExactly(latest);
            Check(latest.AsSpan().SequenceEqual("writer"u8), "writer not reading its own changes");
            Check(File.ReadAllText(otherDraft) == "draft2", "draft lost");
        }
        Check(File.ReadAllText(On(Second)) == "writer", "late save lost");
        string replacement = On(Path.Combine(Path.GetDirectoryName(Second), "draft.tmp"));
        string root = Path.Combine(Plan.CachePath(Profile), "stage");
        string unexpected = Path.Combine(Path.GetDirectoryName(Second), "untracked.txt");
        string injected = Receipts.Child(root, unexpected);
        File.WriteAllText(Remote(unexpected), "server");
        Refresh();
        File.WriteAllText(injected, "untracked");
        try
        {
            try { File.Move(replacement, On(unexpected), true); throw new InvalidOperationException("untracked file replaced"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            try { File.ReadAllText(On(unexpected)); throw new InvalidOperationException("untracked file exposed"); }
            catch (IOException) { }
            Check(File.ReadAllText(injected) == "untracked", "unexpected file changed");
        }
        finally { File.Move(injected, Path.Combine(Root, "held-untracked")); }
        Check(File.ReadAllText(On(unexpected)) == "server", "remote not restored");
        File.Move(Remote(unexpected), Path.Combine(Root, "held-remote"));
        Refresh();
        string savedEdit = Receipts.Child(root, Second);
        string heldEdit = Path.Combine(Root, "held-writer");
        File.Move(savedEdit, heldEdit);
        try
        {
            try { File.Move(replacement, On(Second), true); throw new InvalidOperationException("missing edit replaced"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Check(!File.Exists(savedEdit) && File.ReadAllText(replacement) == "draft2" &&
                File.ReadAllText(heldEdit) == "writer", "missing edit or draft changed");
        }
        finally { File.Move(heldEdit, savedEdit); }
        Console.WriteLine("PASS unavailable edit blocked replacement and retained draft");
        File.Move(replacement, On(Second), true);
        Check(Directory.GetFiles(On(Path.GetDirectoryName(Second))).SequenceEqual(new[] { On(Second) }), "listing after replacement");
        Check(Directory.EnumerateFiles(Path.Combine(Plan.CachePath(Profile), "history"), "*", SearchOption.AllDirectories)
            .Any(f => File.ReadAllText(f) == "writer"), "earlier version lost");
        Console.WriteLine("PASS active writer prevented replacement, both versions retained");
        string versions = Path.Combine(Plan.CachePath(Profile), "history",
            Path.GetFileName(new Receipts(Plan.CachePath(Profile), Id).Record(Second)));
        // A regular file blocks creation of this trial's snapshot directory.
        string blocked = Path.Combine(Plan.CachePath(Profile), "history",
            Path.GetFileName(new Receipts(Plan.CachePath(Profile), Id).Record(First)));
        string heldHistory = Path.Combine(Root, "held-history");
        Directory.Move(blocked, heldHistory);
        using (File.Open(blocked, FileMode.CreateNew, FileAccess.Write)) { }
        try
        {
            using var refused = File.Open(On(First), FileMode.Create, FileAccess.Write);
            throw new InvalidOperationException("overwrite accepted without snapshot");
        }
        catch (IOException) { }
        Check(File.ReadAllText(On(First)) == "edit19", "truncated before snapshot");
        File.Delete(blocked);
        Directory.Move(heldHistory, blocked);
        Console.WriteLine("PASS unavailable snapshot blocked truncation without changing prior bytes");
        using (var edit = File.Open(On(Second), FileMode.Open, FileAccess.ReadWrite))
        {
            edit.Position = 2;
            edit.Write("XX"u8);
            edit.Flush(true);
        }
        Check(File.ReadAllText(On(Second)) == "drXXt2", "partial edit");
        long ListedLength() => new DirectoryInfo(On(Path.GetDirectoryName(Second))).GetFiles()
            .Single(x => x.Name == Path.GetFileName(Second)).Length;
        Check(ListedLength() == 6, "listing before append");
        File.AppendAllText(On(Second), "-tail");
        Check(ListedLength() == 11, "listing after append");
        Check(File.ReadAllText(On(Second)) == "drXXt2-tail", "append");
        using (var edit = File.Open(On(Second), FileMode.Open, FileAccess.Write))
        {
            edit.SetLength(4);
            edit.SetLength(7);
            edit.Flush(true);
        }
        Check(File.ReadAllBytes(On(Second)).AsSpan().SequenceEqual("drXX\0\0\0"u8), "truncate and extend");
        Check(ListedLength() == 7, "listing after truncate and extend");
        var priorBytes = Directory.GetFiles(versions).Select(File.ReadAllText).ToArray();
        Check(!priorBytes.Contains("stale!"), "stale read cache promoted to history");
        foreach (string saved in new[] { "second", "draft2", "drXXt2", "drXXt2-tail" })
            Check(priorBytes.Count(x => x == saved) == 1, "previous revision lost: " + saved);
        Console.WriteLine("PASS partial edit, append, truncate and zero extension with previous versions");
        File.WriteAllText(On(Second), "local2");
        Check(File.ReadAllText(On(Second)) == "local2", "direct save");
        string staged = Receipts.Child(Path.Combine(Plan.CachePath(Profile), "stage"), Second);
        string unavailable = Path.Combine(Root, "held-edit");
        File.Move(staged, unavailable);
        try
        {
            try { File.ReadAllBytes(On(Second)); throw new InvalidOperationException("cache masked missing local edit"); }
            catch (IOException) { }
        }
        finally { File.Move(unavailable, staged); }
        Check(File.ReadAllText(On(Second)) == "local2", "restored edit hidden");
        Console.WriteLine("PASS missing pending edit never replaced by stale cached bytes");

        // A move affects the PC copy only. The old name must show the
        // server file immediately, without an explicit refresh or reconnect.
        string renamed = On(Second) + ".renamed";
        File.Move(On(Second), renamed);
        Check(Directory.GetFiles(Path.GetDirectoryName(renamed)).Length == 2 &&
            File.ReadAllText(On(Second)) == "second" && File.ReadAllText(renamed) == "local2",
            "rename hid the original");
        var afterMove = Stats();
        File.Move(renamed, On(Second), true);
        Check(!File.Exists(renamed) && File.ReadAllText(On(Second)) == "local2" &&
            File.ReadAllText(Remote(Second)) == "second" && Stats() == afterMove,
            "moving the new PC name back changed the server or reloaded the directory");
        Console.WriteLine("PASS moving a local edit revealed its original and kept temporary renames local");

        // Local edits take precedence in the trial view even if the remote parent
        // disappears or changes type. The remote remains untouched by the host.
        var moved = Path.Combine(Prefix, "다른 폴더");
        Directory.Move(Remote(parent), Remote(moved));
        File.WriteAllText(Remote(parent), "now a file");
        File.WriteAllText(Remote(Second), "remote");
        Refresh();
        Check(Directory.Exists(On(parent)) && File.ReadAllText(On(First)) == "edit19", "orphaned local edit");
        Check(File.ReadAllText(On(Path.Combine(moved, "작업.txt"))) == "first!", "moved original");
        Check(Directory.GetFiles(On(parent)).SequenceEqual(new[] { On(First) }), "orphaned siblings");
        Check(File.ReadAllText(On(Second)) == "local2" && File.ReadAllText(Remote(Second)) == "remote", "competing edit");
        Check(PendingCache.CountPending(Plan.WriteRoot(Profile)) == 2, "pending count after refresh");
        Check(File.ReadAllText(Remote(parent)) == "now a file", "server type collision");
        File.Move(Remote(parent), Remote(Path.Combine(Prefix, "서버 사본.txt")));
        Directory.Move(Remote(moved), Remote(parent));
        File.WriteAllText(Remote(Second), "second");
        Refresh();
        Check(!Directory.Exists(On(moved)) && Directory.GetFiles(On(parent)).Length == 101, "parent reappeared");
        Check(File.ReadAllText(On(First)) == "edit19" && File.ReadAllText(On(Second)) == "local2", "pending revision");
        Console.WriteLine("PASS pending edits survived server rename, parent type collision and competing save");

        disconnect();
        Refresh();
        Check(File.ReadAllText(On(First)) == "edit19" && File.ReadAllText(On(Second)) == "local2", "offline local edits");
        child.StandardInput.WriteLine("state");
        Check(child.StandardOutput.ReadLine() == "offline", "failure not signalled");
        Check(!File.Exists(On(Path.Combine(parent, "sample001.txt"))), "offline listing presented as fresh");
        Console.WriteLine("PASS reader stopped, cached remote view withdrawn, PC edits still readable");
        child.StandardInput.Close();
    }
}
