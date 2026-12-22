using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace DKDrive;

// Test-only until safe replacement, metadata and interruption recovery are verified.
internal sealed partial class SftpPublishTrial
{
    readonly SftpClient client;
    readonly string target;
    readonly byte[]? baseline;
    readonly string scratch;
    readonly Guid id = Guid.NewGuid();
    public string? Journal { get; private set; }
    // The caller must validate the host key on both connections.
    internal SftpClient? VerificationClient { get; init; }
    sealed record Access([property: JsonRequired] int Owner, [property: JsonRequired] int Group, [property: JsonRequired] int Mode);
    readonly Access? originalAccess;
    sealed record Entry(string Target, Guid Id, byte[] Original, byte[] Edited, Access? OriginalAccess)
    {
        public string? Stage { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Access? NewFileAccess { get; init; }
    }

    FileStream? Record(string recoveryCopy, Entry entry, bool intent = false)
    {
        if (request != null)
        {
            if (entry.Id != request.Id || entry.Target != request.Target || entry.Original.Length != 0 ||
                Convert.ToHexString(entry.Edited) != request.Digest || requests!.Pin().Fingerprint != request.Fingerprint)
                throw new RecoveryChanged();
            if (intent) return requests.Begin(request);
            var access = entry.NewFileAccess ?? throw new RecoveryChanged();
            return requests.Prepare(request, new(access.Owner, access.Group, access.Mode));
        }
        var path = recoveryCopy + "." + id.ToString("N") + (intent ? ".intent" : ".json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry with { Stage = intent ? "intent" : "prepared" });
        var held = WriteAndHold(path, bytes);
        Journal = path;
        return held;
    }

    internal static FileStream? WriteAndHold(string path, byte[] bytes)
    {
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
            file.Flush(true);
        }
        return HoldRecord(path, bytes);
    }

    // Reopen with read sharing only. Verify the exact bytes across the close/open gap.
    internal static FileStream? HoldRecord(string path, byte[] expected)
    {
        var held = OpenCopy(path);
        if (held == null) return null;
        try
        {
            if (held.Length == expected.Length && SHA256.HashData(held).SequenceEqual(SHA256.HashData(expected)))
                return held;
        }
        catch (IOException) { }
        held.Dispose();
        return null;
    }

    static Access? ReadAccess(SftpClient client, string path) => NewFileObservation.ReadAccess(client, path) is { } a
        ? new Access(a.Owner, a.Group, a.Mode) : null;
    public string Backup => scratch + ".original";
    public string Upload => scratch + ".upload";

    // Capture when opening the PC edit, never by adopting whatever happens to
    // occupy the target at publish time. Sessions must already be host-key pinned.
    internal sealed record EditBase(string Host, int Port, string User, string Path,
        string Digest, NewFileRequest.Permissions Permissions);

    internal static EditBase CaptureBase(SftpClient reader, string directory, string name, byte[] sourceHash)
    {
        if (sourceHash.Length != 32 || !directory.StartsWith('/') ||
            !SftpCreate.ValidFolder(directory) || !SftpCreate.ValidName(name)) throw new RecoveryChanged();
        var path = directory.TrimEnd('/') + "/" + name;
        if (!SftpCreate.CheckName(reader, path, true)) throw new RecoveryChanged();
        var mode = NewFileObservation.ReadAccess(reader, path) ?? throw new RecoveryChanged();
        var digest = sourceHash.ToArray();
        if (!MatchesVersion(reader, path, new Access(mode.Owner, mode.Group, mode.Mode), digest) ||
            !SftpCreate.CheckName(reader, path, true)) throw new RecoveryChanged();
        var server = reader.ConnectionInfo;
        return new(server.Host, server.Port, server.Username, path, Convert.ToHexString(digest), mode);
    }

    static void Create(SftpClient client, string path, Stream input)
    {
        using var output = client.Open(path, FileMode.CreateNew, FileAccess.Write);
        input.CopyTo(output);
    }

