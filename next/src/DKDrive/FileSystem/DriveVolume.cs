#nullable disable
using Fsp;
using Microsoft.Win32.SafeHandles;
using Info = Fsp.Interop.FileInfo;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using DKDrive;

// Server publication is an opt-in responsibility of the development host.
class DriveVolume(string stage, string prefix, string history, Receipts receipts,
    Func<string, Entry[]> list, Func<string, long, Downloaded> fetch, Action<string> mkdir, Action invalidate,
    long lifetimeMs, long historyLimit, bool readOnly = false) : FileSystemBase
{
    protected sealed record AttributesOnly(long Size);

    enum SaveState { Clean, Dirty, Unconfirmed }

    sealed class Node(string name, bool directory)
    {
        public string Name = name;
        public bool Directory = directory;
        public ulong LastWrite;
        public SaveState Save;
        public bool WriteFailed;
        public bool Dirty => Save == SaveState.Dirty;
        public long FlushedLength;
        public void Changed(FileStream writer)
        {
            Writers[writer] = true;
            Save = SaveState.Dirty;
            LastWrite = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        }
        public string Seed;
        public string Preview;
        public SftpEditBase EditBase;
        public long OpenGeneration;
        // A rejected overwrite may close without Cleanup. Track which handles
        // actually changed bytes so an idle handle cannot cancel another save.
        Dictionary<FileStream, bool> writers;
        public Dictionary<FileStream, bool> Writers => writers ??= [];
        // Positive only while this node has been opened exclusively for metadata.
        public int AttributeHandles;
        public bool Linked = true;
    }
    readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    // Share the listing's keys with change detection until the first local
    // edit. Never mutate the previous server snapshot to update membership.
    readonly Dictionary<string, ICollection<string>> childrenByFolder = new(StringComparer.OrdinalIgnoreCase);
    protected HashSet<string> EditableChildren(string dir)
    {
        childrenByFolder.TryGetValue(dir, out var names);
        if (names is HashSet<string> editable) return editable;
        var copy = new HashSet<string>(names ?? [], StringComparer.OrdinalIgnoreCase);
        childrenByFolder[dir] = copy;
        return copy;
    }
    readonly HashSet<string> loaded = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Entry[]> listings = new(StringComparer.OrdinalIgnoreCase);
    public int ListingBuilds { get; private set; }
    sealed class Cursor(Entry[] items, int start)
    {
        public readonly Entry[] Items = items;
        public int Index = start;
    }
    readonly Dictionary<string, Node> nodes = new(StringComparer.OrdinalIgnoreCase);
    internal int NodeCount => nodes.Count;
    readonly Dictionary<string, Downloaded> reads = new(StringComparer.OrdinalIgnoreCase);
    readonly string cacheRoot = Parent(stage);
    readonly string readsRoot = Path.Combine(Parent(stage), "reads");
    // Retain immutable remote bytes for this listing generation only. Open
    // descriptors keep their own reference across a refresh or replacement.
    readonly Dictionary<string, byte[]> small = new(StringComparer.OrdinalIgnoreCase);
    int retained;
    int reservedBytes;
    int reservedFiles;
    public int MemoryHits { get; private set; }
    void ForgetSmall(string name)
    {
        if (small.Remove(name, out var data)) retained -= data.Length;
    }
    // Evicting a cache file does not end an editor session. Keep evidence of
    // which bytes were read. An ambiguous version must never permit publication.
    // Unlike the Windows listing, this tree survives an offline refresh and
    // distinguishes server spellings. Only branches with evidence are kept.
    sealed class OriginFolder
    {
        public readonly Dictionary<string, string> Files = new(StringComparer.Ordinal);
        public HashSet<string> Children;
    }
    readonly Dictionary<string, OriginFolder> origins = new(StringComparer.Ordinal);
    internal int OriginCount { get; private set; }
    internal int OriginFolderCount => origins.Count;

    OriginFolder OriginParent(string name)
    {
        origins.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(
            Path.GetDirectoryName(name.AsSpan()), out var folder);
        return folder;
    }

    void AddOrigin(string name, string hash)
    {
        var folder = OriginParent(name);
        if (folder == null)
        {
            string dir = Parent(name);
            origins.Add(dir, folder = new());
            while (dir.Length != 0)
            {
                string parent = Parent(dir);
                bool exists = origins.TryGetValue(parent, out var ancestor);
                if (!exists) origins.Add(parent, ancestor = new());
                (ancestor.Children ??= new(StringComparer.Ordinal)).Add(dir);
                if (exists) break;
                dir = parent;
            }
        }
        folder.Files.Add(name, hash);
        OriginCount++;
    }

    void RemoveOrigin(string name)
    {
        var folder = OriginParent(name);
        if (folder == null || !folder.Files.Remove(name)) return;
        OriginCount--;
        while (folder.Files.Count == 0 && folder.Children is not { Count: > 0 })
        {
            name = Parent(name);
            origins.Remove(name);
            if (name.Length == 0) break;
            folder = OriginParent(name);
            folder.Children.Remove(name);
        }
    }

    // A session-local Bloom filter for paths whose original is no longer
    // trustworthy. A collision can only withhold a baseline, never grant one.
    // No bits are cleared until unmount, even when a file name is reused.
    const int AmbiguousBits = 1 << 20;
    System.Collections.BitArray ambiguous;

    bool AmbiguousOrigin(string name, bool mark)
    {
        if (ambiguous == null && !mark) return false;
        ambiguous ??= new System.Collections.BitArray(AmbiguousBits);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(MemoryMarshal.AsBytes(name.AsSpan()), digest);
        foreach (uint value in MemoryMarshal.Cast<byte, uint>(digest))
        {
            int index = (int)(value & (AmbiguousBits - 1));
            if (mark) ambiguous[index] = true;
            else if (!ambiguous[index]) return false;
        }
        return true;
    }

    void InvalidateOrigin(string name)
    {
        AmbiguousOrigin(name, mark: true);
        RemoveOrigin(name);
    }
    public int MetadataRequests { get; private set; }
    public Func<string, long, byte[]> FetchSmall { get; init; }
    protected virtual bool CanReadSmall => FetchSmall != null;
    protected virtual byte[] ReadSmall(string name, long size, long generation) => FetchSmall(name, size);
    protected virtual bool DiskReadActive => false;
    internal Func<long> AvailableSpace { get; init; } = () => new DriveInfo(Path.GetPathRoot(stage)).AvailableFreeSpace;
    internal Func<long> HistorySpace { get; init; } = () => new DriveInfo(Path.GetPathRoot(history)).AvailableFreeSpace;
#if DK_DEVELOPMENT
    internal Action BeforeHistoryFlush { get; init; }
#endif
    // Only the development mount has a shared disk budget. Keep pending edits
    // outside it so reducing the limit never makes recovery inaccessible.
    internal long CacheLimit { get; init; } = long.MaxValue;
    protected long DownloadingBytes { get; set; }
    long temporary;
    sealed class Allocation(long bytes)
    {
        public readonly long Bytes = bytes;
        public int Handles;
        public long LastAttempt;
        public bool Deleted;
        public FileId? ReadId;
        public string ReadHash;
        public bool RetryDelete;
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly record struct FileId(ulong Volume, ulong Low, ulong High);

    [DllImport("kernel32.dll")]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileId id, uint size);
    [DllImport("kernel32.dll")]
    static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref int info, uint size);

    static FileId? Identity(SafeFileHandle handle)
    {
        const int FileIdInfo = 18;
        return GetFileInformationByHandleEx(handle, FileIdInfo, out var id, (uint)Marshal.SizeOf<FileId>())
            && (id.Low != 0 || id.High != 0) ? id : null;
    }

    enum Removal { Retry, Keep, Removed }
#if DK_DEVELOPMENT
    internal Action<string> BeforeRemoveRead { get; init; }
