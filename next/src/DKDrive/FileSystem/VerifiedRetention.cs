using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;

namespace DKDrive;

// One serialized worker per connection. Only its signed receipts enter this
// index. Legacy archives and recovery data are never discovered by wildcard.
internal sealed class VerifiedRetention(MountPlan plan, Profile profile)
{
    [StructLayout(LayoutKind.Sequential)]
    readonly record struct FileId(ulong Volume, ulong Low, ulong High);
    sealed record Proof(Guid Request, string Relative, DateTime CreatedUtc, long Size, string Digest, FileId File);

    [DllImport("kernel32.dll")]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileId id, uint size);
    [DllImport("kernel32.dll")]
    static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref int info, uint size);

    static FileId Identity(FileStream file) =>
        GetFileInformationByHandleEx(file.SafeFileHandle, 18, out var id, (uint)Marshal.SizeOf<FileId>()) &&
        (id.Low != 0 || id.High != 0) ? id : throw new IOException();

    static void Remove(FileStream held)
    {
        int delete = 1;
        if (!SetFileInformationByHandle(held.SafeFileHandle, 4, ref delete, sizeof(int))) throw new IOException();
    }

    readonly string state = plan.CachePath(profile);
    string Folder => Path.Combine(state, "verified-retention");
    string Receipt(Guid id) => Path.Combine(Folder, id.ToString("N") + ".proof");
    string Snapshot(Guid id) => Path.Combine(state, "requests", "copies", id.ToString("N"));
    byte[] Purpose(Guid id) => StageReceipt.Binding(profile.Id, Path.GetFileName(state), "verified-v1\0" + id.ToString("N"));
    readonly PriorityQueue<Proof, (DateTime, long)> oldest = new();
    readonly PriorityQueue<Proof, DateTime> retry = new();
    long sequence;
    bool loaded, incomplete;
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
    internal long LimitBytes { get; init; } = (long)profile.VerifiedGB << 30;
    internal long ManagedBytes { get; private set; }
    internal int Removed { get; private set; }
    internal bool Deferred { get; private set; }
    static long Charge(long size) => checked(((Math.Max(1, size) + 4095) / 4096) * 4096);
    static bool Expected(Exception e) => e is IOException or UnauthorizedAccessException or CryptographicException
        or JsonException or ArgumentException or FormatException or OverflowException;

    string Archive(string relative)
    {
        const string prefix = "stage.verified-";
        var parts = relative.Split('\\');
        if (parts.Length < 2 || !parts[0].StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(parts[0].AsSpan(prefix.Length), "N", out var id) || id == Guid.Empty ||
            parts.Any(MountPlan.AmbiguousWindowsName)) throw new IOException();
        var path = Path.Combine(state, relative);
        RecoveryItem.CheckWorkPath(plan.Root, path);
        return path;
    }

    void Add(Proof proof)
    {
        ManagedBytes = checked(ManagedBytes + Charge(proof.Size));
        oldest.Enqueue(proof, (proof.CreatedUtc, sequence++));
    }

    // Called only after server confirmation and the verified handle rename.
    // An interrupted or missing proof makes the archive ineligible for removal.
    internal void Record(Guid requestId, string archive, byte[] digest, FileStream? source = null)
    {
        try
        {
            var relative = Path.GetRelativePath(state, archive);
            if (profile.Id == Guid.Empty || requestId == Guid.Empty || digest.Length != 32 ||
                Archive(relative) != archive) throw new IOException();
            using var file = File.OpenRead(archive);
            var identity = Identity(file);
            if (source != null && Identity(source) != identity) throw new IOException();
            var proof = new Proof(requestId, relative, UtcNow(), file.Length, Convert.ToHexString(digest), identity);
            var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(proof), Purpose(requestId),
                DataProtectionScope.CurrentUser);
            string path = Receipt(requestId);
            RecoveryItem.CheckWorkPath(plan.Root, path);
            Directory.CreateDirectory(Folder);
            RecoveryItem.CheckWorkPath(plan.Root, path);
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            if (loaded) Add(proof);
        }
        catch (Exception e) when (Expected(e)) { incomplete = Deferred = true; }
    }

    Proof Read(FileStream held, Guid id)
    {
        if (held.Length is < 1 or > 262144) throw new IOException();
        var bytes = new byte[held.Length];
        held.ReadExactly(bytes);
        var clear = ProtectedData.Unprotect(bytes, Purpose(id), DataProtectionScope.CurrentUser);
        var proof = JsonSerializer.Deserialize<Proof>(clear);
        if (proof == null || id == Guid.Empty || proof.Request != id || proof.Size < 0 ||
            proof.CreatedUtc.Kind != DateTimeKind.Utc || string.IsNullOrEmpty(proof.Relative) ||
            proof.Digest is not { Length: 64 }) throw new IOException();
        return proof;
    }

    void Load(CancellationToken token)
    {
        oldest.Clear();
        ManagedBytes = 0;
        RecoveryItem.CheckWorkPath(plan.Root, Folder);
        try
        {
            foreach (var path in Directory.EnumerateFiles(Folder, "*.proof"))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) ||
                        path != Receipt(id)) throw new IOException();
                    RecoveryItem.CheckWorkPath(plan.Root, path);
                    using var file = File.OpenRead(path);
                    Add(Read(file, id));
                }
                catch (Exception e) when (Expected(e)) { incomplete = true; }
            }
        }
        catch (DirectoryNotFoundException) { }
        loaded = true;
    }

    FileStream Exclusive(string path)
    {
        RecoveryItem.CheckWorkPath(plan.Root, path);
        return new FileInfo(path).Create(FileMode.Open, FileSystemRights.Read | FileSystemRights.Delete,
            FileShare.None, RecoveryItem.VerificationBufferSize, FileOptions.SequentialScan, null);
    }

    void Retire(Proof proof, CancellationToken token)
    {
        using var receipt = Exclusive(Receipt(proof.Request));
        if (Read(receipt, proof.Request) != proof) throw new IOException();
        string path = Snapshot(proof.Request);
        RecoveryItem.CheckWorkPath(plan.Root, path);
        using var copy = File.OpenRead(path);
        using var file = Exclusive(Archive(proof.Relative));
        if (Identity(file) != proof.File || Identity(copy) == proof.File ||
            copy.Length != proof.Size || file.Length != proof.Size ||
            Convert.ToHexString(RecoveryItem.ReviewHash(copy, token)) != proof.Digest ||
            Convert.ToHexString(RecoveryItem.ReviewHash(file, token)) != proof.Digest) throw new IOException();
        token.ThrowIfCancellationRequested();
        Remove(file);
        try { Remove(receipt); }
        catch (IOException) { incomplete = true; }
    }

    internal void Trim(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Deferred = true;
        if (profile.Id == Guid.Empty || profile.VerifiedGB is < 1 or > 999999 ||
            profile.VerifiedDays is < 1 or > 999999 || LimitBytes <= 0) return;
        try
        {
            if (!loaded) Load(token);
            var now = UtcNow();
            var age = TimeSpan.FromDays(profile.VerifiedDays);
            while (retry.TryPeek(out _, out var due) && due <= now)
            {
                var entry = retry.Dequeue();
                oldest.Enqueue(entry, (entry.CreatedUtc, sequence++));
            }
            bool Due(Proof proof) => ManagedBytes > LimitBytes || now - proof.CreatedUtc >= age;
            for (int i = 0; i < 32 && oldest.TryPeek(out var proof, out _) && Due(proof); i++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (proof.CreatedUtc > now) throw new IOException();
                    Retire(proof, token);
                    ManagedBytes -= Charge(proof.Size);
                    Removed++;
                }
                catch (Exception e) when (Expected(e)) { retry.Enqueue(proof, now.AddSeconds(30)); }
                oldest.Dequeue();
            }
            Deferred = incomplete || retry.Count != 0 || (oldest.TryPeek(out var next, out _) && Due(next));
        }
        catch (Exception e) when (Expected(e)) { incomplete = true; }
    }
}