    public SftpPublishTrial(SftpClient client, string directory, string name, bool newFile, EditBase? editBase = null)
    {
        if (!directory.StartsWith('/') || !SftpCreate.ValidFolder(directory) || !SftpCreate.ValidName(name))
            throw new ArgumentException("시험 파일 경로를 확인하세요.");
        this.client = client;
        target = directory.TrimEnd('/') + "/" + name;
        scratch = directory.TrimEnd('/') + "/.dk-" + id.ToString("N");
        if (newFile)
        {
            if (editBase != null) throw new RecoveryChanged();
            if (!Unchanged()) throw new IOException("이미 있는 서버 파일이거나 이름을 구분할 수 없습니다.");
        }
        else
        {
            var server = client.ConnectionInfo;
            if (editBase == null || editBase.Path != target || editBase.Host != server.Host ||
                editBase.Port != server.Port || editBase.User != server.Username) throw new RecoveryChanged();
            var mode = editBase.Permissions;
            originalAccess = new Access(mode.Owner, mode.Group, mode.Mode);
            baseline = Convert.FromHexString(editBase.Digest);
            if (baseline.Length != 32 || !Unchanged()) throw new RecoveryChanged();
        }
    }

    public enum Review { Unverified, Published, BackupChanged, TargetChanged, CanRestore, Restored, CandidateSaved }

