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
