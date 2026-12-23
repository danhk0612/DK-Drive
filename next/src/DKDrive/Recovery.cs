using System.Text.Json;
using System.Security.Cryptography;

namespace DKDrive;

enum RecoveryPolicy { Ask, Hold, Copy }

sealed class RecoveryChanged() : IOException("PC 저장본이 변경되었습니다. ‘다시 확인’을 눌러 주세요.");

record RecoveryItem(string PathOnDisk, string Name, bool Complete, string Reason)
{
    // History belongs to a path, not necessarily the same document. Keep these
    // candidates outside pending items, comparison, and resume decisions.
    internal (long Length, DateTime Modified)? HistoryStamp { get; init; }

    internal async Task<RecoveryItem> InspectHistory(CancellationToken cancel)
    {
        using var file = OpenSource();
        if (HistoryStamp != (file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle)))
            throw new RecoveryChanged();
        var digest = await CheckedHash(file, cancel);
        return this with { Complete = true, InspectedHash = digest };
    }

    internal bool HasStagePath(MountPlan plan, Profile profile) =>
        profile.Protocol == "SFTP" && !EmptyFolder && !PreviousEdit &&
        !Name.Split('\\').Any(MountPlan.AmbiguousWindowsName) &&
        PathOnDisk == Path.Combine(plan.CachePath(profile), "stage", Name);

    internal bool UnconfirmedStage(MountPlan plan, Profile profile) =>
        !Complete && Receipt == null && HistoryStamp == null && RemovedProfileId == null &&
        WorkBase == null && RecoveryBase == null && CacheBase == Path.GetDirectoryName(plan.WriteRoot(profile)) &&
        HasStagePath(plan, profile);

    // Keep the item incomplete. This digest identifies bytes for manual export only.
    internal async Task<RecoveryItem> InspectStage(MountPlan plan, Profile profile, CancellationToken cancel)
    {
        if (!UnconfirmedStage(plan, profile)) throw new RecoveryChanged();
        using var file = OpenSource();
        return this with { InspectedHash = await CheckedHash(file, cancel) };
    }

    internal async Task ExportStage(MountPlan plan, Profile profile, string destination, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!UnconfirmedStage(plan, profile) || InspectedHash?.Length != 32) throw new RecoveryChanged();
        destination = plan.CheckExportDestination(profile, destination);
        await using var source = OpenSource();
        await WriteVerified(source, await CheckedHash(source, cancel), destination,
            managedRoot: Path.GetPathRoot(destination), cancellation: cancel);
    }

    internal List<RecoveryItem> History(MountPlan plan, Profile profile, CancellationToken cancel)
    {
        if (!HasStagePath(plan, profile)) return [];
        var state = plan.CachePath(profile);
        var binding = StageReceipt.Binding(profile.Id, Path.GetFileName(state), Name);
        var folder = Path.Combine(state, "history", Convert.ToHexString(binding));
        if (!CheckPath(plan.Root, folder, true)) return [];
        var files = new List<FileInfo>();
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
        {
            cancel.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(file.Name, "N", out _)) continue;
            CheckWorkPath(plan.Root, file.FullName);
            files.Add(file);
        }
        return files.OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal)
            .Select((file, index) => new RecoveryItem(file.FullName, Name, false, "이전 사본")
            {
                HistoryStamp = (file.Length, file.LastWriteTimeUtc), CacheBase = plan.Root, ExportExcludedRoot = plan.Root,
                PendingGroup = $"{index + 1}. {file.LastWriteTime:yyyy-MM-dd HH:mm:ss} · {file.Length:N0} 바이트"
            }).ToList();
    }

    internal bool EmptyFolder { get; init; }
    internal bool PreviousEdit { get; init; }
    internal Guid? RemovedProfileId { get; init; }
    internal string? PreviousWorkGroup { get; init; }
    internal string? PendingGroup { get; init; }
    internal string? Variant { get; init; }
    internal string? NameNumber { get; init; }
    string DisplayPath => NameNumber == null ? Name : $"이름 {NameNumber}  ·  {Name}";
    public string DisplayName => (PreviousWorkGroup ?? PendingGroup) switch
    {
        null => DisplayPath,
        string group when Variant != null => $"{group}  ·  {Variant}  ·  {DisplayPath}",
        string group => $"{group}  ·  {DisplayPath}"
    };

    // Only normalize the grouping key. Never use it for selection, file access or server requests.
    internal static void NumberSimilarNames(List<RecoveryItem> items)
    {
        static string Key(string label)
        {
            try { return label.Normalize(); }
            catch (ArgumentException) { return label; }
        }
        var groups = Enumerable.Range(0, items.Count).GroupBy(i => Key(items[i].DisplayName), StringComparer.Ordinal);
        foreach (var group in groups)
        {
            int count = group.Count();
            if (count < 2) continue;
            int number = 0;
            foreach (int i in group.OrderBy(i => items[i].Name, StringComparer.Ordinal))
                items[i] = items[i] with { NameNumber = $"{++number}/{count}" };
        }
    }

    internal byte[]? InspectedHash { get; init; }
    internal StageReceipt? Receipt { get; init; }
    internal string? WorkBase { get; init; }
    internal string? CacheBase { get; init; }
    internal string? ExportExcludedRoot { get; init; }
    internal string? RecoveryBase { get; init; }
    internal string? SourceRoot => WorkBase ?? CacheBase ?? RecoveryBase;

    string PathId => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(PathOnDisk)));

    // Previous-drive review runs on a worker. Stop between reads, without changing
    // the normal synchronous hashing path used by the transfer safety checks.
    internal static byte[] ReviewHash(Stream source, CancellationToken cancellation)
    {
        return cancellation.CanBeCanceled ? BufferedHash(source, cancellation) : SHA256.HashData(source);
    }

    internal static byte[] BufferedHash(Stream source, CancellationToken cancellation = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(VerificationBufferSize);
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                int read = source.Read(buffer, 0, VerificationBufferSize);
                if (read == 0) return hash.GetHashAndReset();
                hash.AppendData(buffer, 0, read);
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    // Only previous-drive review may return a partial list, and only with a visible warning.
    // Never use a partial result to decide whether a drive may reconnect or upload.
    internal static List<T> ReviewFolder<T>(Func<List<T>> read, Action? unavailable)
    {
        try { return read(); }
        catch (Exception ex) when (unavailable != null && ex is IOException or UnauthorizedAccessException)
        {
            unavailable();
            return [];
        }
    }

    string ArchiveName => Path.GetFileName(PreviousEdit ? Name : PathOnDisk);

    internal static void AppendSavedCopies(string root, HashSet<Guid> registered, List<RecoveryItem> items,
        CancellationToken cancellation = default, Action? unavailable = null)
    {
        cancellation.ThrowIfCancellationRequested();
        // FindCopy only offers the original leaf name. A version folder identifies
        // the expected bytes, not the current contents of every file in it.
        var existing = items.Where(x => x.InspectedHash != null)
            .Select(x => (x.RemovedProfileId, x.PathId, Convert.ToHexString(x.InspectedHash!), x.ArchiveName))
            .ToHashSet();
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        // An occupied profile, path or version directory is not an empty archive.
        List<string> Entries(string parent, bool filesOnly = false) => ReviewFolder<string>(() =>
        {
            if (!CheckPath(root, parent, directory: true)) return [];
            var entries = filesOnly ? Directory.EnumerateFiles(parent, "*", options)
                : Directory.EnumerateFileSystemEntries(parent, "*", options);
            return entries.Order(StringComparer.OrdinalIgnoreCase).ToList();
        }, unavailable);
        int number = 0;
        foreach (string profile in Entries(root))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(profile), "N", out var id) || registered.Contains(id)) continue;
            foreach (string folder in Entries(profile))
            {
                cancellation.ThrowIfCancellationRequested();
                string pathId = Path.GetFileName(folder);
                if (pathId.Length != 64 || !pathId.All(Uri.IsHexDigit)) continue;
                foreach (string version in Entries(folder))
                {
                    cancellation.ThrowIfCancellationRequested();
                    string label = Path.GetFileName(version);
                    if (label.Length != 64 && (label.Length != 97 || label[64] != '-' ||
                        !Guid.TryParseExact(label.AsSpan(65), "N", out _))) continue;
                    string hash = label[..64];
                    if (!hash.All(Uri.IsHexDigit)) continue;
                    byte[] expected = Convert.FromHexString(hash);
                    foreach (string file in Entries(version, filesOnly: true))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        CheckWorkPath(root, file);
                        string name = Path.GetFileName(file);
                        if (existing.Contains((id, pathId, hash, name)))
                        {
                            try
                            {
                                using var source = OpenForVerification(file);
                                if (CryptographicOperations.FixedTimeEquals(ReviewHash(source, cancellation), expected)) continue;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                // Keep the entry visible. Selection and export both verify the file again.
                            }
                        }
                        items.Add(new(file, name, true, "별도 복구본")
                        {
                            RecoveryBase = root, RemovedProfileId = id, InspectedHash = expected,
                            PendingGroup = $"복구본 {++number}"
                        });
                    }
                }
            }
        }
    }

    internal static void CheckWorkPath(string work, string path) => CheckPath(work, path, directory: false);

    static bool CheckPath(string work, string path, bool directory)
    {
        string relative = Path.GetRelativePath(work, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
            throw new IOException("지정된 PC 저장 폴더 밖의 경로입니다.");

        // Inspect parents first, including the work directory itself. Missing
        // descendants are normal when creating a new copy.
        string current = work;
        foreach (string part in relative.Split(Path.DirectorySeparatorChar).Prepend("."))
        {
            if (part != ".") current = Path.Combine(current, part);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("PC 저장 경로에 링크가 있습니다. 폴더를 확인하세요.");
            if (directory && !attributes.HasFlag(FileAttributes.Directory))
                throw new IOException("복구 폴더 위치에 파일이 있습니다. PC 저장 경로를 확인하세요.");
        }
        return true;
    }

    // Buffer sequential SHA-256 reads without changing the file sharing or verification steps.
    internal const int VerificationBufferSize = 64 * 1024;

    static FileStream OpenForVerification(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, VerificationBufferSize, FileOptions.SequentialScan);

    internal FileStream OpenSource()
    {
        if (SourceRoot != null) CheckWorkPath(SourceRoot, PathOnDisk);
        return OpenForVerification(PathOnDisk);
    }

    internal async Task<byte[]> CheckedHash(Stream source, CancellationToken cancellation = default)
    {
        var digest = await SHA256.HashDataAsync(source, cancellation);
        if (InspectedHash != null && !CryptographicOperations.FixedTimeEquals(digest, InspectedHash))
            throw new RecoveryChanged();
        return digest;
    }

    public async Task<string> Preserve(string root, Guid profileId) =>
        await VerifiedCopy(root, profileId, true) ?? throw new IOException("전체 파일을 확인할 수 없습니다.");

    public Task<string?> FindCopy(string root, Guid profileId, CancellationToken cancellation = default) =>
        VerifiedCopy(root, profileId, false, cancellation);

    async Task<string?> VerifiedCopy(string root, Guid profileId, bool create, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Complete) return null;
        string parent = Path.Combine(root, profileId.ToString("N"), PathId);
        if (!CheckPath(root, parent, directory: true) && !create) return null;
        await using var source = OpenSource();
        var digest = await CheckedHash(source, cancellation);
        string hash = Convert.ToHexString(digest);
        string dir = Path.Combine(parent, hash);
        string name = ArchiveName;
        async Task<bool> Matches(string path)
        {
            CheckWorkPath(root, path);
            await using var result = OpenForVerification(path);
            var verified = await SHA256.HashDataAsync(result, cancellation);
            return CryptographicOperations.FixedTimeEquals(digest, verified);
        }

        // An edited recovery copy belongs to the user. Keep it and look for a
        // verified sibling even if the original was moved after a prior retry.
        string destination = Path.Combine(dir, name);
        bool changed = false;
        Exception? unavailable = null;
        IEnumerable<string> Candidates()
        {
            // Open the sibling directory listing only if the primary copy did not match.
            yield return dir;
            foreach (var path in Directory.EnumerateFileSystemEntries(parent, hash + "-*"))
            {
                cancellation.ThrowIfCancellationRequested();
                if (Guid.TryParseExact(Path.GetFileName(path).AsSpan(hash.Length + 1), "N", out _))
                    yield return path;
            }
        }
        if (CheckPath(root, parent, directory: true))
        {
            foreach (var candidate in Candidates())
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    if (!CheckPath(root, candidate, directory: true)) continue;
                    string existing = Path.Combine(candidate, name);
                    if (!CheckPath(root, existing, directory: false)) continue;
                    if (!Directory.Exists(existing) && await Matches(existing)) return existing;
                    changed = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Reject this candidate, but allow an independently verified sibling.
                    unavailable = ex;
                }
            }
        }
        if (unavailable != null)
            throw new IOException("기존 복구본을 확인할 수 없습니다.", unavailable);
        if (!create)
        {
            if (changed) throw new IOException("복구본 대조에 실패했습니다.");
            return null;
        }
        if (changed) destination = Path.Combine(dir + "-" + Guid.NewGuid().ToString("N"), name);
        CheckWorkPath(root, destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        try
        {
            // Keep interrupted writes out of the version folders scanned by AppendSavedCopies.
            await WriteVerified(source, digest, destination, root, stagingDirectory: parent);
        }
        catch (IOException ex) when (ex.HResult is unchecked((int)0x80070050) or unchecked((int)0x800700B7)
                                     && File.Exists(destination))
        {
            // Another recovery may have published first. Verify its bytes below.
        }
        if (!await Matches(destination)) throw new IOException("복구본 대조에 실패했습니다.");
        return destination;
    }

    public async Task CopyTo(string destination, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Complete) throw new IOException("전체 파일이 있는지 확인할 수 없습니다.");
        // Saving into stage would make the exported copy look like a new pending edit.
        destination = MountPlan.NormalizeExportDestination(destination);
        if (ExportExcludedRoot != null && destination.StartsWith(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(ExportExcludedRoot)) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new IOException("DK-Drive 데이터 폴더 밖에 새 파일을 저장하세요.");
        // A directory link can redirect a seemingly external copy into the write cache.
        string? destinationRoot = ExportExcludedRoot == null ? null : Path.GetPathRoot(destination);
        if (destinationRoot != null) CheckWorkPath(destinationRoot, destination);
        // Avoid hashing and copying a large source for a name already in use.
        // WriteVerified still publishes without overwrite if another save wins later.
        try
        {
            _ = File.GetAttributes(destination);
            throw new IOException("이미 사용 중인 이름입니다. 새 이름을 선택하세요.");
        }
        catch (FileNotFoundException) { }
        await using var source = OpenSource();
        await WriteVerified(source, await CheckedHash(source, cancellation), destination, destinationRoot, cancellation);
    }

    internal static async Task WriteVerified(Stream source, byte[] digest, string destination, string? managedRoot = null,
        CancellationToken cancellation = default, string? stagingDirectory = null)
    {
        cancellation.ThrowIfCancellationRequested();
        destination = Path.GetFullPath(destination);
        var temp = Path.Combine(stagingDirectory ?? Path.GetDirectoryName(destination)!, Path.GetRandomFileName() + ".partial");
        if (managedRoot != null) CheckWorkPath(managedRoot, temp);
        var copy = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            VerificationBufferSize, FileOptions.SequentialScan);
        try
        {
            await using (copy)
            {
                if (source.Position != 0) source.Position = 0;
                await source.CopyToAsync(copy, cancellation);
                cancellation.ThrowIfCancellationRequested();
                copy.Flush(flushToDisk: true);
                copy.Position = 0;
                var copied = await SHA256.HashDataAsync(copy, cancellation);
                if (!CryptographicOperations.FixedTimeEquals(digest, copied))
                    throw new IOException("복구본 내용이 일치하지 않습니다. 원본 캐시를 유지합니다.");
            }
            if (managedRoot != null)
            {
                CheckWorkPath(managedRoot, temp);
                CheckWorkPath(managedRoot, destination);
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: false);
        }
        catch
        {
            if (managedRoot != null) CheckWorkPath(managedRoot, temp);
            File.Delete(temp);
            throw;
        }
    }
}

