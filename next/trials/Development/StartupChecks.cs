using System.Diagnostics;
using System.Net;
using DKDrive;

internal static class StartupChecks
{
    public static void Run()
    {
        foreach (string mode in new[] { "empty", "denied", "malformed", "ambiguous", "pause", "timeout", "task-timeout" })
            Check(mode);
    }

    static void Check(string mode)
    {
        var temp = Directory.CreateTempSubdirectory("dk-startup-");
        try
        {
            var profile = new Profile { Drive = "U:", User = "test", Host = "test.invalid" };
            var plan = new MountPlan("", temp.FullName, "");
            var command = new ProcessStartInfo();
            command.ArgumentList.Add("mount");
            command.ArgumentList.Add($"dk{profile.Id:N}:");
            command.Environment["RCLONE_RC_PASS"] = "test";
            int calls = 0, reports = 0;
            using var drive = new PcDrive(plan, profile, command, () => reports++);
            CancellationToken session = default;
            Entry[] List(string dir, CancellationToken cancel)
            {
                if (dir != "" || !cancel.CanBeCanceled || cancel.IsCancellationRequested)
                    throw new InvalidOperationException("unexpected startup request");
                calls++;
                session = cancel;
                if (mode == "pause")
                {
                    drive.Pause();
                    cancel.ThrowIfCancellationRequested();
                }
                return mode switch
                {
                    "timeout" => throw new OperationCanceledException(),
                    "task-timeout" => throw new TaskCanceledException(),
                    "denied" => throw new HttpRequestException("denied", null, HttpStatusCode.Forbidden),
                    "malformed" => throw new System.Text.Json.JsonException(),
                    "ambiguous" => [new Entry("a", false, 1), new Entry("A", false, 1)],
                    _ => []
                };
            }

            // Stop immediately before creating a Windows filesystem host.
            IOException failure = null;
            try { drive.PrepareVolume(1, List); }
            catch (IOException e) { failure = e; }
            bool timeout = mode is "timeout" or "task-timeout";
            if (calls != 1 || drive.Attached || reports != (timeout ? 1 : 0) ||
                session.IsCancellationRequested != (timeout || mode == "pause") || (failure == null) != (mode == "empty") ||
                (failure is NetworkUnavailable) != timeout)
                throw new IOException($"startup {mode}: calls={calls}, reports={reports}, error={failure?.GetType().Name}");
            Console.WriteLine($"PASS startup {mode}, reports={reports}");
        }
        finally { temp.Delete(true); }
    }
}