#endif
    long reclaimPass;
    protected void BeginReclaim() => reclaimPass++;

    bool RemoveRead(string path, Allocation copy, bool outsideGate = false)
    {
        bool retry = copy.RetryDelete;
        copy.LastAttempt = reclaimPass;
        copy.RetryDelete = false; // Hide an in-flight retry from competing quota checks.
        var result = RemoveFile(path, copy.ReadId, copy.ReadHash, retry, outsideGate);
        copy.RetryDelete = result == Removal.Retry;
        return result == Removal.Removed;
    }

    // Only delete through the verified handle, never through a path that
    // could have been reused. Even before the first cleanup the bytes may change.
    Removal RemoveFile(string path, FileId? id, string hash, bool retry, bool outsideGate)
    {
#if DK_DEVELOPMENT
        BeforeRemoveRead?.Invoke(path);
#endif
        try
        {
            RecoveryItem.CheckWorkPath(cacheRoot, path);
            using var file = new FileInfo(path).Create(FileMode.Open,
                FileSystemRights.Read | FileSystemRights.Delete, retry ? FileShare.None : FileShare.Read,
                1, FileOptions.SequentialScan, null);
            if (id == null || Identity(file.SafeFileHandle) != id ||
                !(outsideGate ? VerifyRetired(file, hash) : MatchesRead(file, hash))) return Removal.Keep;
            const int FileDispositionInfo = 4;
            int delete = 1;
            if (SetFileInformationByHandle(file.SafeFileHandle, FileDispositionInfo, ref delete, sizeof(int)))
                return Removal.Removed;
        }
        catch (FileNotFoundException) { return Removal.Removed; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return Removal.Retry;
    }

    protected const int MinBatch = 32;
    const int MaxBatch = 128;

    // Only detached reads are eligible. Workers never touch volume tables.
    protected void RetireBatch(Queue<string> pending, Action<Action> run)
    {
        int count = Math.Min(MaxBatch, pending.Count);
        var jobs = new (string Path, Allocation Copy, bool Retry, Removal Result)[count];
        int usedJobs = 0;
        for (int i = 0; i < count; i++)
        {
            string path = pending.Dequeue();
            if (!allocations.TryGetValue(path, out var copy) || copy.ReadHash == null)
            {
                if (CacheLimit == long.MaxValue) Retire(path);
                continue;
            }
            jobs[usedJobs++] = (path, copy, copy.RetryDelete, Removal.Retry);
            copy.LastAttempt = reclaimPass;
            copy.RetryDelete = false;
        }
        if (usedJobs == 0) return;
        try
        {
            run(() => Parallel.For(0, usedJobs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
            {
                ref var job = ref jobs[i];
                // Identity and hash are fixed when the allocation is tracked.
                job.Result = RemoveFile(job.Path, job.Copy.ReadId, job.Copy.ReadHash, job.Retry, false);
            }));
        }
        finally
        {
            // A reader may have closed while the gate was released.
            for (int i = 0; i < usedJobs; i++)
            {
                var (path, copy, _, result) = jobs[i];
                if (allocations.GetValueOrDefault(path) != copy) continue;
                copy.RetryDelete = result == Removal.Retry;
                if (result != Removal.Removed) continue;
                copy.Deleted = true;
                if (copy.Handles == 0) ForgetCopy(path);
            }
        }
    }

    void RetryRetiredReads(long budget = -1, bool skipAttempted = false)
    {
        foreach (var (path, copy) in allocations)
        {
            if (temporary <= budget) break;
            if (skipAttempted && copy.LastAttempt == reclaimPass) continue;
            if (copy.RetryDelete && copy.Handles == 0 && RemoveRead(path, copy)) ForgetCopy(path);
        }
    }
    readonly Dictionary<string, Allocation> allocations = new(StringComparer.OrdinalIgnoreCase);
    internal void CountExistingCopies(string readsFolder, string previewFolder)
    {
        temporary = checked(HistoryBytes(new DirectoryInfo(readsFolder)) +
            HistoryBytes(new DirectoryInfo(previewFolder)));
    }
    FileStream Track(string path, long size, string readHash = null, bool openRead = false)
    {
        if (CacheLimit == long.MaxValue) return null;
        long bytes = Charge(size);
        var copy = new Allocation(bytes);
        allocations.Add(path, copy);
        temporary = checked(temporary + bytes);
        if (readHash != null && Path.GetDirectoryName(path.AsSpan()).SequenceEqual(readsRoot))
        {
            copy.ReadHash = readHash;
            if (openRead)
            {
                FileStream file = null;
                try
                {
                    // Keep the identified handle through the first verification.
                    file = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Delete, 1, FileOptions.None);
                    copy.ReadId = Identity(file.SafeFileHandle);
                    return file;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    file?.Dispose();
                    // A writer can deny the read. Capture identity for cleanup
                    // with the original sharing mode, never for serving bytes.
                    BindIdentity();
                    Retire(path);
                    if (e is UnauthorizedAccessException) throw new IOException("Read cache unavailable", e);
                    throw;
                }
            }
            BindIdentity();
        }
        return null;

        void BindIdentity()
        {
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                copy.ReadId = Identity(handle);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
    void ForgetCopy(string path)
    {
        if (allocations.Remove(path, out var allocation)) temporary -= allocation.Bytes;
    }
    // Build once on pressure, not once per replacement. A listing refresh
    // can run while a detached copy is being hashed and invalidate this queue.
    const long LargeRead = 1024 * 1024;
    // Only charged sizes that still have candidates are searchable. Identical
    // sizes share a FIFO. Held copies rejoin on the next download attempt.
    internal sealed class Candidates<T>
    {
        // Store a singleton inline. A second copy of the same size promotes
        // it to a FIFO. Only non-exact requests need the sorted index.
        struct Group
        {
            public T Single;
            public Queue<T> Many;
            public readonly int Count => Many?.Count ?? 1;
        }
        readonly Dictionary<long, Group> groups = new();
        SortedSet<long> sizes;
        List<(T Item, long Bytes)> held;
        public int Count { get; private set; }

        public void Add(T item, long bytes)
        {
            ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(groups, bytes, out bool exists);
            if (!exists)
            {
                group.Single = item;
                sizes?.Add(bytes);
            }
            else
            {
                if (group.Many == null)
                {
                    group.Many = new(4);
                    group.Many.Enqueue(group.Single);
                    group.Single = default;
                }
                group.Many.Enqueue(item);
            }
            Count++;
        }

        public void Hold(T item, long bytes) => (held ??= new()).Add((item, bytes));

        public void RestoreHeld()
        {
            if (held == null) return;
            foreach (var (item, bytes) in held) Add(item, bytes);
            held = null;
        }

        long Select(long deficit)
        {
            sizes ??= new(groups.Keys);
            if (sizes.Count == 1) return sizes.Min;
            if (sizes.Min > deficit) return sizes.Min;
            if (sizes.Max < deficit) return sizes.Max;
            var smaller = sizes.GetViewBetween(0, deficit);
            long below = smaller.Max;
            long above = sizes.GetViewBetween(deficit, long.MaxValue).Min;
            long rest = deficit - below;
            if (groups.TryGetValue(rest, out var peers) && (rest != below || peers.Count >= 2)) return below;
            // A single slightly larger copy can avoid deleting two near peers.
            // Across wider gaps keep combining smaller large files first.
            if (deficit >= LargeRead && below < LargeRead) return above;
            int shift = System.Numerics.BitOperations.Log2((ulong)deficit) - 2;
            if ((above >> shift) == (deficit >> shift)) return above;

            // Don't spend smaller copies if we would still have to evict the
            // larger one. Limit the search while holding the volume gate.
            long left = deficit;
            int sizesLeft = 32;
            foreach (long bytes in smaller.Reverse())
            {
                int count = groups[bytes].Count;
                if (count > (left - 1) / bytes) return below;
                left -= bytes * count;
                if (--sizesLeft == 0) break;
            }
            return above;
        }

        public T Take(long deficit)
        {
            long bytes = deficit;
            if (!groups.TryGetValue(bytes, out var group))
            {
                bytes = Select(deficit);
                group = groups[bytes];
            }
            var queue = group.Many;
            var item = queue == null ? group.Single : queue.Dequeue();
            Count--;
            if (queue == null || queue.Count == 0)
            {
                groups.Remove(bytes);
                sizes?.Remove(bytes);
                if (groups.Capacity >= 4096 && groups.Count <= groups.Capacity / 4) groups.TrimExcess();
            }
            else if (queue.Capacity >= 4096 && queue.Count <= queue.Capacity / 4) queue.TrimExcess();
            return item;
        }
    }

    Candidates<KeyValuePair<string, Downloaded>> expired;

    Candidates<KeyValuePair<string, Downloaded>> FindExpired()
    {
        var result = new Candidates<KeyValuePair<string, Downloaded>>();
        foreach (var item in reads)
        {
            if (ListedParent(item.Key) || !allocations.TryGetValue(item.Value.Path, out var copy)) continue;
            result.Add(item, copy.Bytes);
        }
        return result;
    }
    bool ListedParent(string name) =>
        loaded.GetAlternateLookup<ReadOnlySpan<char>>().Contains(Path.GetDirectoryName(name.AsSpan()));

    protected void TrimReadTables()
    {
        TrimSparse(reads);
        TrimSparse(allocations);
        if (reads.Count == 0 || expired?.Count / 2 > reads.Count) expired = null;
    }

    // Called only at a restartable download boundary. Never yield inside
    // Fits, which also runs in the middle of edits and directory traversal.
    protected void ReclaimForDownload(long size, int copies, Func<bool> currentRequest, Action<Action> run)
    {
        if (size < 0 || size > long.MaxValue - 4095) return;
        long charge = Charge(size);
        bool Needed() => charge <= (CacheLimit - used) / copies &&
            temporary > CacheLimit - used - charge * copies;
        if (!Needed()) return;
        var candidates = expired ??= FindExpired();
        candidates.RestoreHeld();
        Queue<string> batch = null;
        while (candidates.Count > 0 && Needed() && expired == candidates && currentRequest())
        {
            long deficit = temporary - (CacheLimit - used - charge * copies);
            bool group = candidates.Count > 1 && deficit >= MinBatch * 4096L;
            while (candidates.Count > 0 && deficit > 0)
            {
                var item = candidates.Take(deficit);
                var (name, copy) = item;
                if (ListedParent(name) || local.Contains(name) ||
                    !ReferenceEquals(reads.GetValueOrDefault(name), copy) ||
                    !allocations.TryGetValue(copy.Path, out var allocation)) continue;
                if (allocation.Handles != 0)
                {
                    candidates.Hold(item, allocation.Bytes);
                    continue;
                }
                reads.Remove(name);
                if (!group || allocation.ReadHash == null || (batch is not { Count: > 0 } && allocation.Bytes >= deficit))
                {
                    Retire(copy.Path, outsideGate: true);
                    break;
                }
                (batch ??= new()).Enqueue(copy.Path);
                deficit -= allocation.Bytes;
                if (batch.Count == MaxBatch) break;
            }
            if (batch is { Count: > 0 }) RetireBatch(batch, run);
        }
        if (expired != candidates || !Needed() || !currentRequest()) return;
        var pending = new Candidates<KeyValuePair<string, Allocation>>();
        foreach (var pair in allocations)
            if (pair.Value.RetryDelete && pair.Value.LastAttempt != reclaimPass) pending.Add(pair, pair.Value.Bytes);
        while (pending.Count > 0 && expired == candidates && Needed() && currentRequest())
        {
            long deficit = temporary - (CacheLimit - used - charge * copies);
            while (pending.Count > 0 && deficit > 0)
            {
                var (path, copy) = pending.Take(deficit);
                if (copy.Handles != 0 || !copy.RetryDelete || copy.LastAttempt == reclaimPass ||
                    allocations.GetValueOrDefault(path) != copy) continue;
                if (copy.Bytes >= deficit && batch is not { Count: > 0 })
                {
                    Retire(path, outsideGate: true);
                    break;
                }
                (batch ??= new()).Enqueue(path);
                deficit -= copy.Bytes;
                if (batch.Count == MaxBatch) break;
            }
            if (batch is { Count: > 0 }) RetireBatch(batch, run);
        }
    }

    bool Fits(long bytes, int copies = 1, bool retriesChecked = false)
    {
        long left = CacheLimit - used;
        if (DownloadingBytes > left || bytes > (left - DownloadingBytes) / copies) return false;
        long budget = left - DownloadingBytes - bytes * copies;
        // A detached copy's last handle may have closed while another file
        // was being verified outside the gate. Skip only actual attempts.
        if (temporary > budget) RetryRetiredReads(budget, skipAttempted: retriesChecked);
        if (temporary <= budget) return true;

        // A refresh invalidates every listing, but a removed folder may never
        // be listed again. Reclaim only this session's unused read copies.
        foreach (var (name, copy) in reads)
        {
            string path = copy.Path;
            if (ListedParent(name) || local.Contains(name) ||
                !allocations.TryGetValue(path, out var allocation) || allocation.Handles != 0) continue;
            Retire(path);
            // Never route a locked copy back through path-only deletion.
            reads.Remove(name);
            if (temporary <= budget) return true;
        }
        return false;
    }
    internal enum SpaceIssue { None, Cache, Disk }
    enum Request { Read, Preview, Backup }
    internal volatile SpaceIssue LastSpaceIssue;
    string refusedName;
    Request refusedRequest;
    sealed class CacheFull() : IOException("캐시 한도를 초과합니다.", unchecked((int)0x80070070));
    int Refuse(string name, Request request, SpaceIssue reason)
    {
        refusedName = name;
        refusedRequest = request;
        LastSpaceIssue = reason;
        return STATUS_DISK_FULL;
    }
    void Accepted(string name, Request request)
    {
        if (refusedName != null && refusedRequest == request &&
            StringComparer.OrdinalIgnoreCase.Equals(refusedName, name))
        {
            refusedName = null;
            LastSpaceIssue = SpaceIssue.None;
        }
    }
    protected void RequireSpace(long size, int copies = 1, bool retriesChecked = false)
    {
        if (size < 0 || size > long.MaxValue - 4095 || Charge(size) > AvailableSpace() / copies)
            throw new IOException("PC 저장 공간이 부족합니다.", unchecked((int)0x80070070));
        if (!Fits(Charge(size), copies, retriesChecked)) throw new CacheFull();
    }

    protected virtual Downloaded ReadDisk(string name, long size, int copies, Func<bool> needed)
    {
        RequireSpace(size, copies);
        return fetch(name, size);
    }
    public volatile bool Failed;
    protected virtual void Staged() { }
    protected virtual void Saved(object node, string name, byte[] digest, bool eligible) { }
    protected void RetireReceipt(string name) => receipts.BeginEdit(name);

    protected static void MarkFailedWrite(object handle)
    {
        if (handle is Node node) node.WriteFailed = true;
    }

    protected string ServerSource(object handle, string raw, out string digest)
    {
        digest = null;
        if (Offline || handle is not Node { Linked: true, Directory: false, Writers.Count: 0 } node ||
            local.Contains(node.Name) || !StringComparer.OrdinalIgnoreCase.Equals(raw, @"\" + node.Name))
            return null;
        digest = OriginParent(node.Name)?.Files.GetValueOrDefault(node.Name);
        return digest == null ? null : node.Name;
    }

    protected virtual bool FolderOpen(object node) => false;
    protected static ulong FolderStamp(object handle) => ((Node)handle).LastWrite;
    protected static bool IsFolder(object handle) => handle is Node { Directory: true };
    protected string FolderSource(object handle, string raw) =>
        handle is Node { Directory: true, Linked: true } node && node.Name.Length != 0 &&
        StringComparer.OrdinalIgnoreCase.Equals(raw, @"\" + node.Name) &&
        remote.Contains(node.Name) && nodes.GetValueOrDefault(node.Name) == node ? node.Name : null;

    protected string FolderDestination(string raw) => Resolve(raw);
    protected bool FolderEmpty(string name) => LoadDirectory(name) && !Offline &&
        (!childrenByFolder.TryGetValue(name, out var children) || children.Count == 0);

    protected bool PendingBelow(string name) => local.Any(path =>
        path.Equals(name, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(name + "\\", StringComparison.OrdinalIgnoreCase));

    protected void ForgetFolder(string name)
    {
        CheckOrigins(name, []);
        ForgetDescendants(name);
        remote.Remove(name);
        RemovedDescendant(name);
        Published(name);
    }

    protected bool Occupied(string name) => entries.ContainsKey(name) || local.Contains(name);

    protected void Published(string name)
    {
        bool staged = local.Remove(name);
        localOnly.Remove(name);
        RemoveOrigin(name);
        ForgetEntry(name);
        EditableChildren(Parent(name)).Remove(name);
        listings.Remove(Parent(name));
        RequestRefresh();
        if (!staged) return;
        // This mount starts with an empty stage. An empty scaffolding directory
        // left behind after archiving a nested edit would count as a pending mkdir.
        for (string dir = Parent(name); dir.Length != 0; dir = Parent(dir))
        {
            string path = Receipts.Child(stage, dir);
            if (Directory.EnumerateFileSystemEntries(path).Any()) break;
            Directory.Delete(path, recursive: false);
        }
    }

    internal void RestoreLocal(IEnumerable<RecoveryItem> items)
    {
        foreach (var item in items)
        {
            string name = item.Name;
            using var file = item.OpenSource();
            if (!entries.TryAdd(name, new Entry(name, false, file.Length, (ulong)File.GetLastWriteTimeUtc(file.SafeFileHandle).ToFileTimeUtc()))) throw new RecoveryChanged();
            EditableChildren(Parent(name)).Add(name);
            AddOrigin(name, item.Receipt.Baseline);
            if (item.Receipt.EditBase != null) GetNode(name).EditBase = item.Receipt.EditBase;
            local.Add(name);
            for (var dir = Parent(name); dir.Length != 0; dir = Parent(dir))
            {
                if (entries.TryGetValue(dir, out var existing) && (!existing.Directory || existing.Name != dir))
                    throw new RecoveryChanged();
                if (entries.TryAdd(dir, new Entry(dir, true, 0))) EditableChildren(Parent(dir)).Add(dir);
            }
        }
        Staged();
    }
    internal void LoadRoot()
    {
        Load("");
        if (Offline) throw new IOException("SFTP 폴더를 읽지 못했습니다.");
    }
    // Called only after the dispatcher stops. Staged edits and history stay intact.
    internal virtual void ReleaseReads() => ReleaseReads(null);

    protected void ReleaseReads(Queue<string> pending)
    {
        RetryRetiredReads();
        foreach (var file in reads.Values)
        {
            if (pending == null) Retire(file.Path);
            else
            {
                pending.Enqueue(file.Path);
                if (pending.Count >= MaxBatch) RetireBatch(pending, static work => work());
            }
        }
        reads.Clear();
        if (pending == null) return;
        while (pending.Count >= MinBatch) RetireBatch(pending, static work => work());
        while (pending.TryDequeue(out var path)) Retire(path);
    }

    string Disk(string name) => Receipts.Child(stage, name);
    static string Parent(string name) => Path.GetDirectoryName(name) ?? "";
    static readonly byte[] sd = Descriptor();
    static byte[] Descriptor()
    {
        var sid = WindowsIdentity.GetCurrent().User.Value;
        var acl = new RawSecurityDescriptor($"O:{sid}G:{sid}D:P(A;;FA;;;{sid})(A;;FA;;;SY)");
        byte[] data = new byte[acl.BinaryLength];
        acl.GetBinaryForm(data, 0);
        return data;
    }

    // The development host serializes map access with the volume gate. A new
    // generation leaves any directory enumeration in progress on its snapshot.
    long requested;
    long current;
    long generationId;
    long nextCheck = Environment.TickCount64 + lifetimeMs;
    protected long ListingDeadline => nextCheck;
    readonly HashSet<string> local = new(StringComparer.OrdinalIgnoreCase);
    // Only new names with no known server counterpart can disappear from
    // the directory immediately after a PC move. Restored names are unknown.
    readonly HashSet<string> localOnly = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> remote = new(StringComparer.OrdinalIgnoreCase) { "" };
    public void RequestRefresh() => Interlocked.Increment(ref requested);
    protected bool ReadCurrent(long generation) =>
        generation == generationId && current == Interlocked.Read(ref requested);
    public bool Offline { get; private set; }
    protected static bool ReadFailed(Exception e) => e is IOException or HttpRequestException or OperationCanceledException
        or System.Xml.XmlException or System.Text.Json.JsonException;

    void CheckRefresh()
    {
        long generation = Interlocked.Read(ref requested);
        // Overlapping downloads must not expire one another's listings.
        // Explicit refresh and connection changes always take precedence.
        if (current == generation && (reservedFiles != 0 || DiskReadActive || Environment.TickCount64 < nextCheck)) return;
        try
        {
            invalidate();
            Offline = false;
        }
        catch (Exception e) when (ReadFailed(e)) { Offline = true; }
        small.Clear();
        retained = 0;
        listings.Clear();
        current = generation;
        generationId++;
        expired = null;
        loaded.Clear();
        nextCheck = Environment.TickCount64 + lifetimeMs;
    }

    protected virtual void Listed(string dir, Dictionary<string, Entry> batch, HashSet<string> localNames) { }
    protected virtual void RemovedDescendant(string name) { }

    // Dictionary.Remove keeps the old buckets. Reclaim a large, mostly
    // empty table after a confirmed listing, without dropping live records.
    protected static void TrimSparse<T>(Dictionary<string, T> table)
    {
        if (table.Capacity >= 4096 && table.Count <= table.Capacity / 4) table.TrimExcess();
    }

    void ForgetEntry(string name)
    {
        entries.Remove(name);
        ForgetSmall(name);
        if (reads.Remove(name, out var cached)) RetireListingRead(cached.Path);
        if (nodes.Remove(name, out var node)) node.Linked = false;
    }

    // A missing folder will never be listed again. The caller excludes every
    // ancestor of a local edit. Keep open handles and original hash evidence.
    void ForgetDescendants(string folder)
    {
        if (!childrenByFolder.ContainsKey(folder)) return;
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.TryPop(out string dir))
        {
            loaded.Remove(dir);
            listings.Remove(dir);
            if (!childrenByFolder.Remove(dir, out var children)) continue;
            foreach (string name in children)
            {
                if (remote.Remove(name) || childrenByFolder.ContainsKey(name)) pending.Push(name);
                ForgetEntry(name);
                // A failed listing retires cached bytes but proves no deletion.
                // Keep the last confirmed change-detection evidence for resume.
                if (!Offline) RemovedDescendant(name);
            }
        }
    }

    void CheckOrigins(string dir, Dictionary<string, Entry> batch)
    {
        if (!origins.TryGetValue(dir, out var folder)) return;
        bool Present(string name, bool directory) =>
            batch.TryGetValue(name, out var entry) && entry.Name == name && entry.Directory == directory;

        // Defer pruning until traversal ends. A missing ancestor can contain
        // both a protected local edit and invalid remote siblings.
        List<string> missing = null;
        foreach (var (name, hash) in folder.Files)
        {
            if (hash != null && !Present(name, false) && !local.Contains(name)) (missing ??= []).Add(name);
        }
        Stack<string> pending = null;
        if (folder.Children != null)
            foreach (string child in folder.Children)
                if (!Present(child, true)) (pending ??= new()).Push(child);
        while (pending != null && pending.TryPop(out string path))
        {
            var branch = origins[path];
            foreach (var (name, hash) in branch.Files)
                if (hash != null && !local.Contains(name)) (missing ??= []).Add(name);
            if (branch.Children != null)
                foreach (string child in branch.Children) pending.Push(child);
        }
        if (missing == null) return;
        foreach (string name in missing) InvalidateOrigin(name);
        TrimSparse(folder.Files);
        if (folder.Children is { Capacity: >= 4096 } children && children.Count <= children.Capacity / 4)
            children.TrimExcess();
    }

    protected long ListingGeneration => generationId;
    protected void BeginWatch()
    {
        // One expiry check for this poll only. Ordinary callbacks still use
        // their own lifetime, including zero, and may supersede this poll.
        CheckRefresh();
    }

    // The handle's saved spelling may be obsolete. Revalidate the complete
    // ancestry before each request and again after releasing the volume gate.
    protected string PendingWatch(string path)
    {
        if (!loaded.Contains("")) return "";
        if (path == @"\") return null;
        var relative = path.AsSpan(1);
        var names = entries.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var part in relative.Split('\\'))
        {
            if (!names.TryGetValue(relative[..part.End], out var entry) || !entry.Directory) return null;
            if (loaded.Contains(entry.Name)) continue;
            if (remote.Contains(entry.Name)) return entry.Name;
            Load(entry.Name); // Only local edits remain under this parent.
        }
        return null;
    }

    protected Entry[] FetchWatch(string dir) => list(dir);
    protected void ApplyWatch(string dir, Entry[] listing) => Load(dir, listing);

    protected void ListingFailed()
    {
        Offline = true;
        expired = null;
        loaded.Clear();
    }

    void Load(string dir, Entry[] received = null)
    {
        if (loaded.Contains(dir)) return;
        var batch = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        if (!Offline && remote.Contains(dir))
        {
            Entry[] listing;
            try { listing = received ?? list(dir); }
            catch (Exception e) when (ReadFailed(e))
            {
                ListingFailed();
                listing = [];
            }
            batch.EnsureCapacity(listing.Length);
            foreach (var item in listing)
            {
                string leaf = item.Name;
                if (MountPlan.AmbiguousWindowsName(leaf) || dir.Length == 0 && !leaf.StartsWith(prefix, StringComparison.Ordinal))
                    throw new IOException("Invalid remote name");
                string name = dir.Length == 0 ? leaf : Path.Combine(dir, leaf);
                // Share unchanged, immutable metadata with open cursors and
                // observations. File bytes still expire with this generation.
                var entry = entries.TryGetValue(name, out var prior) && prior.Name == name &&
                    prior.Directory == item.Directory && prior.Size == item.Size && prior.LastWrite == item.LastWrite
                    ? prior : dir.Length == 0 ? item : item with { Name = name };
                if (!batch.TryAdd(entry.Name, entry)) throw new IOException("Ambiguous names");
            }
        }

        // Check the server listing before local edits mask missing ancestors.
        // Existing edits keep their own baseline. An unedited path that went
        // away must not lend its old hash to a new file with the same name.
        if (!Offline && remote.Contains(dir)) CheckOrigins(dir, batch);

        // Retain the entire path to a pending file, even when another client
        // removed the parent or replaced it with a file. Never publish here.
        var folders = batch.Values.Where(x => x.Directory).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int start = dir.Length == 0 ? 0 : dir.Length + 1;
        var paths = entries.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (string path in local)
        {
            if (path.Length <= start || !path.StartsWith(dir, StringComparison.Ordinal) ||
                (start != 0 && path[start - 1] != '\\')) continue;
            int end = path.IndexOf('\\', start);
            var existing = paths[path.AsSpan(0, end < 0 ? path.Length : end)];
            string child = existing.Name;
            if (!keep.Add(child)) continue;
            if (batch.TryGetValue(child, out var arrival))
            {
                localOnly.Remove(child);
                if (arrival.Name != child) folders.Remove(child);
            }
            batch[child] = existing;
        }

        // A disconnected session exposes only the local overlay. On the next
        // refresh the server hierarchy is discovered again from the root.
        if (childrenByFolder.TryGetValue(dir, out var children))
        {
            foreach (string old in children)
            {
                remote.Remove(old);
                if (keep.Contains(old)) continue;
                // An offline listing also drops the parent membership. Its cached
                // descendants would otherwise be unreachable after reconnection.
                // Case-only replacement can point at a different SFTP subtree.
                if (!folders.Contains(old) || batch[old].Name != old) ForgetDescendants(old);
                // A zero-duration listing may refresh between Open and Rename or
                // CanDelete. Keep only handles to an unchanged directory entry.
                else if (nodes.TryGetValue(old, out var held) && held.Directory &&
                    entries[old] == batch[old] && FolderOpen(held)) continue;
                ForgetEntry(old);
            }
        }
        childrenByFolder[dir] = batch.Keys;
        foreach (var child in batch.Values) entries[child.Name] = child;
        if (!Offline && remote.Contains(dir))
        {
            TrimSparse(entries);
            TrimSparse(origins);
            TrimSparse(nodes);
            TrimSparse(childrenByFolder);
            Listed(dir, batch, keep);
        }
        remote.UnionWith(folders);
        listings.Remove(dir);
        loaded.Add(dir);
        MetadataRequests++;
    }

    protected virtual void RetireListingRead(string path) => Retire(path);
    protected virtual bool VerifyRetired(FileStream file, string expected) => MatchesRead(file, expected);

    protected void Retire(string path, bool outsideGate = false)
    {
        // Each fetch owns a unique read-only cache file. Open handles allow
        // delete sharing, and continue reading their original version.
        try
        {
            allocations.TryGetValue(path, out var allocation);
            if (allocation?.ReadHash != null)
            {
                if (!RemoveRead(path, allocation, outsideGate)) return;
                if (allocations.GetValueOrDefault(path) != allocation) return;
            }
            else File.Delete(path);
            if (allocation != null)
            {
                allocation.Deleted = true;
                if (allocation.Handles == 0) ForgetCopy(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    string Resolve(string raw)
    {
        if (raw == @"\") return "";
        if (!raw.StartsWith(@"\" + prefix, StringComparison.OrdinalIgnoreCase)) return null;
        CheckRefresh();
        // Reuse only validated names whose complete ancestry is still loaded.
        // Old entries survive a refresh until their own parent is enumerated.
        var paths = entries.GetAlternateLookup<ReadOnlySpan<char>>();
        var relativePath = raw.AsSpan(1);
        if (paths.TryGetValue(relativePath, out var known) && !local.Contains(known.Name))
        {
            var folders = loaded.GetAlternateLookup<ReadOnlySpan<char>>();
            var parent = Path.GetDirectoryName(relativePath);
            while (folders.Contains(parent))
            {
                if (parent.IsEmpty) return known.Name;
                if (!paths.TryGetValue(parent, out var ancestor) || !ancestor.Directory) break;
                parent = Path.GetDirectoryName(parent);
            }
        }
        string[] parts = raw[1..].Split('\\');
        if (parts.Any(MountPlan.AmbiguousWindowsName)) return null;
        // Locally staged files already own their full path. Listing their
        // remote parents would block an offline reopen on a network timeout.
        string relative = raw[1..];
        if (local.Contains(relative) && entries.TryGetValue(relative, out var staged) &&
            File.Exists(Disk(staged.Name))) return staged.Name;
        string dir = "";
        for (int i = 0; i < parts.Length; i++)
        {
            Load(dir);
            string name = Path.Combine(dir, parts[i]);
            entries.TryGetValue(name, out var found);
            if (i == parts.Length - 1) return found?.Name ?? name;
            if (found?.Directory != true) return null;
            dir = found.Name;
        }
        return null;
    }

    public override int ExceptionHandler(Exception ex)
    {
        Failed = true;
        Console.Error.WriteLine($"callback {ex.GetType().Name} {ex.HResult:x}");
        return STATUS_IO_DEVICE_ERROR;
    }
    public override int GetVolumeInfo(out Fsp.Interop.VolumeInfo v)
    {
        v = default;
        v.TotalSize = 1UL << 30;
        v.FreeSize = 1UL << 29;
        return 0;
    }
    static Info Describe(bool directory, long size)
    {
        ulong length = directory ? 0 : checked((ulong)size);
        return new Info { FileAttributes = directory ? 16u : 32u, FileSize = length, AllocationSize = (length + 4095) & ~4095UL };
    }
    bool LoadDirectory(string dir)
    {
        CheckRefresh();
        if (dir.Length != 0 && (Resolve(@"\" + dir) != dir ||
            !entries.TryGetValue(dir, out var entry) || !entry.Directory)) return false;
        Load(dir);
        return true;
    }

    // WinFsp can answer an exact-name query without constructing a sorted
    // enumeration or walking every sibling for a missing shell metadata file.
    public override int GetDirInfoByName(object n, object d, string name, out string normalized, out Info info)
    {
        normalized = null;
        info = default;
        string dir = ((Node)n).Name;
        if (string.IsNullOrEmpty(name) || MountPlan.AmbiguousWindowsName(name))
            return STATUS_OBJECT_NAME_NOT_FOUND;
        if (!LoadDirectory(dir) || !entries.TryGetValue(Path.Combine(dir, name), out var entry))
            return Offline ? STATUS_DEVICE_NOT_READY : STATUS_OBJECT_NAME_NOT_FOUND;
        normalized = Path.GetFileName(entry.Name);
        info = Describe(entry.Directory, entry.Size);
        info.LastWriteTime = entry.LastWrite;
        return 0;
    }

    public override bool ReadDirectoryEntry(object n, object d, string pattern, string marker, ref object context, out string leaf, out Info info)
    {
        string dir = ((Node)n).Name;
        if (context == null)
        {
            if (!LoadDirectory(dir))
            {
                leaf = null;
                info = default;
                return false;
            }
            // Windows may resume the same directory many times with a marker.
            // Keep each cursor on its immutable snapshot until the batch ends.
            if (!listings.TryGetValue(dir, out var children))
            {
                children = childrenByFolder[dir].Select(name => entries[name])
                    .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
                listings[dir] = children;
                ListingBuilds++;
            }
            int start = 0;
            if (marker != null)
            {
                int end = children.Length;
                while (start < end)
                {
                    int mid = start + (end - start) / 2;
                    if (StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(children[mid].Name), marker) <= 0)
                        start = mid + 1;
                    else end = mid;
                }
            }
            context = new Cursor(children, start);
        }
        var it = (Cursor)context;
        info = default;
        leaf = null;
        if (it.Index >= it.Items.Length) return false;
        var e = it.Items[it.Index++];
        leaf = Path.GetFileName(e.Name);
        info = Describe(e.Directory, e.Size);
        info.LastWriteTime = e.LastWrite;
        return true;
    }
    public override int GetSecurityByName(string raw, out uint attrs, ref byte[] data)
    {
        attrs = 16;
        string name = Resolve(raw);
        if (name == null) return STATUS_OBJECT_NAME_NOT_FOUND;
        if (name.Length != 0)
        {
            if (!entries.TryGetValue(name, out var e)) return Offline ? STATUS_DEVICE_NOT_READY : STATUS_OBJECT_NAME_NOT_FOUND;
            attrs = e.Directory ? 16u : 32u;
        }
        if (data != null) data = sd;
        return 0;
    }
    public override int GetSecurity(object n, object d, ref byte[] data) { data = sd; return 0; }
    public override int Open(string raw, uint options, uint access, out object n, out object d, out Info info, out string normalized)
    {
        const FileSystemRights mutation = FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        if (readOnly && (access & (uint)mutation) != 0)
        {
            n = d = normalized = null;
            info = default;
            return STATUS_ACCESS_DENIED;
        }
        int status = OpenFile(raw, access, out n, out d, out info, true);
        // Use the spelling from the listing for change notifications too.
        // Otherwise WinFsp may report an upper-case alias to folder indexers.
        normalized = null;
        if (status == 0)
        {
            string name = ((Node)n).Name;
            normalized = raw.AsSpan(1).SequenceEqual(name) ? raw : @"\" + name;
        }
        if (status == 0 && d is FileStream or byte[])
            Accepted(((Node)n).Name, d is FileStream { CanWrite: true } ? Request.Preview : Request.Read);
        return status;
    }

    protected virtual void Observed(Entry entry, string hash) { }
    internal bool VerifyOnEdit { get; init; }
    protected virtual SftpEditBase CaptureOriginal(string name, string digest) => null;

    void RememberOrigin(string name, string hash)
    {
        Observed(entries[name], hash);
        if (OriginParent(name)?.Files.TryGetValue(name, out string previous) == true)
        {
            if (previous != hash) InvalidateOrigin(name);
        }
        else if (!AmbiguousOrigin(name, mark: false)) AddOrigin(name, hash);
    }

    Node GetNode(string name, bool attributesOnly = false)
    {
        if (nodes.TryGetValue(name, out var node))
        {
            // A data open can release the volume lock during download. Keep
            // its node linked even if the last attribute handle then closes.
            if (!attributesOnly) node.AttributeHandles = 0;
            else if (node.AttributeHandles > 0) node.AttributeHandles++;
            return node;
        }
        bool dir = name.Length == 0 || entries[name].Directory;
        return nodes[name] = new Node(name, dir)
        {
            LastWrite = name.Length == 0 ? 0 : entries[name].LastWrite,
            AttributeHandles = attributesOnly ? 1 : 0
        };
    }

    protected virtual Reader.RemoteRead OpenStream(string name) => null;

    int OpenFile(string raw, uint access, out object n, out object d, out Info info, bool retryLength)
    {
        n = d = null;
        info = default;
        string name = Resolve(raw);
        if (name == null || name.Length > 0 && !entries.ContainsKey(name)) return STATUS_OBJECT_NAME_NOT_FOUND;
        // ACL and attribute queries use the volume descriptor and listing.
        // Any additional right (including ReadData) needs the normal open.
        const uint metadata = (uint)(FileSystemRights.ReadAttributes | FileSystemRights.ReadExtendedAttributes |
            FileSystemRights.ReadPermissions | FileSystemRights.Synchronize);
        bool attributesOnly = access != 0 && (access & ~metadata) == 0 && !Offline &&
            name.Length != 0 && !entries[name].Directory && !local.Contains(name);
        var node = GetNode(name, attributesOnly);
        bool dir = node.Directory;
        n = node;
        if (!dir)
        {
            if (attributesOnly && node.Preview == null)
            {
                d = new AttributesOnly(entries[name].Size);
                return GetFileInfo(n, d, out info);
            }
            bool write = (access & 6) != 0;
            if (readOnly && write) return STATUS_ACCESS_DENIED;
            if (readOnly)
            {
                try
                {
                    long openedAt = generationId;
                    if (OpenStream(name) is { } stream)
                    {
                        if (!node.Linked || node.Name != name || !ReadCurrent(openedAt) || Offline)
                        {
                            stream.Dispose();
                            return retryLength ? OpenFile(raw, access, out n, out d, out info, false) : STATUS_IO_DEVICE_ERROR;
                        }
                        if (stream.Length != entries[name].Size || stream.LastWrite != 0 &&
                            stream.LastWrite != entries[name].LastWrite) RequestRefresh();
                        d = stream;
                        return GetFileInfo(n, d, out info);
                    }
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or HttpRequestException)
                {
                    RequestRefresh();
                    return STATUS_IO_DEVICE_ERROR;
                }
            }
            if (!write && !Offline && !local.Contains(name) && small.TryGetValue(name, out var hit))
            {
                MemoryHits++;
                d = hit;
                return GetFileInfo(n, d, out info);
            }
            string path = Disk(name);
            // Before the first mutation, all new handles share the writer's verified copy.
            // Refresh can evict the memory seed while the writer is still open.
            if (node.Preview != null) path = node.Preview;
            else if (File.Exists(path))
            {
                // A file introduced outside this session is not a trusted edit.
                if (!local.Contains(name)) return STATUS_IO_DEVICE_ERROR;
            }
            else
            {
                // Never substitute remote bytes for an unavailable pending edit.
                if (Offline || local.Contains(name)) return STATUS_DEVICE_NOT_READY;
                // A writer must start from the bytes previously shown to the user.
                if (!reads.TryGetValue(name, out var cache) && !small.ContainsKey(name))
                {
                    long size = entries[name].Size;
                    long version = generationId;
                    bool retain = !write && size is >= 0 and <= 65536 && small.Count + reservedFiles < 1024 && retained + reservedBytes + size <= 4 * 1024 * 1024;
                    Downloaded copy;
                    FileStream first = null;
                    try
                    {
                        if (retain && CanReadSmall)
                        {
                            // Reserve before releasing the volume lock. Every successful
                            // open needs its exact bytes to seed a later partial write.
                            reservedFiles++;
                            reservedBytes += (int)size;
                            byte[] data;
                            try { data = ReadSmall(name, size, version); }
                            finally
                            {
                                reservedFiles--;
                                reservedBytes -= (int)size;
                            }
                            // A concurrent refresh, replacement or writer invalidates
                            // this result. Resolve the name again before showing bytes.
                            if (!node.Linked || !ReadCurrent(version) ||
                                Offline || local.Contains(name) || reads.ContainsKey(name))
                                return retryLength ? OpenFile(raw, access, out n, out d, out info, false) : STATUS_IO_DEVICE_ERROR;
                            if (small.TryGetValue(name, out var shared))
                            {
                                d = shared;
                                return GetFileInfo(n, d, out info);
                            }
                            if (data.LongLength != size) throw new Reader.LengthChanged();
                            RememberOrigin(name, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)));
                            small.Add(name, data);
                            retained += data.Length;
                            d = data;
                            return GetFileInfo(n, d, out info);
                        }
                        bool Needed() => node.Linked && node.Name == name && ReadCurrent(version) &&
                            !Offline && !local.Contains(name) && !reads.ContainsKey(name) && !small.ContainsKey(name);
                        copy = ReadDisk(name, size, write ? 2 : 1, Needed);
                        if (copy != null) first = Track(copy.Path, size, copy.Hash, openRead: !write);
                        // The download owns a unique path until it joins reads.
                        // A refresh or a competing open may have won the race.
                        if (copy == null || !Needed())
                        {
                            first?.Dispose();
                            if (copy != null) Retire(copy.Path);
                            return retryLength ? OpenFile(raw, access, out n, out d, out info, false) : STATUS_IO_DEVICE_ERROR;
                        }
                    }
                    catch (IOException e) when ((e.HResult & 0xffff) is 39 or 112)
                    {
                        return Refuse(name, write ? Request.Preview : Request.Read,
                            e is CacheFull ? SpaceIssue.Cache : SpaceIssue.Disk);
                    }
                    catch (Reader.RevisionChanged) when (retryLength)
                    {
                        // Retry the read only. No staged bytes or user writes exist yet.
                        if (ReadCurrent(version)) RequestRefresh();
                        return OpenFile(raw, access, out n, out d, out info, false);
                    }
                    catch (Exception e) when (ReadFailed(e))
                    {
                        // A cancelled transfer from a previous session must not
                        // invalidate downloads that began after reconnection.
                        if (ReadCurrent(version)) RequestRefresh();
                        return STATUS_IO_DEVICE_ERROR;
                    }
                    try
                    {
                        reads[name] = cache = copy;
                        RememberOrigin(name, copy.Hash);
                        if (retain)
                        {
                            byte[] bytes = new byte[(int)size];
                            try
                            {
                                using var input = first ?? File.OpenRead(cache.Path);
                                input.ReadExactly(bytes);
                                if (input.Length != size || Convert.ToHexString(SHA256.HashData(bytes)) != copy.Hash)
                                    throw new IOException("Read cache changed");
                            }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                            {
                                reads.Remove(name);
                                Retire(cache.Path);
                                RequestRefresh();
                                return STATUS_IO_DEVICE_ERROR;
                            }
                            small.Add(name, bytes);
                            retained += bytes.Length;
                            d = bytes;
                            return GetFileInfo(n, d, out info);
                        }
                        if (first != null)
                        {
                            d = OpenReadCache(name, cache.Path, node, allocations[cache.Path], out bool superseded, first);
                            if (superseded && retryLength) return OpenFile(raw, access, out n, out d, out info, false);
                            return d == null ? STATUS_IO_DEVICE_ERROR : GetFileInfo(n, d, out info);
                        }
                    }
                    finally { if (first != d) first?.Dispose(); }
                }
                if (write)
                {
                    // An editor can request write access without ever changing a byte.
                    // Keep this private copy out of the pending tree until first mutation.
                    string folder = Receipts.Child(Parent(stage), "preview");
                    try
                    {
                        // Only an initial, unambiguous server preview may acquire
                        // replacement evidence. Never retrofit it to a staged edit.
                        long generation = generationId;
                        string digest = OriginParent(name)?.Files.GetValueOrDefault(name);
                        small.TryGetValue(name, out var verified);
                        // Verify the bytes used for this preview, even when origin history
                        // cannot authorize replacement. Never promote an ambiguous name.
                        string seed = VerifyOnEdit
                            ? (verified == null ? cache?.Hash : Convert.ToHexString(SHA256.HashData(verified)))
                            : digest;
                        var evidence = seed == null ? null : CaptureOriginal(name, seed);
                        if (!node.Linked || node.Name != name || !ReadCurrent(generation) || Offline ||
                            local.Contains(name) || reads.GetValueOrDefault(name) != cache ||
                            small.GetValueOrDefault(name) != verified || node.Preview != null ||
                            OriginParent(name)?.Files.GetValueOrDefault(name) != digest)
                            return !VerifyOnEdit && retryLength ? OpenFile(raw, access, out n, out d, out info, false) : STATUS_IO_DEVICE_ERROR;
                        if (VerifyOnEdit && (evidence == null || evidence.Digest != seed ||
                            (digest != null && digest != seed)))
                        {
                            RequestRefresh();
                            return STATUS_IO_DEVICE_ERROR;
                        }
                        node.EditBase = digest == null ? null : evidence;
                        long length = verified?.LongLength ?? entries[name].Size;
                        RequireSpace(length);
                        Directory.CreateDirectory(folder);
                        path = Receipts.Child(folder, Guid.NewGuid().ToString("N"));
                        Track(path, length);
                        try
                        {
                            if (verified != null)
                            {
                                using var preview = File.Open(path, FileMode.CreateNew, FileAccess.Write);
                                preview.Write(verified);
                            }
                            else
                            {
                                long version = generationId;
                                bool valid = CopyPreview(cache, path, length);
                                if (!node.Linked || node.Name != name || version != generationId ||
                                    current != Interlocked.Read(ref requested) || Offline || local.Contains(name) ||
                                    reads.GetValueOrDefault(name) != cache)
                                {
                                    // Never attach a private copy to a newer node or discard its cache.
                                    Retire(path);
                                    return !VerifyOnEdit && retryLength ? OpenFile(raw, access, out n, out d, out info, false) : STATUS_IO_DEVICE_ERROR;
                                }
                                if (!valid)
                                {
                                    Retire(path);
                                    reads.Remove(name);
                                    Retire(cache.Path);
                                    RequestRefresh();
                                    return STATUS_IO_DEVICE_ERROR;
                                }
                            }
                        }
                        catch
                        {
                            // Do not discard a possible partial copy on a failed open.
                            if (!File.Exists(path)) ForgetCopy(path);
                            throw;
                        }
                    }
                    catch (IOException e) when ((e.HResult & 0xffff) is 39 or 112)
                    {
                        return Refuse(name, Request.Preview, e is CacheFull ? SpaceIssue.Cache : SpaceIssue.Disk);
                    }
                    catch (FileNotFoundException)
                    {
                        RequestRefresh();
                        return STATUS_IO_DEVICE_ERROR;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return STATUS_IO_DEVICE_ERROR; }
                    node.Seed = cache?.Path;
                    node.Preview = path;
                    node.OpenGeneration = generationId;
                }
                else path = cache.Path;
            }
            if (!write && allocations.TryGetValue(path, out var tracked) && tracked.ReadHash != null)
            {
                d = OpenReadCache(name, path, node, tracked, out bool superseded);
                if (superseded && retryLength) return OpenFile(raw, access, out n, out d, out info, false);
                return d == null ? STATUS_IO_DEVICE_ERROR : GetFileInfo(n, d, out info);
            }
            try
            {
                d = new FileStream(path, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.WriteThrough);
                if (allocations.TryGetValue(path, out var allocation)) allocation.Handles++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ReleasePreview(node);
                return STATUS_IO_DEVICE_ERROR;
            }
            if (write)
            {
                local.Add(name);
                node.Writers.Add((FileStream)d, false);
            }
        }
        return GetFileInfo(n, d, out info);
    }
    // Pin the exact file through verification and delivery. A refresh may
    // remove its name while the development dispatcher releases its lock.
    FileStream OpenReadCache(string name, string path, Node node, Allocation copy, out bool superseded,
        FileStream first = null)
    {
        superseded = false;
        long version = generationId;
        FileStream input = first;
        bool accepted = false;
        copy.Handles++;
        try
        {
            RecoveryItem.CheckWorkPath(cacheRoot, path);
            input ??= new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                1, FileOptions.None);
            if (copy.ReadId == null || (first == null && Identity(input.SafeFileHandle) != copy.ReadId) ||
                !VerifyRead(input, copy.ReadHash)) return null;
            input.Position = 0;
            superseded = !node.Linked || node.Name != name || !ReadCurrent(version) || Offline ||
                local.Contains(name) || reads.GetValueOrDefault(name)?.Path != path;
            if (superseded) return null;
            accepted = true;
            return input;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        finally
        {
            if (!accepted)
            {
                input?.Dispose();
                if (--copy.Handles == 0 && copy.Deleted) ForgetCopy(path);
                if (reads.GetValueOrDefault(name)?.Path == path)
                {
                    reads.Remove(name);
                    Retire(path);
                    if (ReadCurrent(version)) RequestRefresh();
                }
            }
        }
    }

    static bool MatchesRead(FileStream input, string expected)
    {
        Span<char> hex = stackalloc char[64];
        var digest = input.Length <= 4096 ? SHA256.HashData(input) : RecoveryItem.BufferedHash(input);
        return Convert.TryToHexString(digest, hex, out int length) && hex[..length].SequenceEqual(expected);
    }

    protected virtual bool VerifyRead(FileStream input, string expected) => MatchesRead(input, expected);

    // Hash the bytes copied from this handle, not a later reopen of the path.
    // A prior server revision may differ from this download after a refresh.
    bool CopyPreview(Downloaded cache, string path, long length)
    {
        // A refresh can retire the read while the private copy is in progress.
        var allocation = allocations.GetValueOrDefault(cache.Path);
        if (allocation != null) allocation.Handles++;
        try
        {
            using var input = File.Open(cache.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write);
            return CopyVerified(input, output, cache.Hash, length);
        }
        finally
        {
            if (allocation != null && --allocation.Handles == 0 && allocation.Deleted) ForgetCopy(cache.Path);
        }
    }

    protected virtual bool CopyVerified(FileStream input, FileStream output, string expected, long length)
    {
        if (input.Length != length) return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            hash.AppendData(buffer, 0, count);
            output.Write(buffer, 0, count);
        }
        return output.Position == length && Convert.ToHexString(hash.GetHashAndReset()) == expected;
    }

    public override int Create(string raw, uint opts, uint access, uint attrs, byte[] security, ulong alloc, out object n, out object d, out Info info, out string normal)
    {
        n = d = null;
        info = default;
        normal = null;
        if (readOnly) return STATUS_ACCESS_DENIED;
        string name = Resolve(raw);
        if (Offline || string.IsNullOrEmpty(name)) return STATUS_ACCESS_DENIED;
        if (entries.ContainsKey(name)) return STATUS_OBJECT_NAME_COLLISION;
        bool dir = (opts & FILE_DIRECTORY_FILE) != 0;
        if (dir)
        {
            try { mkdir(name); }
            catch (Exception e) when (ReadFailed(e))
            {
                RequestRefresh();
                return STATUS_ACCESS_DENIED;
            }
            remote.Add(name);
        }
        else
        {
            string path = Disk(name);
            Directory.CreateDirectory(Parent(path));
            if (!receipts.PrepareNew(name, path)) return STATUS_IO_DEVICE_ERROR;
            using var empty = File.Open(path, FileMode.CreateNew, FileAccess.Write);
            // A new local file is never proof of a previous server version.
            RemoveOrigin(name);
            localOnly.Add(name);
            local.Add(name);
        }
        entries.Add(name, new Entry(name, dir, 0, (ulong)DateTime.UtcNow.ToFileTimeUtc()));
        EditableChildren(Parent(name)).Add(name);
        listings.Remove(Parent(name));
        int status = Open(raw, opts, access, out n, out d, out info, out normal);
        if (!dir && status == 0) { ((Node)n).Changed((FileStream)d); Staged(); }
        return status;
    }
    public override int GetFileInfo(object n, object d, out Info info)
    {
        var node = (Node)n;
        info = Describe(node.Directory, d switch { AttributesOnly a => a.Size, byte[] data => data.Length, FileStream f => f.Length, _ => 0 });
        info.LastWriteTime = node.LastWrite;
        if (d is Reader.RemoteRead stream)
        {
            info = Describe(false, stream.Length);
            info.LastWriteTime = stream.LastWrite;
        }
        if (node.Linked && node.Dirty) Staged();
        if (node.Linked && node.Dirty && d is FileStream { CanWrite: true } &&
            (entries[node.Name].Size != (long)info.FileSize || entries[node.Name].LastWrite != node.LastWrite))
        {
            entries[node.Name] = new Entry(node.Name, false, (long)info.FileSize, node.LastWrite);
            listings.Remove(Parent(node.Name));
        }
        return 0;
    }
    // Keep one snapshot per editing session, before the first destructive
    // operation. A failed copy must prevent mutation of the staged file.
    // The trial has one synchronous writer. Count both legacy flat backups and
    // per-file history once, including unfinished copies. Never prune on failure.
    long used = readOnly ? 0 : HistoryBytes(new DirectoryInfo(history));
    protected static long Charge(long size) => checked((Math.Max(1, size) + 4095) / 4096 * 4096);
    static long HistoryBytes(DirectoryInfo folder)
    {
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked history");
        long total = 0;
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked history item");
            total = checked(total + (item is DirectoryInfo dir ? HistoryBytes(dir) : Charge(((FileInfo)item).Length)));
        }
        return total;
    }
    // A single open handle can span multiple saves. Preserve flushed bytes
    // before overwriting them, without copying the whole file on every append.
    int BeforeEdit(Node node, ulong offset = 0)
    {
        if (readOnly) return STATUS_ACCESS_DENIED;
        if (!node.Linked) return STATUS_IO_DEVICE_ERROR;
        if (!node.Dirty || offset < (ulong)node.FlushedLength)
        {
            int status = Preserve(node.Name, node);
            if (status != 0) return status;
            node.FlushedLength = 0;
        }
        // Only Changed can make the next Cleanup eligible to seal these bytes.
        node.Save = SaveState.Unconfirmed;
        return 0;
    }

    int Preserve(string name, Node node)
    {
        try
        {
            using var source = File.Open(node?.Preview ?? Disk(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long charge = Charge(source.Length);
            if (charge > HistorySpace())
                return Refuse(name, Request.Backup, SpaceIssue.Disk);
            if (node?.Preview != null && !receipts.PrepareNew(name, Disk(name))) return STATUS_IO_DEVICE_ERROR;
            if (charge > historyLimit - used || !Snapshot(name, node, source, charge))
                return Refuse(name, Request.Backup, SpaceIssue.Cache);
            used += charge;
            if (node?.Preview is string preview)
            {
                string target = Disk(name);
                Directory.CreateDirectory(Parent(target));
                File.Move(preview, target, false);
                ForgetCopy(preview);
                ForgetSmall(name);
                node.Preview = null;
            }
            else receipts.BeginEdit(name);
            Accepted(name, Request.Backup);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A failed copy may have left bytes behind. Recount before retry.
            used = historyLimit;
            used = HistoryBytes(new DirectoryInfo(history));
            if (e is IOException && (e.HResult & 0xffff) is 39 or 112)
                return Refuse(name, Request.Backup, SpaceIssue.Disk);
            return STATUS_IO_DEVICE_ERROR;
        }
    }
    bool Snapshot(string name, Node node, FileStream source, long charge)
    {
        string folder = Receipts.Child(history, Path.GetFileName(receipts.Record(name)));
        Directory.CreateDirectory(folder);
        string path = Receipts.Child(folder, Guid.NewGuid().ToString("N"));
        // Only the original cache that seeded this exact node can be reused.
        // A rename or an external change must never substitute older bytes.
        if (node?.Seed is string seed && reads.GetValueOrDefault(node.Name)?.Path == seed)
        {
            if (ReuseSeed(seed, source, path))
            {
                node.Seed = null;
                reads.Remove(node.Name);
                ForgetCopy(seed);
                return true;
            }
            source.Position = 0;
        }
        if (!Fits(charge)) return false;
        string pending = path + ".partial";
        using (var copy = new FileInfo(pending).Create(FileMode.CreateNew,
            FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.Synchronize,
            FileShare.None, 65536, FileOptions.SequentialScan, null))
        {
            // Only this newly created file is disposable until the snapshot is durable.
            Reader.SetTemporary(copy, true);
            source.CopyTo(copy);
#if DK_DEVELOPMENT
            BeforeHistoryFlush?.Invoke();
#endif
            copy.Flush(true);
            Reader.SetTemporary(copy, false);
        }
        File.Move(pending, path);
        return true;
    }
    [DllImport("kernel32.dll")]
    static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, byte[] info, uint size);

    bool ReuseSeed(string seed, FileStream source, string path)
    {
        try
        {
            if (!allocations.TryGetValue(seed, out var copy) || copy.ReadId == null) return false;
            RecoveryItem.CheckWorkPath(Parent(stage), seed);
            using var cached = new FileInfo(seed).Create(FileMode.Open, FileSystemRights.Read | FileSystemRights.Delete,
                FileShare.Read, 65536, FileOptions.SequentialScan, null);
            if (Identity(cached.SafeFileHandle) != copy.ReadId) return false;
            if (source.Length != cached.Length) return false;
            byte[] left = new byte[65536], right = new byte[65536];
            int count;
            while ((count = source.Read(left)) > 0)
            {
                cached.ReadExactly(right.AsSpan(0, count));
                if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count))) return false;
            }
            if (cached.Position != cached.Length) return false;
            return RenameCompared(cached, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
    internal static bool ArchiveVerified(FileStream held, string source, byte[] digest, string archive, CancellationToken token)
    {
        using var current = new FileInfo(source).Create(FileMode.Open, FileSystemRights.Read | FileSystemRights.Delete,
            FileShare.Read, 65536, FileOptions.SequentialScan, null);
        if (Identity(held.SafeFileHandle) is not { } id || Identity(current.SafeFileHandle) != id ||
            !RecoveryItem.ReviewHash(current, token).SequenceEqual(digest)) return false;
        token.ThrowIfCancellationRequested();
        return RenameCompared(current, archive);
    }
    static bool RenameCompared(FileStream cached, string path)
    {
        // This Win32 call receives the name verbatim, without File.Move's
        // extended path handling. Keep the verified handle for long names too.
        if (path.Length >= 260 && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = Path.GetFullPath(path);
            path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        }
        // FILE_RENAME_INFO: zero flags (no overwrite), null root handle,
        // byte count and the absolute UTF-16 name. Rename the handle we compared.
        const int FileRenameInfo = 3;
        int lengthOffset = 2 * IntPtr.Size;
        int nameOffset = lengthOffset + sizeof(uint);
        byte[] info = new byte[nameOffset + (path.Length + 1) * sizeof(char)];
        int bytes = System.Text.Encoding.Unicode.GetBytes(path, info.AsSpan(nameOffset));
        BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), bytes);
        return SetFileInformationByHandle(cached.SafeFileHandle, FileRenameInfo, info, (uint)info.Length);
    }
    public override int Overwrite(object n, object d, uint a, bool replace, ulong size, out Info info)
    {
        info = default;
        if (d is not FileStream { CanWrite: true } file) return STATUS_ACCESS_DENIED;
        int status = BeforeEdit((Node)n);
        if (status != 0) return status;
        file.SetLength(0);
        ((Node)n).Changed(file);
        return GetFileInfo(n, d, out info);
    }
    public override int Read(object n, object d, IntPtr buf, ulong offset, uint len, out uint bytes)
    {
        if (d is AttributesOnly) { bytes = 0; return STATUS_ACCESS_DENIED; }
        if (d is byte[] data)
        {
            bytes = offset >= (ulong)data.Length ? 0 : Math.Min(len, (uint)data.Length - (uint)offset);
            if (bytes == 0) return STATUS_END_OF_FILE;
            Marshal.Copy(data, (int)offset, buf, (int)bytes);
            return 0;
        }
        int length = checked((int)len);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
        try
        {
            // The rented array may exceed the caller's native buffer.
            int count = d is Reader.RemoteRead stream
                ? stream.Read(checked((long)offset), buffer, length)
                : RandomAccess.Read(((FileStream)d).SafeFileHandle, buffer.AsSpan(0, length), checked((long)offset));
            bytes = (uint)count;
            Marshal.Copy(buffer, 0, buf, count);
            return count == 0 ? STATUS_END_OF_FILE : 0;
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
    public override int Write(object n, object d, IntPtr buf, ulong offset, uint len, bool append, bool constrained, out uint bytes, out Info info)
    {
        info = default;
        bytes = 0;
        if (d is not FileStream { CanWrite: true } f) return STATUS_ACCESS_DENIED;
        if (append) offset = (ulong)f.Length;
        if (constrained) len = (uint)Math.Min(len, offset >= (ulong)f.Length ? 0 : (ulong)f.Length - offset);
        if (len == 0) return GetFileInfo(n, d, out info);
        int status = BeforeEdit((Node)n, offset);
        if (status != 0) return status;
        byte[] b = new byte[len];
        Marshal.Copy(buf, b, 0, b.Length);
        RandomAccess.Write(f.SafeFileHandle, b, checked((long)offset));
        ((Node)n).Changed(f);
        bytes = len;
        return GetFileInfo(n, d, out info);
    }
    public override int SetFileSize(object n, object d, ulong size, bool allocation, out Info info)
    {
        info = default;
        if (d is not FileStream { CanWrite: true } f) return STATUS_ACCESS_DENIED;
        if (size < (ulong)f.Length || !allocation && size > (ulong)f.Length)
        {
            int status = BeforeEdit((Node)n, size);
            if (status != 0) return status;
            f.SetLength(checked((long)size));
            ((Node)n).Changed(f);
        }
        return GetFileInfo(n, d, out info);
    }
    public override int Flush(object n, object d, out Info info)
    {
        info = default;
        (d as FileStream)?.Flush(true);
        if (n is Node { Linked: true, Dirty: true } node && d is FileStream { CanWrite: true } writer)
            node.FlushedLength = writer.Length;
        return n == null ? 0 : GetFileInfo(n, d, out info);
    }
    public override int Rename(object n, object d, string from, string to, bool replace)
    {
        var node = (Node)n;
        if (readOnly || d is not FileStream f) return STATUS_ACCESS_DENIED;
        if (!string.Equals(from, @"\" + node.Name, StringComparison.OrdinalIgnoreCase))
            return STATUS_OBJECT_NAME_NOT_FOUND;
        // A rename-only handle is not in Writers. A writer may move its own
        // edit, but must never seal bytes still being written by another handle.
        if (node.Writers.Count > (node.Writers.ContainsKey(f) ? 1 : 0)) return STATUS_SHARING_VIOLATION;
        if (node.Save == SaveState.Unconfirmed) return STATUS_IO_DEVICE_ERROR;
        var dest = Resolve(to);
        if (Offline || string.IsNullOrEmpty(dest) || node.Directory || !node.Linked ||
            !File.Exists(Disk(node.Name)) || !string.Equals(Parent(dest), Parent(node.Name), StringComparison.OrdinalIgnoreCase))
            return STATUS_ACCESS_DENIED;
        if (entries.TryGetValue(dest, out var old))
        {
            if (!replace) return STATUS_OBJECT_NAME_COLLISION;
            if (nodes.TryGetValue(dest, out var holder) && holder.Writers.Count != 0) return STATUS_SHARING_VIOLATION;
            if (old.Directory || StringComparer.OrdinalIgnoreCase.Equals(node.Name, dest))
                return STATUS_ACCESS_DENIED;
        }
        f.Flush(true);
        string target = Disk(dest);
        // Only a known PC edit may be replaced. Never recreate a missing
        // edit or overwrite an unexpected file that appeared under stage.
        bool staged = local.Contains(dest);
        if (!staged && !receipts.PrepareNew(dest, target)) return STATUS_IO_DEVICE_ERROR;
        if (staged)
        {
            if (!replace || !File.Exists(target)) return STATUS_IO_DEVICE_ERROR;
            int status = Preserve(dest, null);
            if (status != 0) return status;
            // A restored destination may never have been opened in this session.
            GetNode(dest).Save = SaveState.Unconfirmed;
        }
        // A server-only destination gets a new PC overlay. If no content was
        // read, Seal below retains a null baseline and comparison stays blocked.
        try { File.Move(Disk(node.Name), target, staged); }
        catch (UnauthorizedAccessException) { return STATUS_ACCESS_DENIED; }
        catch (IOException e) when ((e.HResult & 0xffff) == 32) { return STATUS_SHARING_VIOLATION; }
        // Moving a PC overlay reveals the server original at the old name.
        // Re-list just this parent on its next lookup, never during the move.
        if (!localOnly.Remove(node.Name))
        {
            expired = null;
            loaded.Remove(Parent(node.Name));
            if (reads.Remove(node.Name, out var cached)) Retire(cached.Path);
        }
        if (old == null)
        {
            RemoveOrigin(dest);
            localOnly.Add(dest);
        }
        ForgetSmall(node.Name);
        ForgetSmall(dest);
        if (nodes.Remove(dest, out var prior)) prior.Linked = false;
        nodes.Remove(node.Name);
        entries.Remove(node.Name);
        var siblings = EditableChildren(Parent(node.Name));
        siblings.Remove(node.Name);
        siblings.Add(dest);
        local.Remove(node.Name);
        local.Add(dest);
        nodes[dest] = node;
        node.Seed = null;
        node.EditBase = null;
        node.Name = dest;
        entries[dest] = new Entry(dest, false, f.Length, node.LastWrite);
        listings.Remove(Parent(dest));
        Staged();
        Seal(node, f);
        return 0;
    }
    // Capture the inputs under the volume lock. Only the receipt I/O may run
    // outside it, and only while the host keeps this path reserved.
    protected virtual byte[] SealReceipt(string name, FileStream file, string baseline, SftpEditBase evidence) =>
        receipts.Seal(name, file, baseline, evidence);

    void Seal(Node node, FileStream file)
    {
        // A failed commit must not be retried by a no-op open or a rename.
        node.Save = SaveState.Unconfirmed;
        var digest = SealReceipt(node.Name, file, OriginParent(node.Name)?.Files.GetValueOrDefault(node.Name), node.EditBase);
        if (node.WriteFailed || !node.Linked)
        {
            RetireReceipt(node.Name);
            return;
        }
        if (node.Writers.ContainsKey(file)) node.Writers[file] = false;
        node.Save = SaveState.Clean;
        Saved(node, node.Name, digest, localOnly.Contains(node.Name) || node.EditBase != null);
    }
    public override int CanDelete(object n, object d, string name) => STATUS_ACCESS_DENIED;
    void ReleasePreview(Node node)
    {
        if (node.Writers.Count != 0 || node.Preview == null) return;
        Retire(node.Preview);
        node.Preview = node.Seed = null;
        node.EditBase = null;
        if (!node.Linked) return;
        local.Remove(node.Name);
        if (node.OpenGeneration != generationId) RequestRefresh();
    }
    public override void Cleanup(object n, object d, string raw, uint flags)
    {
        var node = (Node)n;
        if (d is not FileStream f || !node.Writers.Remove(f)) return;
        ReleasePreview(node);
        if (node.WriteFailed && node.Linked && node.Dirty)
        {
            node.Save = SaveState.Unconfirmed;
            return;
        }
        if (node.Writers.Count == 0 && node.Linked && node.Dirty) Seal(node, f);
    }
    public override void Close(object n, object d)
    {
        if (d is AttributesOnly && n is Node { Linked: true, AttributeHandles: > 0 } attributes &&
            --attributes.AttributeHandles == 0)
        {
            nodes.Remove(attributes.Name);
            attributes.Linked = false;
        }
        if (d is not FileStream file) return;
        // A rejected overwrite can close without Cleanup. Never seal a failed open.
        var node = (Node)n;
        if (node.Writers.Remove(file, out bool changed))
        {
            if (node.Dirty && (changed || node.Writers.Count == 0)) node.Save = SaveState.Unconfirmed;
            ReleasePreview(node);
        }
        string path = file.Name;
        file.Dispose();
        if (allocations.TryGetValue(path, out var allocation) &&
            --allocation.Handles == 0 && allocation.Deleted) ForgetCopy(path);
    }
}

sealed record Downloaded(string Path, string Hash);
sealed record Entry(string Name, bool Directory, long Size, ulong LastWrite = 0);
