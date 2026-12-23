using System.Diagnostics;
using DKDrive;
using Fsp;
using Fsp.Interop;

internal static class NotificationChecks
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    static void Check(bool ok, string step)
    {
        if (!ok) throw new IOException(step);
    }

    static NotifyInfo Item(string name) => new()
    {
        FileName = name, Action = NotifyAction.Modified, Filter = NotifyFilter.ChangeLastWrite
    };

    static void Drain(PcDrive.ChangeQueue queue) => queue.Completion.WaitAsync(Limit).GetAwaiter().GetResult();

    public static void Run()
    {
        Order();
        Rename(false);
        Rename(true);
        InFlight();
        StopDuringBegin();
        Failures();
        Bounds();
    }

    static void Order()
    {
        int attempts = 0, sends = 0, ends = 0, largest = 0;
        List<string> received = [];
        using var queue = new PcDrive.ChangeQueue(
            () => ++attempts <= 12 ? FileSystemBase.STATUS_CANT_WAIT : 0,
            batch =>
            {
                Check(sends++ == ends && batch.Length is > 0 and <= 128, "batch pairing");
                Check(batch.Sum(item => (12 + 2 * item.FileName.Length + 7) & ~7) <= 32768, "batch bytes");
                largest = Math.Max(largest, batch.Length);
                received.AddRange(batch.Select(item => item.FileName));
                return 0;
            }, () => { ends++; return 0; });
        queue.Enqueue([Item(@"\first")]);
        Check(queue.PendingCount == 1 && queue.Completion.IsCompleted && attempts == 0, "started before mount");
        queue.Start();
        var more = Enumerable.Range(0, 10000).Select(i => Item(@"\한글-" + i)).ToArray();
        queue.Enqueue(more);
        Drain(queue);
        Check(!queue.Incomplete && attempts == 12 + ends && ends == sends &&
            received.SequenceEqual(more.Select(item => item.FileName).Prepend(@"\first")), "retry order");
        Console.WriteLine($"PASS 12 busy starts, delivered={received.Count} batches={ends} largest={largest}");
    }

    static void Rename(bool detach)
    {
        using var waiting = new ManualResetEventSlim();
        using var ready = new ManualResetEventSlim();
        List<NotifyInfo> received = [];
        int ends = 0;
        using var queue = new PcDrive.ChangeQueue(() =>
        {
            waiting.Set();
            return ready.IsSet ? 0 : FileSystemBase.STATUS_CANT_WAIT;
        }, batch => { received.AddRange(batch); return 0; }, () => { ends++; return 0; });
        queue.Start();
        var temp = Directory.CreateTempSubdirectory("dk-notify-");
        try
        {
            var profile = new Profile { DirTime = 120 };
            byte version = 1;
            const string source = @"\A", target = @"\B";
            var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
                temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id),
                _ => [new("A", false, 1, 42), new("B", false, 1, 42)],
                (_, _, _) => throw new IOException("unexpected disk read"), profile)
            {
                ReportChanges = queue.Enqueue, ReportRename = queue.Renamed, FetchSmall = (_, _) => [version]
            };
            void Read()
            {
                Check(fs.Open(source, 0, 1, out var node, out var file, out _, out _) == 0, "read A");
                try { Check(file is byte[] bytes && bytes.Single() == version, "wrong bytes"); }
                finally { fs.Close(node, file); }
            }
            Read();
            Check(fs.Create(@"\tmp", 0, 3, 0, null, 0, out var n, out var d, out _, out _) == 0, "create");
            try
            {
                Check(fs.Rename(n, d, @"\tmp", source, true) == 0, "overlay");
                queue.Enqueue([Item(@"\a"), Item(@"\AB"), Item(target), Item(@"\sub\A")]);
                Check(waiting.Wait(Limit) && !fs.BeginStop(), "detach accepted active writer");
                Check(fs.Rename(n, d, source, target, false) < 0 && queue.PendingCount == 4, "failed rename");
                Check(fs.Rename(n, d, source, target, true) == 0 && queue.PendingCount == 2, "rename");
                fs.Cleanup(n, d, target, 0);
            }
            finally { fs.Close(n, d); }
            version++;
            fs.RefreshListing();
            Read();
            Check(queue.PendingCount == 3, "revealed server file should generate one addition");
            if (detach)
            {
                Check(fs.BeginStop(), "detach blocked after close");
                queue.Dispose();
                queue.Enqueue([Item(@"\late")]);
            }
            ready.Set();
            Drain(queue);
            Check(!queue.Incomplete && queue.PendingCount == 0 && (detach
                ? received.Count == 0 && ends == 0
                : received is [{ FileName: @"\AB" }, { FileName: @"\sub\A" },
                    { FileName: source, Action: NotifyAction.Added }] && ends == 1), "late notifications");
            Console.WriteLine($"PASS pending rename, rejected stop and server reappearance, detach={detach}");
        }
        finally { temp.Delete(true); }
    }

    static void InFlight()
    {
        using var sending = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        int sends = 0, ends = 0;
        using var queue = new PcDrive.ChangeQueue(() => 0, batch =>
        {
            sends++;
            sending.Set();
            return finish.Wait(Limit) ? 0 : -1;
        }, () => { ends++; return 0; });
        queue.Start();
        queue.Enqueue([Item(@"\first")]);
        Task stopping;
        try
        {
            Check(sending.Wait(Limit), "no send");
            queue.Enqueue([Item(@"\late")]);
            stopping = Task.Run(queue.Dispose);
            Check(SpinWait.SpinUntil(() => queue.PendingCount == 0, Limit) && !stopping.IsCompleted,
                "stop did not discard tail and wait for End");
        }
        finally { finish.Set(); }
        stopping.WaitAsync(Limit).GetAwaiter().GetResult();
        Check(sends == 1 && ends == 1 && !queue.Incomplete, "in-flight pairing");
        Console.WriteLine("PASS detach waits for the in-flight batch and cancels queued changes");
    }

    static void StopDuringBegin()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int sends = 0, ends = 0;
        using var queue = new PcDrive.ChangeQueue(() =>
        {
            started.Set();
            return release.Wait(Limit) ? 0 : -1;
        }, _ => { sends++; return 0; }, () => { ends++; return 0; });
        queue.Start();
        queue.Enqueue([Item(@"\pending")]);
        Task stopping;
        try
        {
            Check(started.Wait(Limit), "no begin");
            stopping = Task.Run(queue.Dispose);
            Check(SpinWait.SpinUntil(() => queue.PendingCount == 0, Limit) && !stopping.IsCompleted,
                "stop did not wait for Begin");
        }
        finally { release.Set(); }
        stopping.WaitAsync(Limit).GetAwaiter().GetResult();
        Check(sends == 0 && ends == 1 && !queue.Incomplete, "missing End after late Begin");
        Console.WriteLine("PASS detach pairs a late successful begin with end without sending");
    }

    static void Failures()
    {
        foreach (string point in new[] { "begin", "send", "end" })
        foreach (bool throws in new[] { false, true })
        {
            int starts = 0, ends = 0, sends = 0;
            int Result(string stage) => point != stage || starts > 1 ? 0 :
                throws ? throw new IOException(stage) : FileSystemBase.STATUS_ACCESS_DENIED;
            using var queue = new PcDrive.ChangeQueue(() => { starts++; return Result("begin"); },
                _ => { sends++; return Result("send"); }, () => { ends++; return Result("end"); });
            queue.Start();
            queue.Enqueue([Item(@"\first")]);
            Drain(queue);
            Check(queue.Incomplete && starts == 1 && sends == ends && ends == (point == "begin" ? 0 : 1),
                $"failed {point} retried or not reported");
            Check(queue.Warning.Contains(point == "end" ? "다시 연결" : "새로 고침"), "wrong recovery guidance");
            queue.Enqueue([Item(@"\next")]);
            Drain(queue);
            Check(starts == (point == "end" ? 1 : 2) && ends == sends && ends == (point == "send" ? 2 : 1),
                $"unexpected recovery after {point}");
        }
        Console.WriteLine("PASS begin/send/end status and exception handling, no uncertain replays");
    }

    static void Bounds()
    {
        foreach (int length in new[] { 8, 2048 })
        {
            using var ready = new ManualResetEventSlim();
            int count = 0;
            using var queue = new PcDrive.ChangeQueue(() => ready.IsSet ? 0 : FileSystemBase.STATUS_CANT_WAIT,
                batch =>
                {
                    Check(batch.All(x => x.FileName.Length == length) &&
                        batch.Sum(x => (12 + x.FileName.Length * 2 + 7) & ~7) <= 32768, "long name batch");
                    count += batch.Length;
                    return 0;
                }, () => 0);
            int limit = Math.Min(PcDrive.ChangeQueue.MaxCount, PcDrive.ChangeQueue.MaxChars / length);
            queue.Start();
            var item = Item(@"\" + new string('가', length - 1));
            queue.Enqueue(Enumerable.Repeat(item, limit).ToArray());
            Check(!queue.Incomplete && queue.PendingCount == limit, "premature overflow");
            queue.Enqueue([item]);
            Check(queue.Incomplete && queue.PendingCount == limit, "unbounded queue");
            ready.Set();
            Drain(queue);
            queue.Enqueue([Item(item.FileName.PadRight(2049, 'x')), item]);
            Drain(queue);
            Check(count == limit + 1 && queue.PendingCount == 0, "lost batch or truncated name");
        }
        Console.WriteLine("PASS count, UTF-16 budget, oversized path and post-overflow delivery");
    }

    public static void Repeat(int rounds)
    {
        using var process = Process.GetCurrentProcess();
        var clock = Stopwatch.StartNew();
        long delivered = 0, starts = 0;
        using var queue = new PcDrive.ChangeQueue(
            () => ++starts % 2 == 1 ? FileSystemBase.STATUS_CANT_WAIT : 0,
            batch =>
            {
                foreach (var item in batch)
                    Check(item.FileName == $@"\알림-{delivered++}", "delivery order");
                return 0;
            }, () => 0);
        queue.Start();
        for (int i = 0; i < rounds; i++)
        {
            queue.Enqueue(Enumerable.Range(0, 100).Select(j => Item($@"\알림-{100L * i + j}")).ToArray());
            Drain(queue);
            Check(!queue.Incomplete && delivered == 100L * (i + 1) && starts == 2L * (i + 1), "missing batch");
            if ((i + 1) % 500 != 0 && i + 1 != rounds) continue;
            long managed = GC.GetTotalMemory(true);
            process.Refresh();
            Console.WriteLine($"rounds={i + 1} delivered={delivered} elapsed={clock.Elapsed.TotalSeconds:F1}s " +
                $"cpu={process.TotalProcessorTime.TotalSeconds:F2}s managed={managed} " +
                $"private={process.PrivateMemorySize64} handles={process.HandleCount}");
        }
        Console.WriteLine("PASS repeated busy starts and ordered delivery");
    }
}