// A protected local receipt permits recovery and comparison only. Keep it
// outside the mount, stop and replay paths, which must still see pending data.
sealed record StageReceipt(string? Baseline)
{
    internal SftpEditBase? EditBase { get; init; }
    internal const string PreviousSuffix = ".previous";

    static FileStream OpenRecord(string root, string record, out bool historyOnly)
    {
        historyOnly = false;
        RecoveryItem.CheckWorkPath(root, record);
        try { return File.OpenRead(record); }
        catch (FileNotFoundException)
        {
            historyOnly = true;
            RecoveryItem.CheckWorkPath(root, record + PreviousSuffix);
            return File.OpenRead(record + PreviousSuffix);
        }
    }

    internal static byte[] Binding(Guid profile, string target, string name) =>
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{profile:N}\0{target}\0{name}"));

    internal static IEnumerable<RecoveryItem> Review(RecoveryItem item, string profileRoot, CancellationToken cancellation)
    {
        var current = Verify(item, profileRoot, cancellation, out var previous);
        if (previous != null) yield return previous;
        yield return current;
    }

    static RecoveryItem Verify(RecoveryItem item, string profileRoot, CancellationToken cancellation,
        out RecoveryItem? previous)
    {
        previous = null;
        if (item.Complete || item.EmptyFolder || item.CacheBase == null ||
            !Guid.TryParseExact(Path.GetFileName(Path.TrimEndingDirectorySeparator(profileRoot)), "N", out var profile) ||
            profile == Guid.Empty) return item;

        string[] parts = Path.GetRelativePath(profileRoot, item.PathOnDisk).Split('\\', 3);
        if (parts.Length != 3 || parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit) ||
            parts[1] != "stage" || parts[2] != item.Name || item.Name.Split('\\').Any(MountPlan.AmbiguousWindowsName))
            return item;

