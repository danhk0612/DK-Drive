using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DKDrive;

static class QueuedReadChecks
{
    static void Check(bool ok, string detail)
    {
        if (!ok) throw new IOException(detail);
    }

    public static async Task Run()
    {
        await CheckQueue(false);
        await CheckQueue(true);
    }

    public static async Task Repeat(int rounds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rounds);
        var temp = Directory.CreateTempSubdirectory("dk-queue-repeat-");
        using var work = new BlockingCollection<Action>();
        using var full = new CountdownEvent(4);
        using var waiting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        // Fixed workers keep thread creation out of the measured queue lifecycle.
        var workers = Enumerable.Range(0, 5).Select(_ => Task.Factory.StartNew(() =>
        {
            foreach (var run in work.GetConsumingEnumerable()) run();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        try
        {
            var watchdog = TimeSpan.FromSeconds(30);
            var profile = new Profile { DirTime = 120 };
            int requested = 0, misdirected = 0, handles = 0, reads = 0, resumedFetches = 0;
            long queuedAt = 0;
            CancellationToken before = default, after = default;
            byte expected = 0;
            var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
                temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id),
                _ => Enumerable.Range(0, 5).Select(i => new Entry($"{i}", false, 1)).ToArray(),
                (_, _, _) => throw new IOException("unexpected disk read"), profile)
            {
                ReportChanges = _ => { },
                ReadToken = () =>
                {
                    var token = release.IsSet ? after : before;
                    if (Interlocked.Increment(ref requested) == 5)
                    {
                        queuedAt = Stopwatch.GetTimestamp();
                        waiting.Set();
                    }
                    return token;
                },
                FetchInSession = (name, _, token) =>
                {
                    if (token == before && name != "4" && !release.IsSet)
                    {
                        full.Signal();
                        Check(release.Wait(watchdog), "blocked queue");
                        return [0]; // Obsolete response, never valid in the resumed session.
                    }
                    if (token != after || !release.IsSet) Interlocked.Increment(ref misdirected);
                    Interlocked.Increment(ref resumedFetches);
                    return [expected];
                }
            };
            fs.LoadRoot();

            Task<(int Status, long End)> Open(int index)
            {
                var result = new TaskCompletionSource<(int, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
                work.Add(() =>
                {
                    try
                    {
                        int status = fs.Open($@"\{index}", 0, 1, out var node, out var handle, out _, out _);
                        if (status == 0)
                        {
                            Interlocked.Increment(ref handles);
                            var buffer = Marshal.AllocHGlobal(1);
                            try
                            {
                                Check(fs.Read(node, handle, buffer, 0, 1, out uint count) == 0 && count == 1 &&
                                    Marshal.ReadByte(buffer) == expected, "resumed read returned stale bytes");
                                Interlocked.Increment(ref reads);
                            }
                            finally
                            {
                                Marshal.FreeHGlobal(buffer);
                                fs.Close(node, handle);
                                Interlocked.Decrement(ref handles);
                            }
                        }
                        result.SetResult((status, Stopwatch.GetTimestamp()));
                    }
                    catch (Exception e) { result.SetException(e); }
                });
                return result.Task;
            }

            using var process = Process.GetCurrentProcess();
            int ProcessHandles()
            {
                process.Refresh();
                return process.HandleCount;
            }
            int baseline = 0, midpoint = 0;
            var queued = new double[rounds];
            var cancellation = new double[rounds];
            var recovery = new double[rounds];
            // Warm up the callbacks and timer before sampling process handles.
            for (int round = -2; round < rounds; round++)
            {
                if (round == 0)
                {
                    reads = 0;
                    baseline = ProcessHandles();
                }
                using var oldSession = new CancellationTokenSource();
                using var newSession = new CancellationTokenSource();
                before = oldSession.Token;
                after = newSession.Token;
                requested = resumedFetches = 0;
                expected = (byte)(1 + (round + 2L) % 255);
                full.Reset();
                waiting.Reset();
                release.Reset();
                fs.RefreshListing();
                var active = Enumerable.Range(0, 4).Select(Open).ToArray();
                Check(full.Wait(watchdog), "four slots unavailable");
                var fifth = Open(4);
                Check(waiting.Wait(watchdog), "fifth read did not queue");
                fs.RefreshListing();
                long cancelAt = Stopwatch.GetTimestamp();
                oldSession.Cancel();
                var failed = await fifth.WaitAsync(watchdog);
                Check(failed.Status < 0 && resumedFetches == 0, "queued read missed cancellation");
                long resumeAt = Stopwatch.GetTimestamp();
                release.Set();
                var reopened = await Open(4).WaitAsync(watchdog);
                var completed = await Task.WhenAll(active).WaitAsync(watchdog);
                Check(reopened.Status == 0 && completed.All(x => x.Status == 0), "resume failed");
                Check(misdirected == 0 && resumedFetches == 5, "wrong session or duplicate download");
                Check(handles == 0, "read handle retained");
                if (round < 0) continue;
                if (round == (rounds - 1) / 2) midpoint = ProcessHandles();
                // The queue interval includes cancellation. Resume ends when the
                // formerly queued file has reopened, returned fresh bytes and closed.
                queued[round] = Stopwatch.GetElapsedTime(queuedAt, failed.End).TotalMilliseconds;
                cancellation[round] = Stopwatch.GetElapsedTime(cancelAt, failed.End).TotalMilliseconds;
                recovery[round] = Stopwatch.GetElapsedTime(resumeAt, reopened.End).TotalMilliseconds;
            }
            Check(fs.TryReserveReconnect(), "volume retained a pending callback or open file");
            int end = ProcessHandles();
            Console.WriteLine($"PASS queue rounds={rounds} reads={reads} misdirected={misdirected} " +
                $"openFiles={handles} processHandles(start/mid/end)={baseline}/{midpoint}/{end}");
            Report("queue", queued);
            Report("cancel", cancellation);
            Report("resume", recovery);
        }
        finally
        {
            release.Set();
            work.CompleteAdding();
            await Task.WhenAll(workers);
            temp.Delete(true);
        }
    }

    static void Report(string operation, double[] values)
    {
        Array.Sort(values);
        int n = values.Length;
        double median = (values[(n - 1) / 2] + values[n / 2]) / 2;
        double p95 = values[(int)Math.Ceiling(0.95 * n) - 1];
        Console.WriteLine(FormattableString.Invariant(
            $"{operation} ms median={median:F3} p95={p95:F3} max={values[^1]:F3}"));
    }

    static async Task CheckQueue(bool reconnect)
    {
        var temp = Directory.CreateTempSubdirectory("dk-queue-");
        try
        {
            using var initial = new CancellationTokenSource();
            using var resumed = new CancellationTokenSource();
            using var full = new CountdownEvent(4);
            using var waiting = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var wait = TimeSpan.FromSeconds(10);
            int requests = 0, fifthDownloads = 0;
            bool refreshed = false;
            var profile = new Profile { DirTime = 120 };
            var fs = new PcDrive.EditVolume(temp.CreateSubdirectory("stage").FullName,
                temp.CreateSubdirectory("history").FullName, new Receipts(temp.FullName, profile.Id),
                _ => Enumerable.Range(0, Volatile.Read(ref refreshed) && !reconnect ? 4 : 5)
                    .Select(i => new Entry($"{i}", false, 1)).ToArray(),
                (_, _, _) => throw new IOException("unexpected disk read"), profile)
            {
                ReportChanges = _ => { },
                ReadToken = () =>
                {
                    var token = reconnect && Volatile.Read(ref refreshed) ? resumed.Token : initial.Token;
                    if (Interlocked.Increment(ref requests) == 5) waiting.Set();
                    return token;
                },
                FetchInSession = (name, _, token) =>
                {
                    if (name == "4") Interlocked.Increment(ref fifthDownloads);
                    if (!release.IsSet)
                    {
                        Check(token == initial.Token && name != "4", "wrong session or fifth concurrent read");
                        full.Signal();
                        Check(release.Wait(wait), "blocked queue");
                        // Simulate old responses that race cancellation. They must never be served.
                        return [9];
                    }
                    Check(token == (reconnect ? resumed.Token : initial.Token), "stale session after refresh");
                    return [17];
                }
            };
            fs.LoadRoot();
            Task<int> Open(int i) => Task.Factory.StartNew(() =>
            {
                var status = fs.Open($@"\{i}", 0, 1, out var node, out var handle, out _, out _);
                if (status != 0) return status;
                try { Check(handle is byte[] { Length: 1 } data && data[0] == 17, "stale memory read"); }
                finally { fs.Close(node, handle); }
                return 0;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            var first = Enumerable.Range(0, 4).Select(Open).ToArray();
            Task<int> queued;
            try
            {
                Check(full.Wait(wait), "four slots did not start");
                queued = Open(4);
                Check(waiting.Wait(wait), "fifth request did not queue");
                Volatile.Write(ref refreshed, true);
                fs.RefreshListing();
                if (reconnect)
                {
                    initial.Cancel();
                    Check(await queued.WaitAsync(wait) < 0, "queued request survived cancellation");
                }
            }
            finally { release.Set(); }
            var results = await Task.WhenAll(first.Append(queued)).WaitAsync(wait);
            Check(results.Take(4).All(status => status == 0), "active reads failed");
            Check(fifthDownloads == 0, "queued read downloaded an obsolete file");
            if (reconnect)
                Check(await Open(4).WaitAsync(wait) == 0 && fifthDownloads == 1, "reconnected read failed");
            else Check(results[4] == unchecked((int)0xC0000034), "removed name still available");
            Check(fs.TryReserveReconnect(), "queued read left an active operation");
            Console.WriteLine(reconnect
                ? "PASS queued read cancels before slot release and a new session can read"
                : "PASS queued read rechecks removed name before download");
        }
        finally { temp.Delete(true); }
    }
}
