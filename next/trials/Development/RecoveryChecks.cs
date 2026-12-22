using System.Diagnostics;
using System.Net;
using DKDrive;

// Drive the same scheduling decisions as the monitor without a Form, timer,
// mounted drive or a system clock change.
internal static class RecoveryChecks
{
    static void Check(bool ok, string step)
    {
        if (!ok) throw new IOException(step);
    }

    public static void Run()
    {
        RetrySelection();
        Diagnostics();
        Startup();
        Schedules();
        Release();
    }

    static void RetrySelection()
    {
        var original = new RecoveryItem(@"C:\archive\one\same.txt", "same.txt", true, "saved")
            { RecoveryBase = @"C:\archive", PendingGroup = "복구본 1" };
        var moved = original with { PendingGroup = "복구본 2" };
        var other = original with { PathOnDisk = @"C:\archive\two\same.txt" };
        Check(RecoveryDialog.RetryIndex([other, moved], original) == 1, "rescan lost the selected copy");
        Check(RecoveryDialog.RetryIndex([other], original) == -1 &&
            RecoveryDialog.RetryIndex([original, moved], original) == -1 &&
            RecoveryDialog.RetryIndex([original with { PreviousEdit = true }], original) == -1 &&
            RecoveryDialog.RetryIndex([original with { Complete = false }], original) == -1,
            "ambiguous or changed recovery selection");
        Console.WriteLine("PASS retry matches one source, independent of its displayed number");
    }

    static void Diagnostics()
    {
        using var mount = new Mount();
        foreach (string message in new[] { "Connection refused", "I/O timeout", "Network is unreachable",
            "NO SUCH HOST", "Connection RESET", "CONNECTEX: timeout", "Connection Lost", "Forcibly Closed" })
        {
            int version = mount.FailureVersion;
            mount.ReadErrorLine($"ERROR : {message}: Failed to open: file not found");
            Check(!mount.NetworkFailure && version == mount.FailureVersion, "file name triggered retry: " + message);
            mount.ReadErrorLine($"ERROR : example: Failed to open: {message}");
            Check(mount.NetworkFailure && !mount.TryClearFailure(version), "late reply cleared " + message);
            Check(mount.TryClearFailure(mount.FailureVersion), "current refresh");
        }
        mount.ReadErrorLine("ERROR : ssh: unable to authenticate: Failed to open: Connection reset");
        Check(mount.CredentialRejected && mount.NetworkFailure, "nested message masked login error");
        Console.WriteLine("PASS mixed-case bridge failures, filename exclusions and stale refresh rejection");
    }

    static void Startup()
    {
        foreach (string mode in new[] { "refused", "truncated", "server", "unknown", "denied", "malformed",
            "credentials", "host-key", "paused" })
        {
            var temp = Directory.CreateTempSubdirectory("dk-startup-recovery-");
            try
            {
                using var mount = new Mount();
                var profile = new Profile { Drive = "U:", User = "test", Host = "test.invalid" };
                var cmd = new ProcessStartInfo();
                cmd.ArgumentList.Add("mount");
                cmd.ArgumentList.Add($"dk{profile.Id:N}:");
                cmd.Environment["RCLONE_RC_PASS"] = "test";
                using var drive = new PcDrive(new MountPlan("", temp.FullName, ""), profile, cmd,
                    () => throw new IOException("unexpected timeout"));
                Entry[] List(string dir, CancellationToken token)
                {
                    if (mode == "paused") drive.Pause();
                    throw mode switch
                    {
                        "refused" => new HttpRequestException(HttpRequestError.ConnectionError),
                        "truncated" => new HttpRequestException(HttpRequestError.ResponseEnded),
                        "denied" => new HttpRequestException("denied", null, HttpStatusCode.Forbidden),
                        "malformed" => new System.Text.Json.JsonException(),
                        _ => new HttpRequestException("backend error", null, HttpStatusCode.InternalServerError)
                    };
                }

                try { drive.PrepareVolume(1, List); throw new InvalidOperationException("unexpected success"); }
                catch (IOException error)
                {
                    // stderr can be delivered after the first failed HTTP response.
                    var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var decision = mount.StartupFailure(error, exited.Task);
                    Check(!decision.IsCompleted, "classified before diagnostics finished");
                    if (mode is not ("refused" or "truncated" or "unknown")) mount.ReadErrorLine("I/O timeout");
                    if (mode == "credentials") mount.ReadErrorLine("ssh: unable to authenticate");
                    if (mode == "host-key") mount.ReadErrorLine("knownhosts: key mismatch");
                    exited.SetResult();
                    var result = decision.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() ?? error;
                    Check((result is NetworkUnavailable) == (mode is "refused" or "truncated" or "server"), mode);
                    if (mode is "credentials" or "host-key")
                        Check(result.Message == mount.TrustFailure, "lost trust warning");
                }
            }
            finally { temp.Delete(true); }
        }
        Console.WriteLine("PASS initial transport failure, 5xx with and without network evidence, trust and local exclusions");
    }

