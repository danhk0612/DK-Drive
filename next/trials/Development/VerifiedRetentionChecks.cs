using DKDrive;
using System.Security.Cryptography;

internal static class VerifiedRetentionChecks
{
    static void Check(bool ok, string reason)
    {
        if (!ok) throw new IOException(reason);
    }

    public static void Run()
    {
        foreach (var mode in new[] { "capacity", "expiry", "cancel", "lock", "snapshot-lock",
            "archive-change", "snapshot-change", "missing", "reused", "proof-change", "unmanaged" })
        {
            var root = Directory.CreateTempSubdirectory("dk-retention-");
            try { Verify(root.FullName, mode); }
            finally { root.Delete(true); }
            Console.WriteLine("PASS verified retention " + mode);
        }
    }

    static void Verify(string root, string mode)
    {
        var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test", VerifiedDays = 3 };
        var plan = new MountPlan("", root, "");
        var state = plan.CachePath(profile);
        DateTime now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        VerifiedRetention Start() => new(plan, profile) { UtcNow = () => now, LimitBytes = 8192 };
        var index = Start();
        string Write(string relative, byte value)
        {
            string path = Path.Combine(state, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [value]);
            return path;
        }
        (string Archive, string Copy, string Proof) Add(byte value)
        {
            var id = Guid.NewGuid();
            string archive = Write($@"stage.verified-{Guid.NewGuid():N}\자료\문서.txt", value);
            string copy = Write($@"requests\copies\{id:N}", value);
            using var held = File.OpenRead(archive);
            index.Record(id, archive, SHA256.HashData(new byte[] { value }), held);
            string proof = Path.Combine(state, "verified-retention", id.ToString("N") + ".proof");
            Check(File.Exists(proof), "missing proof");
            return (archive, copy, proof);
        }
        var one = Add(1);
        index.Trim(default);
        Check(index.ManagedBytes == 4096 && !index.Deferred && index.Removed == 0, "initial charge");
        if (mode == "capacity")
        {
            now = now.AddHours(1);
            var two = Add(2);
            index.Trim(default);
            Check(index.ManagedBytes == 8192 && index.Removed == 0, "premature eviction");
            now = now.AddHours(1);
            var three = Add(3);
            File.SetLastWriteTimeUtc(three.Archive, now.AddYears(-1));
            index.Trim(default);
            Check(index.ManagedBytes == 8192 && index.Removed == 1 && !File.Exists(one.Archive) &&
                File.Exists(two.Archive) && File.Exists(three.Archive), "oldest confirmation first");
            Check(File.ReadAllBytes(one.Copy) is [1] && File.ReadAllBytes(two.Copy) is [2] &&
                File.ReadAllBytes(three.Copy) is [3], "protected snapshots");
            return;
        }
        now = now.AddDays(profile.VerifiedDays);
        switch (mode)
        {
            case "expiry":
                index = Start();
                now = now.AddTicks(-1);
                index.Trim(default);
                Check(index.ManagedBytes == 4096 && File.Exists(one.Archive), "early expiry after restart");
                now = now.AddTicks(1);
                break;
            case "cancel":
                try { index.Trim(new CancellationToken(true)); throw new IOException("ignored cancellation"); }
                catch (OperationCanceledException) { }
                Check(index.Removed == 0 && File.Exists(one.Archive) && File.Exists(one.Proof), "cancelled trim");
                break;
            case "lock":
            case "snapshot-lock":
                using (File.Open(mode == "lock" ? one.Archive : one.Copy, FileMode.Open, FileAccess.Read, FileShare.None))
                    index.Trim(default);
                Check(index.Deferred && index.Removed == 0 && File.Exists(one.Archive), "locked copy");
                now = now.AddMinutes(1);
                break;
            case "unmanaged":
                string[] legacy = [Write($@"stage.verified-{Guid.NewGuid():N}\legacy", 7),
                    Write(@"stage\unsent", 7), Write(@"history\previous", 7),
                    Write($@"file-actions\{Guid.NewGuid():N}.copy", 7), Write($@"requests\copies\{Guid.NewGuid():N}", 7)];
                index = Start();
                index.Trim(default);
                Check(legacy.All(path => File.ReadAllBytes(path) is [7]), "unmanaged file changed");
                break;
            default:
                switch (mode)
                {
                    case "archive-change": File.WriteAllBytes(one.Archive, [2]); break;
                    case "snapshot-change": File.WriteAllBytes(one.Copy, [2]); break;
                    case "missing": File.Move(one.Copy, one.Copy + ".held"); break;
                    case "reused":
                        File.Move(one.Archive, one.Archive + ".old");
                        File.WriteAllBytes(one.Archive, [1]);
                        break;
                    case "proof-change":
                        File.WriteAllBytes(one.Proof, [0]);
                        index = Start();
                        break;
                    default: throw new ArgumentException(mode);
                }
                index.Trim(default);
                Check(index.Deferred && index.Removed == 0 && File.Exists(one.Proof) &&
                    File.ReadAllBytes(one.Archive).Single() == (mode == "archive-change" ? 2 : 1), "unsafe removal");
                Check(File.ReadAllBytes(mode == "missing" ? one.Copy + ".held" : one.Copy).Single() ==
                    (mode == "snapshot-change" ? 2 : 1), "snapshot changed");
                return;
        }
        index.Trim(default);
        Check(index.Removed == 1 && index.ManagedBytes == 0 && !index.Deferred &&
            !File.Exists(one.Archive) && !File.Exists(one.Proof) && File.ReadAllBytes(one.Copy) is [1], "safe removal");
    }
}