        try
        {
            cancellation.ThrowIfCancellationRequested();
            byte[] binding = Binding(profile, parts[0], item.Name);
            string record = Path.Combine(profileRoot, parts[0], "receipts", Convert.ToHexString(binding));
            using var file = OpenRecord(item.CacheBase, record, out bool historyOnly);
            if (file.Length is < 1 or > 4096) return item;
            byte[] encrypted = new byte[(int)file.Length];
            file.ReadExactly(encrypted);
            var payload = ProtectedData.Unprotect(encrypted, binding, DataProtectionScope.CurrentUser);
            var editBase = SftpEditBase.Decode(payload);
            if (payload.Length is not (32 or 64) && editBase == null) return item;
            // A history receipt can never prove the current file. Its lock
            // or size must not prevent verification of the saved snapshot.
            using var source = historyOnly ? null : item.OpenSource();
            byte[]? digest = source == null ? null : RecoveryItem.ReviewHash(source, cancellation);
            if (digest == null || !CryptographicOperations.FixedTimeEquals(payload.AsSpan(0, 32), digest))
            {
                // The current bytes remain incomplete. Only a prior snapshot
                // matching the protected receipt for this exact path can be exported.
                string folder = Path.Combine(profileRoot, parts[0], "history", Convert.ToHexString(binding));
                RecoveryItem.CheckWorkPath(item.CacheBase, folder);
                foreach (var path in Directory.EnumerateFiles(folder))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!Guid.TryParseExact(Path.GetFileName(path), "N", out _)) continue;
                    var candidate = item with { PathOnDisk = path };
                    byte[] hash;
                    try
                    {
                        using var saved = candidate.OpenSource();
                        hash = RecoveryItem.ReviewHash(saved, cancellation);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        // A locked or vanished snapshot says nothing about the next one.
                        continue;
                    }
                    if (!CryptographicOperations.FixedTimeEquals(payload.AsSpan(0, 32), hash)) continue;
                    previous = candidate with
                    {
                        Complete = true, PreviousEdit = true, InspectedHash = hash,
                        Reason = "이전 저장본 · PC 저장 기록과 일치"
                    };
                    break;
                }
                return item;
            }
            string? baseline = editBase?.Digest ?? (payload.Length == 64 ? Convert.ToHexString(payload.AsSpan(32)) : null);
            return item with
            {
                Complete = true,
                InspectedHash = digest,
                Receipt = new StageReceipt(baseline) { EditBase = editBase },
                Reason = baseline == null ? "PC 저장 확인 · 서버 기준 미확인" : "PC 저장 확인 · 서버 미전송"
            };
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
        {
            return item;
        }
    }
}