    static void Schedules()
    {
        var counts = new Dictionary<Guid, (int Attempt, long? OnlineSince)>();
        var deadlines = new Dictionary<Guid, long>();
        var checks = new Dictionary<Guid, (long At, int Attempt)>();
        var schedule = new MainWindow.RetrySchedule(counts, deadlines, checks);
        var exited = Guid.NewGuid();
        var live = Guid.NewGuid();
        long now = (long)int.MaxValue + 100;
        int attempt = 0;
        foreach (int delay in new[] { 5000, 15000, 30000, 60000 })
        {
            schedule.Reconnect(exited, now);
            schedule.Recheck(live, attempt, now, true, null);
            now += delay;
            attempt++;
            Check(deadlines.Remove(exited, out var at) && at == now && counts[exited] == (attempt, null) &&
                checks[live] == (now, attempt), "incorrect retry interval");
        }
        Check(schedule.Reconnect(exited, now).Contains("수동") && !deadlines.ContainsKey(exited), "retry limit");
        Check(schedule.Recheck(live, attempt, now, true, null).Contains("새로 고침") && !checks.ContainsKey(live),
            "recheck limit");
        Check(!schedule.BeforeManualToggle(exited, true) && counts.Count == 0, "manual restart");
        schedule.Reconnect(exited, now);
        schedule.Recheck(live, 0, now, true, null);
        Check(schedule.BeforeManualToggle(exited, true) && counts.Count == 0 && deadlines.Count == 0 &&
            checks[live].At == now + 5000, "cancel affected another drive");
        Check(schedule.Recheck(live, 1, now, true, "trust") == "trust" && checks.Count == 0, "trust retry");
        Console.WriteLine("PASS 5/15/30/60s retry and recheck budgets, exhaustion, cancellation and manual restart");
    }

    static void Release()
    {
        var temp = Directory.CreateTempSubdirectory("dk-disconnect-");
        try
        {
            var counts = new Dictionary<Guid, (int Attempt, long? OnlineSince)>();
            var deadlines = new Dictionary<Guid, long>();
            var checks = new Dictionary<Guid, (long At, int Attempt)>();
            var schedule = new MainWindow.RetrySchedule(counts, deadlines, checks);
            int reads = 0;
            PcDrive.EditVolume Volume(Profile p)
            {
                var state = temp.CreateSubdirectory(p.Id.ToString("N"));
                return new(state.CreateSubdirectory("stage").FullName, state.CreateSubdirectory("history").FullName,
                    new Receipts(state.FullName, p.Id), _ => { if (p.Drive == "V:") reads++; return []; },
                    (_, _, _) => throw new IOException("unexpected download"), p) { ReportChanges = _ => { } };
            }
            var first = new Profile { Drive = "U:" };
            var peer = new Profile { Drive = "V:" };
            var a = Volume(first);
            var b = Volume(peer);
            var id = first.Id;
            schedule.Reconnect(id, 0);
            Check(deadlines.Remove(id) && counts[id].Attempt == 1, "first reconnect");
            counts[id] = MainWindow.ObserveRetry(counts[id], true, 5000);
            schedule.Recheck(id, 0, 5100, true, null);
            a.LoadRoot();
            Check(a.Create(@"\draft", 0, 3, 0, null, 0, out var node, out var writer, out _, out _) == 0, "writer");
            try
            {
                Check(!schedule.BeforeManualToggle(id, false) && !a.BeginStop(), "stop accepted active writer");
                Check(checks[id].At == 10100 && MainWindow.RetryDeadline(counts[id].Attempt, 0) == 15000,
                    "denied stop reset budget");
                a.Cleanup(node, writer, @"\draft", 0);
            }
            finally { a.Close(node, writer); }
            Check(b.Open(@"\", 0, 1, out var root, out var handle, out _, out _) == 0, "peer open");
            try
            {
                schedule.Recheck(peer.Id, 0, 5100, true, null);
                Check(a.BeginStop(), "stop after close");
                schedule.Released(id, true);
                Check(!checks.ContainsKey(id) && !counts.ContainsKey(id) && !deadlines.ContainsKey(id),
                    "detached drive retained a retry");
                int before = reads;
                foreach (var pair in checks.Where(x => x.Value.At <= 10100))
                {
                    Check(pair.Key == peer.Id, "late call for detached drive");
                    b.RefreshListing();
                    Check(b.PollDirectories(), "peer refresh");
                }
                Check(reads == before + 1, "second drive did not refresh");
            }
            finally { b.Close(root, handle); }
            Console.WriteLine("PASS rejected stop preserves budget, confirmed stop removes only its own checks");
        }
        finally { temp.Delete(true); }
    }
}
