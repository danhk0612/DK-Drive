#nullable disable
using DKDrive;
using System.Security.Cryptography;

// A receipt proves the local bytes only. It is never permission to upload.
sealed class Receipts(string state, Guid profile)
{
    readonly string stage = Path.Combine(state, "stage");
    readonly string records = Directory.CreateDirectory(Path.Combine(state, "receipts")).FullName;

    public static string Child(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Split('\\').Any(MountPlan.AmbiguousWindowsName))
            throw new IOException("Invalid relative path");
        string path = Path.Combine(root, relative);
        RecoveryItem.CheckWorkPath(root, path);
        return path;
    }

    byte[] Binding(string name) => StageReceipt.Binding(profile, Path.GetFileName(state), name);

    internal string Record(string name) => Child(records, Convert.ToHexString(Binding(name)));

    // After the snapshot is durable, take the old proof out of the live slot
    // before changing any bytes. It can now verify a history copy only.
    internal void BeginEdit(string name)
    {
        string record = Record(name);
        try { File.GetAttributes(record); }
        catch (FileNotFoundException) { return; }
        string previous = Child(records, Path.GetFileName(record) + StageReceipt.PreviousSuffix);
        File.Move(record, previous, true);
    }

    void Retire(string record)
    {
        try { File.GetAttributes(record); }
        catch (FileNotFoundException) { return; }
        string retired = Path.GetFileName(record) + "." + Guid.NewGuid().ToString("N");
        File.Move(record, Child(records, retired), false);
    }

    // A previous file may have moved away from this name. Keep its receipt,
    // but never let identical bytes prove a later save completed. Only use
    // this for an unoccupied stage path, not an in-place edit or replacement.
    internal bool PrepareNew(string name, string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path)) return false;
            string record = Record(name);
            Retire(Child(records, Path.GetFileName(record) + StageReceipt.PreviousSuffix));
            Retire(record);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

#if DK_DEVELOPMENT
    public Action<string> BeforeCommit;
#endif

    public byte[] Seal(string relative, FileStream file, string baseline, SftpEditBase evidence = null)
    {
        string path = Child(stage, relative);
        string record = Record(relative);
        file.Flush(true);
        using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // The first 32 bytes are always the staged file's digest. An optional
        // second digest identifies the only server revision observed before edit.
        byte[] digest = SHA256.HashData(source);
        byte[] payload = baseline == null ? digest : [.. digest, .. Convert.FromHexString(baseline)];
        if (baseline != null && evidence?.Digest == baseline) payload = SftpEditBase.Encode(payload, evidence);
        byte[] bytes = ProtectedData.Protect(payload, Binding(relative), DataProtectionScope.CurrentUser);
        var tmp = Child(records, Guid.NewGuid().ToString("N"));
        using (var output = File.Open(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(bytes);
            output.Flush(true);
        }
#if DK_DEVELOPMENT
        BeforeCommit?.Invoke(relative);
#endif
        File.Move(tmp, record, true);
        return digest;
    }
}