    static readonly JsonSerializerOptions JournalJson = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    static Entry? ReadEntry(string directory, string name, string journal, Stream prepared, Stream? started)
    {
        if (!directory.StartsWith('/') || !SftpCreate.ValidFolder(directory) || !SftpCreate.ValidName(name) ||
            !Guid.TryParseExact(Path.GetExtension(Path.GetFileNameWithoutExtension(journal)).TrimStart('.'), "N", out var id))
            return null;
        Entry? entry;
        try
        {
            entry = JsonSerializer.Deserialize<Entry>(prepared, JournalJson);
            if (entry == null || entry.Stage is not (null or "prepared") || entry.Edited is not { Length: 32 } || entry.Original == null) return null;

            // A legacy intent for an existing target has the same fields as a
            // prepared journal. Only new-file metadata distinguishes the old formats.
            if (id == Guid.Empty || (entry.Stage == null && entry.NewFileAccess == null)) return null;
            var access = entry.NewFileAccess ?? entry.OriginalAccess;
            if (access is not { Owner: >= 0, Group: >= 0, Mode: >= 0 and <= 511 }) return null;
            if (started == null && entry.Stage != null) return null;
            if (started != null)
            {
                var intent = JsonSerializer.Deserialize<Entry>(started, JournalJson);
                if (intent == null || intent.Stage != (entry.Stage == null ? null : "intent")) return null;
                if (intent.NewFileAccess != null || intent.Id != entry.Id ||
                    intent.Target != entry.Target || intent.OriginalAccess != entry.OriginalAccess ||
                    intent.Original == null || !intent.Original.SequenceEqual(entry.Original) ||
                    intent.Edited == null || !intent.Edited.SequenceEqual(entry.Edited)) return null;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
        if (entry.Id != id || entry.Target != directory.TrimEnd('/') + "/" + name) return null;
        if (entry.NewFileAccess != null)
            return entry.OriginalAccess == null && entry.Original is { Length: 0 } ? entry : null;
        if (entry.OriginalAccess == null || entry.Original is not { Length: 32 }) return null;
        return entry;
    }

    static FileStream? OpenCopy(string path)
    {
        try { return File.OpenRead(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // A changed backup may contain a late write or an unrelated replacement.
    // Export only a stable candidate under a new PC name. Never restore it over the target.
    internal static bool SaveChangedBackup(MountPlan plan, Profile p, string secret, string name,
        string journal, string destination, CancellationToken cancel = default, Action? afterRead = null)
    {
        cancel.ThrowIfCancellationRequested();
        if (p.Protocol != "SFTP" || !p.Folder.StartsWith('/')) return false;
        destination = plan.CheckExportDestination(p, destination);
        return WithJournal(p.Folder, name, journal, entry =>
        {
            if (entry.OriginalAccess == null || entry.NewFileAccess != null) return Review.Unverified;
            var store = new NewFileRequest(plan, p);
            var pin = store.Pin();
            string backup = p.Folder.TrimEnd('/') + "/.dk-" + entry.Id.ToString("N") + ".original";
            bool Exact(SftpClient reader) => store.Pin() == pin &&
                SftpCreate.CheckName(reader, backup, true, cancel) && ReadAccess(reader, backup) == entry.OriginalAccess;
            return NewFileObservation.Connected(p, secret, plan, pin, reader =>
            {
                if (!Exact(reader)) return Review.Unverified;
                using var source = reader.OpenRead(backup);
                bool saved = SaveCandidate(source, entry.Original, destination, digest =>
                {
                    afterRead?.Invoke();
                    if (!Exact(reader)) return false;
                    return NewFileObservation.Connected(p, secret, plan, pin, other =>
                    {
                        if (!Exact(other)) return false;
                        using var fresh = other.OpenRead(backup);
                        return RecoveryItem.ReviewHash(fresh, cancel).SequenceEqual(digest) && Exact(other);
                    }, cancel);
                }, cancel);
                return saved ? Review.CandidateSaved : Review.Unverified;
            }, cancel);
        }) == Review.CandidateSaved;
    }

    internal static bool SaveCandidate(Stream source, byte[] original, string destination,
        Func<byte[], bool> verify, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var root = Path.GetPathRoot(destination)!;
        RecoveryItem.CheckWorkPath(root, destination);
        var temp = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        using var local = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            RecoveryItem.VerificationBufferSize, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        source.CopyToAsync(local, cancel).GetAwaiter().GetResult();
        local.Position = 0;
        var digest = RecoveryItem.ReviewHash(local, cancel);
        if (digest.SequenceEqual(original) || !verify(digest)) return false;
        RecoveryItem.WriteVerified(local, digest, destination, root, cancel).GetAwaiter().GetResult();
        return true;
    }

    static Review WithJournal(string directory, string name, string journal, Func<Entry, Review> inspect)
    {
        // An intent identifies unfinished work but never authorizes a restore.
        if (!Path.GetExtension(journal).Equals(".json", StringComparison.OrdinalIgnoreCase)) return Review.Unverified;
        using var prepared = OpenCopy(journal);
        if (prepared == null) return Review.Unverified;
        FileStream? intent;
        try { intent = File.OpenRead(Path.ChangeExtension(journal, "intent")); }
        catch (FileNotFoundException) { intent = null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Review.Unverified; }
        using var started = intent;
        var entry = ReadEntry(directory, name, journal, prepared, started);
        if (entry == null) return Review.Unverified;
        // Hold the exact PC version while checking the remote or considering a restore.
        string suffix = $".{entry.Id:N}.json";
        if (!journal.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return Review.Unverified;
        var copy = journal[..^suffix.Length];
        if (string.IsNullOrEmpty(Path.GetFileName(copy))) return Review.Unverified;
        using var held = OpenCopy(copy);
        if (held == null) return Review.Unverified;
        try
        {
            if (!SHA256.HashData(held).SequenceEqual(entry.Edited)) return Review.Unverified;
        }
        catch (IOException) { return Review.Unverified; }
        return inspect(entry);
    }

    // Called only with a separately verified connection and an explicit trial path.
    // A missing upload can mean that publication already succeeded. Never replay it.
    public static Review Recheck(SftpClient client, string directory, string name, string journal, bool restore = false) =>
        WithJournal(directory, name, journal, entry => InspectRemote(client, directory, entry, restore));

    static Review InspectRemote(SftpClient client, string directory, Entry entry, bool restore)
    {
        string prefix = directory.TrimEnd('/') + "/.dk-" + entry.Id.ToString("N");
        bool Matches(string path, byte[] hash) =>
            MatchesVersion(client, path, entry.NewFileAccess ?? entry.OriginalAccess, hash);
        var backup = prefix + ".original";
        var upload = prefix + ".upload";
        // New files have no predecessor. Never restore or replay an interrupted upload.
        if (entry.NewFileAccess != null)
        {
            bool NamesIntact() => SftpCreate.CheckName(client, entry.Target, true) &&
                !client.Exists(upload) && !client.Exists(backup) && client.Exists(entry.Target);
            return SftpCreate.ConfirmNew(NamesIntact, () => Matches(entry.Target, entry.Edited)) switch
            {
                SftpCreate.Confirmation.Confirmed => Review.Published,
                SftpCreate.Confirmation.Changed => Review.TargetChanged,
                _ => Review.Unverified
            };
        }
        return RecheckExisting(entry.Target, upload, backup, restore, client.Exists,
            path => Matches(path, entry.Original), path => Matches(path, entry.Edited),
            () => CheckRename(client, directory.TrimEnd('/') + "/.dk-" + Guid.NewGuid().ToString("N")),
            (from, to) => client.RenameFile(from, to, false),
            (path, present) => SftpCreate.CheckName(client, path, present));
    }

    internal static Review RecheckExisting(string target, string upload, string backup, bool restore,
        Func<string, bool> exists, Func<string, bool> originalIntact, Func<string, bool> editedIntact,
        Func<bool> checkRename, Action<string, string> rename, Func<string, bool, bool>? exactName = null)
    {
        bool Exact(string path, bool present) => exactName?.Invoke(path, present) ?? true;
        if (!exists(backup) || !Exact(backup, true)) return Review.Unverified;
        if (!originalIntact(backup)) return Review.BackupChanged;
        // A write to either file can overlap the other file's hash. Sample the pair
        // twice and reopen the edit after hashing the backup. No final read locks out later writes.
        Review InspectPair(bool published)
        {
            string edit = published ? target : upload;
            for (int pass = 0; pass < 2; pass++)
            {
                if (!editedIntact(edit)) return published ? Review.TargetChanged : Review.Unverified;
                if (!originalIntact(backup)) return Review.BackupChanged;
                if (!exists(edit)) return Review.Unverified;
                if (published && exists(upload)) return Review.Unverified;
                if (!published && exists(target)) return Review.TargetChanged;
            }
            // The final read of the old handle can overlap a change to the edit, too.
            if (!editedIntact(edit)) return published ? Review.TargetChanged : Review.Unverified;
            if (!published && exists(target)) return Review.TargetChanged;
            if (!exists(backup) || !exists(edit) || (published && exists(upload)) ||
                !Exact(backup, true) || !Exact(edit, true) || !Exact(published ? upload : target, false))
                return Review.Unverified;
            return published ? Review.Published : Review.CanRestore;
        }

        var state = InspectPair(exists(target));
        if (!restore || state != Review.CanRestore) return state;
        if (!checkRename() || exists(target)) return Review.Unverified;
        state = InspectPair(false);
        if (state != Review.CanRestore) return state;
        try { rename(backup, target); }
        catch (SshException) when (exists(target)) { return Review.TargetChanged; }
        // A successful rename response alone cannot account for all three names.
        for (int pass = 0; pass < 2; pass++)
            if (exists(backup) || !editedIntact(upload) || !originalIntact(target) ||
                !exists(upload) || !exists(target) || !Exact(upload, true) || !Exact(target, true) ||
                !Exact(backup, false)) return Review.Unverified;
        return !exists(backup) && editedIntact(upload) ? Review.Restored : Review.Unverified;
    }

    // Concurrent removal of disposable probes failed on the NAS. Serialize only
    // this trial process's cleanup, never publication or the target rename.
    static readonly Lock probeCleanup = new();
    static bool CheckRename(SftpClient client, string scratch)
    {
        string first = scratch + ".a", second = scratch + ".b";
        if (client.Exists(first) || client.Exists(second)) return false;
        Create(client, first, new MemoryStream([1]));
        Create(client, second, new MemoryStream([2]));
        try { client.RenameFile(first, second, false); return false; }
        catch (SshException)
        {
            lock (probeCleanup)
            {
                try
                {
                    if (!client.ReadAllBytes(first).SequenceEqual(new byte[] { 1 }) ||
                        !client.ReadAllBytes(second).SequenceEqual(new byte[] { 2 })) return false;
                    client.DeleteFile(first);
                    client.DeleteFile(second);
                    return true;
                }
                catch (SftpException) { return false; } // No replay after an uncertain cleanup.
            }
        }
    }

    static bool MatchesVersion(SftpClient client, string path, Access? expected, byte[] hash)
    {
        if (expected == null || !client.Exists(path) || ReadAccess(client, path) != expected) return false;
        using var input = client.OpenRead(path);
        return SHA256.HashData(input).SequenceEqual(hash) && client.Exists(path) && ReadAccess(client, path) == expected;
    }

    bool Unchanged() => baseline == null ? !client.Exists(target) && SftpCreate.CheckName(client, target, false) :
        SftpCreate.CheckName(client, target, true) && MatchesVersion(client, target, originalAccess, baseline);

    public bool Publish(string recoveryCopy, Action? beforeBackup = null, Action? beforeRename = null,
        Action? afterCreate = null, Action? beforeNewRename = null)
    {
        var check = VerificationClient;
        if (check == null || ReferenceEquals(client, check) || !check.IsConnected ||
            check.ConnectionInfo.Host != client.ConnectionInfo.Host ||
            check.ConnectionInfo.Port != client.ConnectionInfo.Port ||
            check.ConnectionInfo.Username != client.ConnectionInfo.Username) return false;
        using var local = File.Open(recoveryCopy, FileMode.Open, FileAccess.Read, FileShare.Read);
        var expected = SHA256.HashData(local);
        if (!Unchanged()) return false;
        // CheckRename itself creates two remote siblings. Persist the ID first.
        var entry = new Entry(target, id, baseline ?? [], expected, originalAccess);
        using var started = Record(recoveryCopy, entry, intent: true);
        if (started == null) return false;
        if (client.Exists(Upload) || client.Exists(Backup) || !CheckRename(client, scratch)) return false;
        local.Position = 0;
        Access? uploadAccess;
        FileStream? prepared = null;
        try
        {
            using (var output = client.Open(Upload, FileMode.CreateNew, FileAccess.Write))
            {
                afterCreate?.Invoke();
                uploadAccess = ReadAccess(client, Upload);
                if (uploadAccess == null || (originalAccess != null && uploadAccess != originalAccess)) return false;
                if (baseline == null)
                {
                    // Protect the new-file record before sending the first byte.
                    prepared = Record(recoveryCopy, entry with { NewFileAccess = uploadAccess });
                    if (prepared == null) return false;
                }
                local.CopyTo(output);
            }
            bool UploadIntact() => MatchesVersion(client, Upload, uploadAccess, expected);
            if (!UploadIntact() || !Unchanged()) return false;
            prepared ??= Record(recoveryCopy, entry);
            if (prepared == null || !check.IsConnected) return false;
            bool OriginalIntact(string path) => SftpCreate.CheckName(client, path, true) &&
                MatchesVersion(client, path, originalAccess, baseline!);
            if (!TryPublishNames(target, Upload, Backup, baseline != null, client.Exists, OriginalIntact, UploadIntact,
                (from, to) =>
                {
                    // Let a second trial session claim the name after the final existence check.
                    if (baseline == null) beforeNewRename?.Invoke();
                    client.RenameFile(from, to, false);
                }, beforeBackup, beforeRename,
                () => SftpCreate.CheckName(client, target, false) &&
                    (request == null || requests!.Pin().Fingerprint == request.Fingerprint))) return false;
            if (request != null)
                return requests!.InspectEntry(request, (entry, access) => Observe(check, entry, access)).Status ==
                    SftpCreate.Confirmation.Confirmed;
            return Journal != null &&
                Recheck(check, target[..target.LastIndexOf('/')] + "/", Path.GetFileName(target), Journal) == Review.Published;
        }
        // A concurrent rename can also invalidate a read between Exists and OpenRead.
        catch (SftpPathNotFoundException) when (baseline != null) { return false; }
        finally { prepared?.Dispose(); }
    }

    internal static bool TryPublishNames(string target, string upload, string backup, bool replace,
        Func<string, bool> exists, Func<string, bool> originalIntact, Func<bool> uploadIntact,
        Action<string, string> rename, Action? beforeBackup, Action? beforeRename,
        Func<bool>? newNameAvailable = null)
    {
        if (replace)
        {
            beforeBackup?.Invoke();
            if (exists(backup) || !uploadIntact() || !originalIntact(target)) return false;
            if (!exists(upload) || exists(backup) || !exists(target)) return false;
            try { rename(target, backup); }
            catch (SftpPathNotFoundException) { return false; }
            catch (SshException) when (exists(backup)) { return false; }
            // An unexpected backup may belong to another writer. Only explicit
            // recovery can restore a verified original into an unoccupied name.
            if (!originalIntact(backup)) return false;
        }
        // Never use posix-rename here. A new arrival wins and both copies remain.
        beforeRename?.Invoke();
        if (!uploadIntact() || (replace && !originalIntact(backup))) return false;
        // Reopen the upload: a writer may have changed it while the backup was being read.
        if (replace && !uploadIntact()) return false;
        if (!(newNameAvailable?.Invoke() ?? replace)) return false;
        if (!exists(upload) || exists(backup) != replace || exists(target)) return false;
        try { rename(upload, target); }
        catch (SshException) when (exists(target)) { return false; }
        return true;
    }
}