sealed class PendingCache(List<RecoveryItem> items) : IOException("미전송 파일 또는 확인이 필요한 캐시가 있습니다.")
{
    public List<RecoveryItem> Items { get; } = items;

    internal static async Task<int> PreserveCopies(IEnumerable<RecoveryItem> items, string root, Guid profileId)
    {
        int failed = 0;
        foreach (var item in items.Where(x => x.Complete))
        {
            try { await item.Preserve(root, profileId); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed++; }
        }
        return failed;
    }

    // Directory.Exists also returns false for access failures and occupied paths.
    static bool CacheDirectory(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("캐시 폴더가 파일 또는 링크로 바뀌어 전송을 보류합니다.");
        return true;
    }

    internal static bool HasProfileCache(string profileRoot) =>
        CacheDirectory(Path.GetDirectoryName(Path.GetFullPath(profileRoot))!) && CacheDirectory(profileRoot);

    internal static IEnumerable<string> CacheFiles(string root, CancellationToken cancellation = default,
        Action<string>? emptyFolder = null)
    {
        if (!CacheDirectory(root)) yield break;
        var folders = new Stack<DirectoryInfo>();
        folders.Push(new(root));
        while (folders.TryPop(out var folder))
        {
            bool empty = true;
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                cancellation.ThrowIfCancellationRequested();
                empty = false;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("캐시 안에 링크가 있어 전송을 보류합니다.");
                if (entry is DirectoryInfo child) folders.Push(child);
                else yield return entry.FullName;
            }
            // The stage root is created at mount time. Only empty descendants represent work.
            if (empty && emptyFolder != null && !folder.FullName.Equals(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
                emptyFolder(folder.FullName);
        }
    }

    internal static List<RecoveryItem> FromRemovedProfiles(string root, HashSet<Guid> registered,
        CancellationToken cancellation = default, Action? unavailable = null)
    {
        var cache = Path.Combine(root, "cache");
        var files = new List<RecoveryItem>();
        cancellation.ThrowIfCancellationRequested();
        var profiles = RecoveryItem.ReviewFolder<string>(() => CacheDirectory(cache)
            ? Directory.EnumerateFileSystemEntries(cache).Order(StringComparer.OrdinalIgnoreCase).ToList()
            : [], unavailable);
        int groupCount = 0;
        foreach (var path in profiles)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(path), "N", out var id) || registered.Contains(id)) continue;
            var pending = RecoveryItem.ReviewFolder(() =>
            {
                var items = new List<RecoveryItem>();
                InspectCore(path, items, cancellation: cancellation, unavailable: unavailable);
                return GroupForReview(path, null, groupCount, cancellation, items);
            }, unavailable);
            groupCount += pending.Select(item => item.PendingGroup).Distinct().Count();
            foreach (var item in pending)
                files.Add(item with { RemovedProfileId = id });
        }
        return files;
    }

    internal static List<RecoveryItem> ForReview(string profileRoot, string? currentTarget, int offset = 0,
        CancellationToken cancellation = default) =>
        GroupForReview(profileRoot, currentTarget, offset, cancellation, Inspect(profileRoot, cancellation));

    static List<RecoveryItem> GroupForReview(string profileRoot, string? currentTarget, int offset,
        CancellationToken cancellation, List<RecoveryItem> items)
    {
        // Group by cache directory, never by file name. Keep the original path
        // and digest for recovery and leave comparison eligibility to MountPlan.
        string? current = Path.GetFileName(currentTarget);
        var groups = items.SelectMany(item => StageReceipt.Review(item, profileRoot, cancellation)).GroupBy(item =>
            Path.GetRelativePath(profileRoot, item.PathOnDisk).Split(Path.DirectorySeparatorChar, 2)[0],
            StringComparer.OrdinalIgnoreCase);
        var result = new List<RecoveryItem>();
        foreach (var group in groups.OrderByDescending(g => string.Equals(g.Key, current, StringComparison.OrdinalIgnoreCase))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            string label = current == null ? $"삭제 전 미전송 {++offset}"
                : string.Equals(group.Key, current, StringComparison.OrdinalIgnoreCase) ? "현재 대상"
                : group.Key.Length == 64 && group.Key.All(Uri.IsHexDigit) ? $"이전 대상 {++offset}"
                : $"대상 미확인 {++offset}";
            // Separate cache sessions can contain different bytes for the same remote path.
            // The order is deterministic, not a claim about which version is newest.
            foreach (var files in group.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellation.ThrowIfCancellationRequested();
                int count = files.Count();
                if (count == 1)
                {
                    result.Add(files.First() with { PendingGroup = label });
                    continue;
                }
                if (count == 2 && files.Any(x => x.PreviousEdit))
                {
                    foreach (var item in files)
                        result.Add(item with { PendingGroup = label, Variant = item.PreviousEdit ? "이전 저장본" : "저장 미확인" });
                    continue;
                }
                int index = 0;
                foreach (var item in files.OrderBy(x => x.PathOnDisk, StringComparer.Ordinal))
                    result.Add(item with { PendingGroup = label, Variant = $"후보 {++index}/{count}" });
            }
        }
        RecoveryItem.NumberSimilarNames(result);
        return result;
    }

    // Duplicate-property checks are case-sensitive. Do not let a second spelling
    // contradict a field that controls replay or export eligibility.
    static void CheckMetadataNames(JsonElement element, bool range)
    {
        foreach (var field in element.EnumerateObject())
        {
            if (field.NameEquals("Size"u8) || (range ? field.NameEquals("Pos"u8) :
                field.NameEquals("Dirty"u8) || field.NameEquals("Rs"u8))) continue;
            string name = field.Name;
            if (name.Equals("Size", StringComparison.OrdinalIgnoreCase) ||
                (range ? name.Equals("Pos", StringComparison.OrdinalIgnoreCase) :
                    name.Equals("Dirty", StringComparison.OrdinalIgnoreCase) || name.Equals("Rs", StringComparison.OrdinalIgnoreCase)))
                throw new JsonException();
        }
    }

    // A clean partial cache can have gaps, but no range may claim absent bytes.
    static bool CoversFile(JsonElement ranges, long size, long? length, bool clean)
    {
        if (size < 0 || length > size) throw new JsonException();
        if (ranges.ValueKind == JsonValueKind.Null) return size == 0;
        if (ranges.ValueKind != JsonValueKind.Array) throw new JsonException();
        if (ranges.GetArrayLength() == 0) return size == 0;
        long end = 0;
        foreach (var range in ranges.EnumerateArray())
        {
            CheckMetadataNames(range, range: true);
            long start = range.GetProperty("Pos").GetInt64();
            long count = range.GetProperty("Size").GetInt64();
            // Check by subtraction before adding to avoid overflowing a malformed end.
            if (start < end || start > size || count < 0 || count > size - start ||
                (count == 0 && (size != 0 || ranges.GetArrayLength() != 1)))
                throw new JsonException();
            end = start + count;
            // Truncated dirty files remain visible as partial, never eligible for export.
            if (clean && end > length) throw new JsonException();
        }
        return ranges.GetArrayLength() == 1 && ranges[0].GetProperty("Pos").GetInt64() == 0 && end == size;
    }

    // Only inspect the application's original write-capable cache. Never attach
    // an interrupted cache to a new process, even if the name or credentials changed.
    public static List<RecoveryItem> Inspect(string profileRoot, CancellationToken cancellation = default)
    {
        var pending = new List<RecoveryItem>();
        InspectCore(profileRoot, pending, cancellation: cancellation);
        return pending;
    }

    // Preserve cross-target conflicts and reparse checks. Only the selected names
    // need VFS pairing, metadata reads and content verification during a transfer.
    internal static List<RecoveryItem> InspectForTransfer(string profileRoot, string source, string destination,
        CancellationToken cancellation)
    {
        var pending = new List<RecoveryItem>();
        InspectCore(profileRoot, pending, cancellation: cancellation, sourceName: source, destinationName: destination);
        return pending;
    }

    // Neither shortcut produces items that can authorize recovery or transfer.
    internal static int CountPending(string profileRoot) => InspectCore(profileRoot, null);
    internal static bool HasPending(string profileRoot) => InspectCore(profileRoot, null, firstOnly: true) != 0;

    static int InspectCore(string profileRoot, List<RecoveryItem>? pending, bool firstOnly = false,
        CancellationToken cancellation = default, Action? unavailable = null,
        string? sourceName = null, string? destinationName = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!HasProfileCache(profileRoot)) return 0;
        bool Selected(ReadOnlySpan<char> name) => sourceName == null ||
            name.Equals(sourceName, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(destinationName, StringComparison.OrdinalIgnoreCase);
        var cacheRoot = Path.GetDirectoryName(Path.GetFullPath(profileRoot))!;
        int count = 0;
        void Add(RecoveryItem item)
        {
            count++;
            pending?.Add(item with { CacheBase = cacheRoot, ExportExcludedRoot = profileRoot });
        }
        foreach (var entry in new DirectoryInfo(profileRoot).EnumerateFileSystemInfos())
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry is not DirectoryInfo && (entry.Name.Length != 64 || !entry.Name.All(Uri.IsHexDigit))) continue;
            int before = count;
            try
            {
                if (InspectTarget(entry.FullName)) return 1;
            }
            catch (Exception ex) when (unavailable != null && pending != null &&
                ex is IOException or UnauthorizedAccessException)
            {
                // Only previous-drive review supplies this callback. Discard this target's
                // incomplete in-memory results, never the files or other targets.
                pending.RemoveRange(before, count - before);
                count = before;
                unavailable();
            }
        }
        return count;

        bool InspectTarget(string target)
        {
            if (!CacheDirectory(target)) return false;
            var data = Path.Combine(target, "vfs");
            var meta = Path.Combine(target, "vfsMeta");
            var stage = Path.Combine(target, "stage");
            var staged = new Dictionary<string, string>(StringComparer.Ordinal);
            void HoldFolder(string path)
            {
                var name = Path.GetRelativePath(stage, path);
                if (Selected(name)) Add(new(path, name, false, "빈 폴더 · 서버 미전송") { EmptyFolder = true });
            }
            foreach (var file in CacheFiles(stage, cancellation, HoldFolder))
            {
                // Matched and unmatched stage files both block unattended login.
                if (firstOnly) return true;
                var name = Path.GetRelativePath(stage, file);
                if (Selected(name)) staged.Add(name, file);
            }
            // Windows can open a differently cased sibling in the other tree.
            // Pair only the exact names observed in both directory listings.
            var paths = new Dictionary<string, (string? Data, string? Meta)>(StringComparer.Ordinal);
            static int RemoteNameStart(string rel) =>
                rel.IndexOf(Path.DirectorySeparatorChar) + 1;
            foreach (var file in CacheFiles(data, cancellation))
            {
                string rel = Path.GetRelativePath(data, file);
                if (sourceName == null || Selected(rel.AsSpan(RemoteNameStart(rel)))) paths.Add(rel, (file, null));
            }
            int unmatched = paths.Count;
            foreach (var file in CacheFiles(meta, cancellation))
            {
                string rel = Path.GetRelativePath(meta, file);
                if (sourceName != null && !Selected(rel.AsSpan(RemoteNameStart(rel)))) continue;
                var pair = paths.GetValueOrDefault(rel);
                // Automatic login needs only a veto. Never use this shortcut for counts or recovery.
                if (firstOnly && pair.Data == null) return true;
                if (pair.Data != null && pair.Meta == null) unmatched--;
                paths[rel] = (pair.Data, file);
            }
            if (firstOnly && unmatched != 0) return true;
            // An earlier match removes the stage before later sessions (possibly locked) are inspected.
            Dictionary<string, string>? lastStage = null;
            if (pending == null && staged.Count > 0)
            {
                lastStage = new(StringComparer.Ordinal);
                foreach (string rel in paths.Keys)
                {
                    if (!rel.StartsWith("stage", StringComparison.OrdinalIgnoreCase)) continue;
                    string name = rel[RemoteNameStart(rel)..];
                    if (staged.ContainsKey(name)) lastStage[name] = rel;
                }
            }
            foreach (var (rel, pair) in paths)
            {
                cancellation.ThrowIfCancellationRequested();
                if (firstOnly && count != 0) return true;
                string name = rel[RemoteNameStart(rel)..];
                if (pair.Data == null || pair.Meta == null)
                {
                    Add(new(pair.Data ?? pair.Meta!, name, false, "캐시 상태 미확인"));
                    continue;
                }
                var path = pair.Data;
                try
                {
                    // A repeated Dirty or range field can hide pending or incomplete bytes.
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(pair.Meta),
                        new JsonDocumentOptions { AllowDuplicateProperties = false });
                    var root = doc.RootElement;
                    CheckMetadataNames(root, range: false);
                    bool dirty = root.GetProperty("Dirty").GetBoolean();
                    // A partial, locked or malformed dirty file still contributes exactly one hold.
                    if (dirty && pending == null)
                    {
                        count++;
                        continue;
                    }
                    long size = root.GetProperty("Size").GetInt64();
                    var info = new FileInfo(path);
                    bool clean = !dirty && info.Exists;
                    long? length = info.Exists ? info.Length : null;
                    bool covered = CoversFile(root.GetProperty("Rs"), size, length, clean);
                    if (clean && (!rel.StartsWith("stage", StringComparison.OrdinalIgnoreCase) || !staged.ContainsKey(name))) continue;
                    bool full = length == size && covered;
                    if (clean)
                    {
                        if (!full) continue;
                        using var cache = File.OpenRead(path);
                        using var saved = File.OpenRead(staged[name]);
                        // The last readable pair contributes one item whether it matches or not.
                        // Count it in the remaining staged files without reading both bodies.
                        if (cache.Length != saved.Length || lastStage?.GetValueOrDefault(name) == rel) continue;
                        var digest = RecoveryItem.ReviewHash(saved, cancellation);
                        if (RecoveryItem.ReviewHash(cache, cancellation).SequenceEqual(digest))
                        {
                            Add(new(staged[name], name, true, "PC 저장 완료 · 서버 미전송") { InspectedHash = digest });
                            staged.Remove(name);
                        }
                        continue;
                    }
                    using var source = full ? File.OpenRead(path) : null;
                    full = source?.Length == size;
                    Add(new(path, name, full, full ? "미전송 · 서버 기준 내용 미확인" : "부분 캐시 · 전체 내용 미확인")
                    {
                        InspectedHash = full && pending != null ? RecoveryItem.ReviewHash(source!, cancellation) : null
                    });
                }
                catch (Exception e) when (e is JsonException or IOException or KeyNotFoundException or InvalidOperationException
                    or FormatException or UnauthorizedAccessException)
                {
                    Add(new(path, name, false, "캐시 상태 미확인"));
                }
            }
            foreach (var (name, file) in staged)
                Add(new(file, name, false, "PC 저장본 · 전체 내용 미확인"));
            return firstOnly && count != 0;
        }
    }
}
