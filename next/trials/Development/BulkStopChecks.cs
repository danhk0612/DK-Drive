using DKDrive;
using System.Diagnostics;

internal static class BulkStopChecks
{
    static void Check(bool valid, string message)
    {
        if (!valid) throw new IOException(message);
    }

    internal static void Run()
    {
        foreach (var mode in new[] { "seal", "queue", "order", "unsupported", "delete", "delete-after-cleanup", "delete-during-seal", "delete-refused", "late-delete", "trim-stop" })
        {
            var root = Directory.CreateTempSubdirectory("dk-bulk-");
            try { Verify(root.FullName, mode); }
            finally { root.Delete(true); }
            Console.WriteLine("PASS bulk " + mode);
        }
    }

    static void Verify(string root, string mode)
    {
        var p = new Profile { Host = "test.invalid", User = "test", Drive = "U:", ReadOnly = false };
        var plan = new MountPlan("", root, "");
        var state = plan.CachePath(p);
        string Area(string name) => Directory.CreateDirectory(Path.Combine(state, name)).FullName;
        var stage = Area("stage");
        using var blocked = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var cancelled = new ManualResetEventSlim();
        var sent = new List<string>();
        var receipts = new Receipts(state, p.Id);
        void Stall()
        {
            blocked.Set();
            Check(resume.Wait(15000), "stalled worker timeout");
        }
        if (mode is "seal" or "delete-during-seal") receipts.BeforeCommit = _ => Stall();
        var fs = new PcDrive.EditVolume(stage, Area("history"), receipts, _ => [],
            (_, _, _) => throw new IOException("unexpected fetch"), p)
        {
            ReportChanges = _ => { },
            CacheLimit = 1 << 20,
            Retention = mode == "trim-stop" ? new VerifiedRetention(plan, p)
            {
                UtcNow = () => { Stall(); return DateTime.UtcNow; }
            } : null,
            PrepareMove = (_, _, _, _) => throw new IOException("unexpected move"),
            Publish = (name, digest, token, _) =>
            {
                sent.Add(name);
                if (sent.Count == 1 && mode is "queue" or "order" or "late-delete" or "unsupported")
                {
                    using var registration = token.Register(cancelled.Set);
                    Stall();
                    token.ThrowIfCancellationRequested();
                    if (mode == "unsupported")
                        throw new SftpCreate.Rejected("missing permissions") { StopAutomaticWrites = true };
                }
                return mode == "trim-stop";
            }
        };
        fs.CountExistingCopies(Area("reads"), Area("preview"));
        fs.LoadRoot();
        const string path = @"\part0";
        (object Node, object File) Create(string raw)
        {
            Check(fs.Create(raw, 0, 3, 0, null, 0, out var n, out var d, out _, out _) == 0, "create");
            return (n, d);
        }
        void Save(string raw)
        {
            var (n, d) = Create(raw);
            fs.Cleanup(n, d, raw, 0);
            fs.Close(n, d);
        }
        bool Open(string raw)
        {
            if (fs.Open(raw, 0, 1, out var n, out var d, out _, out _) != 0) return false;
            fs.Close(n, d);
            return true;
        }
        void Idle() => Check(SpinWait.SpinUntil(() => !fs.WaitingForClose, 5000), "still waiting");
        if (mode == "trim-stop")
        {
            Save(path);
            try
            {
                Check(blocked.Wait(5000) && sent.Count == 1, "post-transfer maintenance not reached");
                var elapsed = Stopwatch.StartNew();
                Check(!fs.BeginStop() && elapsed.ElapsedMilliseconds < 2000, "long maintenance did not defer detach");
                var finish = new Thread(() => { Thread.Sleep(40); resume.Set(); });
                finish.Start();
                try { Check(fs.BeginStop(), "brief maintenance blocked detach"); }
                finally { finish.Join(); }
            }
            finally { resume.Set(); }
            fs.ReleaseReads();
            return;
        }
        var (node, file) = Create(path);
        if (mode is "seal" or "delete-during-seal")
        {
            var task = Task.Run(() => fs.Cleanup(node, file, path, 0));
            try
            {
                Check(blocked.Wait(5000), "seal not reached");
                var probe = Task.Run(() => Open(@"\") && !Open(path) && !fs.BeginStop());
                Check(probe.Wait(2000) && probe.Result, "gate held during seal");
                if (mode == "delete-during-seal") fs.Cleanup(node, null, path, 1);
            }
            finally { resume.Set(); task.GetAwaiter().GetResult(); }
            fs.Close(node, file);
            Idle();
            Check(sent.Count == (mode == "seal" ? 1 : 0), "seal publication");
        }
        else if (mode == "late-delete")
        {
            Check(fs.Open(path, 0, 1, out var other, out var reader, out _, out _) == 0, "late handle");
            fs.Cleanup(node, file, path, 0);
            fs.Close(node, file);
            try
            {
                Check(blocked.Wait(5000), "worker");
                string queued = @"\pending";
                var (second, writer) = Create(queued);
                Check(fs.Open(queued, 0, 1, out var holder, out var handle, out _, out _) == 0, "queued reader");
                fs.Cleanup(second, writer, queued, 0);
                fs.Close(second, writer);
                fs.Cleanup(holder, handle, queued, 1);
                fs.Close(holder, handle);
                Save(@"\keep");
                fs.Cleanup(other, reader, path, 1);
                fs.Close(other, reader);
                Check(cancelled.Wait(2000), "late removal did not interrupt publication");
            }
            finally { resume.Set(); }
            Idle();
            Check(sent.SequenceEqual(["part0", "keep"]), "wrong pending publication");
            var pending = PendingCache.ForReview(plan.WriteRoot(p), state);
            Check(pending.Count == 3 && pending.Single(item => item.Complete).Name == "keep", "partial receipts");
        }
        else if (mode is "order" or "queue" or "unsupported")
        {
            int batch = mode == "queue" ? 256 : 32;
            fs.Cleanup(node, file, path, 0);
            fs.Close(node, file);
            try
            {
                Check(blocked.Wait(5000), "publication not reached");
                for (int i = 1; i < batch; i++) Save(@"\part" + i);
                Check(sent.Count == 1 && !Open(@"\part1") && !fs.BeginStop(), "out of order");
                if (mode == "queue")
                {
                    var elapsed = Stopwatch.StartNew();
                    fs.CancelWrites();
                    Check(cancelled.Wait(3000) && SpinWait.SpinUntil(() => Open(@"\part255"), 3000), "cancel blocked");
                    Console.WriteLine($"Released {batch - 1} pending files in {elapsed.ElapsedMilliseconds} ms");
                    Check(!fs.BeginStop() && !Open(path), "lost active path");
                    Save(@"\after-stop");
                }
            }
            finally { resume.Set(); }
            Idle();
            Check(sent.SequenceEqual(Enumerable.Range(0, mode == "order" ? batch : 1).Select(i => "part" + i)), "publication order");
            Check(PendingCache.CountPending(plan.WriteRoot(p)) == batch + (mode == "queue" ? 1 : 0), "lost PC edit");
            if (mode == "unsupported")
                Check(!fs.CanCancelWrites && fs.ExplorerStatus!.Contains("권한 확인 불가"), "missing stop reason");
        }
        else
        {
            if (mode == "delete-refused") Check(fs.CanDelete(node, file, path) != 0, "unexpected deletion");
            fs.Cleanup(node, file, path, mode == "delete" ? 1u : 0u);
            if (mode == "delete-after-cleanup") fs.Cleanup(node, null, path, 1);
            fs.Close(node, file);
            Idle();
            Check(sent.Count == 0 && File.Exists(stage + path), "cancelled bytes submitted");
            Check(!PendingCache.ForReview(plan.WriteRoot(p), state).Any(item => item.Complete), "cancelled bytes sealed");
        }
        Check(fs.BeginStop(), "detach");
        fs.ReleaseReads();
    }
}
