using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DKDrive;

internal static class EditBaseChecks
{
    public static void Run()
    {
        foreach (string mode in new[] { "captured", "unavailable", "readonly", "view", "direct", "changed", "missing", "refresh" })
        {
            var temp = Directory.CreateTempSubdirectory("dk-edit-base-");
            try { Verify(temp.FullName, mode); }
            finally { temp.Delete(true); }
            Console.WriteLine($"PASS edit evidence {mode}: view or edit guard");
        }
    }

    static void Verify(string root, string mode)
    {
        static void Check(bool valid, string reason)
        {
            if (!valid) throw new IOException(reason);
        }
        var profile = new Profile { Drive = "U:", Host = "test.invalid", User = "test", ReadOnly = mode == "readonly" };
        var plan = new MountPlan("", root, "");
        var state = plan.CachePath(profile);
        string Area(string name) => Directory.CreateDirectory(Path.Combine(state, name)).FullName;
        var reads = Area("reads");
        const string name = "report.txt", path = @"\report.txt";
        byte[] original = [41];
        var digest = Convert.ToHexString(SHA256.HashData(original));
        var fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData("server"u8)).TrimEnd('=');
        var evidence = new SftpEditBase(Convert.ToHexString(SHA256.HashData("/report.txt"u8)),
            digest, fingerprint, new NewFileRequest.Permissions(12, 13, 420));
        bool success = mode is "captured" or "view" or "direct";
        bool fast = mode is "view" or "direct" or "changed" or "missing" or "refresh";
        int captures = 0;
        Downloaded Fetch(string file, long length, CancellationToken token)
        {
            Check(file == name && length == 1, "unexpected source");
            var local = Path.Combine(reads, Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(local, original);
            return new Downloaded(local, digest);
        }
        PcDrive.EditVolume OpenVolume(List<RecoveryItem> resume = null)
        {
            PcDrive.EditVolume fs = null;
            fs = new PcDrive.EditVolume(Area("stage"), Area("history"), new Receipts(state, profile.Id),
                _ => [new Entry(name, false, 1)], Fetch, profile)
            {
                ReportChanges = _ => { },
                CacheLimit = 1024 * 1024,
                VerifyOnEdit = fast,
                CaptureBase = (file, hash, token) =>
                {
                    captures++;
                    Check(file == name && hash == digest, "capture did not use the original read");
                    if (mode == "refresh") fs.RequestRefresh();
                    if (mode == "changed") return evidence with { Digest = new string('0', 64) };
                    return success || mode == "refresh" ? evidence : null;
                }
            };
            fs.CountExistingCopies(reads, Area("preview"));
            if (resume != null) fs.RestoreLocal(resume);
            fs.LoadRoot();
            return fs;
        }
        var volume = OpenVolume();
        if (fast && mode != "direct")
        {
            Check(volume.Open(path, 0, 1, out var readerNode, out var reader, out _, out _) == 0, "view");
            volume.Close(readerNode, reader);
            Check(captures == 0, "view started an edit check");
            if (mode != "view")
            {
                Check(volume.Open(path, 0, 3, out _, out var writer, out _, out _) < 0 &&
                    writer == null && captures == 1 && !volume.Edited &&
                    !Directory.EnumerateFiles(Area("preview")).Any() &&
                    !Directory.EnumerateFiles(Area("stage")).Any(), "unverified edit");
                volume.ReleaseReads();
                return;
            }
        }
        List<RecoveryItem> Save(byte value)
        {
            Check(volume.Open(path, 0, 3, out var node, out var file, out _, out _) == 0, "open writer");
            var buffer = Marshal.AllocHGlobal(1);
            try
            {
                Check(captures == (profile.ReadOnly ? 0 : 1), "missing or repeated capture before write");
                Marshal.WriteByte(buffer, value);
                Check(volume.Write(node, file, buffer, 0, 1, false, false, out var written, out _) == 0 &&
                    written == 1, "write");
                volume.Cleanup(node, file, path, 0);
            }
            finally { Marshal.FreeHGlobal(buffer); volume.Close(node, file); }
            var items = PendingCache.ForReview(plan.WriteRoot(profile), state);
            var item = items.Single();
            Check(PcDrive.CanResume(plan, profile, items) && item.Receipt.Baseline == digest &&
                item.Receipt.EditBase == (success ? evidence : null) &&
                File.ReadAllBytes(item.PathOnDisk).Single() == value, "saved evidence or content mismatch");
            return items;
        }
        Save(42);
        var saved = Save(43);
        volume.ReleaseReads();
        volume = OpenVolume(saved);
        Save(44);
        Check(volume.Open(path, 0, 0x110080, out var node, out var handle, out _, out _) == 0, "rename open");
        try { Check(volume.Rename(node, handle, path, @"\copy.txt", false) == 0, "rename"); }
        finally { volume.Close(node, handle); }
        var renamed = PendingCache.ForReview(plan.WriteRoot(profile), state).Single();
        Check(renamed.Name == "copy.txt" && renamed.Receipt is { Baseline: null, EditBase: null } &&
            File.ReadAllBytes(renamed.PathOnDisk) is [44], "renamed edit retained overwrite evidence");
        volume.ReleaseReads();
    }
}
