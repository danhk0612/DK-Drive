using Fsp;
using Info = Fsp.Interop.FileInfo;
using NotifyInfo = Fsp.Interop.NotifyInfo;
using System.Diagnostics;
using System.Security.Cryptography;


namespace DKDrive;

sealed partial class Mount
{
    PcDrive? pc;
    internal bool Editing => pc?.Attached == true;
    internal void ReserveQuit() => pc?.ReserveQuit();
    internal void CancelQuit() => pc?.CancelQuit();
    internal bool WaitingForClose => pc?.WaitingForClose == true;
    internal bool CanCancelWrites => pc?.CanCancelWrites == true;
    internal void CancelWrites() => pc?.CancelWrites();
    internal void CheckRetention() => pc?.CheckRetention();
    internal bool WatchDue => pc?.WatchDue == true;
    internal Task Polling { get; set; } = Task.CompletedTask;
    internal async Task PollOpenDirectories()
    {
        if (!await pc!.RefreshOpenDirectories() && TrustFailure == null && !NetworkFailure)
            ReportNetworkFailure();
    }
    internal void PauseRemoteReads() => pc?.Pause();
    internal bool TryReserveReconnect() => !Running && pc?.TryReserveReconnect() == true;
    internal bool HasLocalChanges => pc?.HasLocalChanges == true;
    internal string EditStatus => pc?.Status ?? "준비";

    internal async Task StartPc(MountPlan plan, Profile profile, ProcessStartInfo command, string secret,
        List<RecoveryItem>? resume = null, bool explorerWrites = false, bool streamReads = false)
    {
        if (streamReads && (!profile.LocalReadOnly || resume != null || explorerWrites)) throw new RecoveryChanged();
        if (explorerWrites && (profile.ReadOnly || resume != null)) throw new RecoveryChanged();
        if (profile.Protocol != "SFTP" || command.ArgumentList.Count < 3 ||
            command.ArgumentList[0] != "mount" || command.ArgumentList[2] != profile.Drive ||
            command.Environment[$"RCLONE_CONFIG_DK{profile.Id:N}_KNOWN_HOSTS_FILE".ToUpperInvariant()] != plan.KnownHosts ||
            !File.Exists(plan.KnownHosts) ||
            OptionIndex(command, "--read-only") < 0 ||
            command.ArgumentList[1] != $"dk{profile.Id:N}:" + profile.Folder ||
            profile.Folder.IndexOfAny(['[', ']']) >= 0)
            throw new IOException("SFTP 개발 연결의 시작 폴더와 읽기 전용 설정을 확인하세요.");
        if (resume != null ? !PcDrive.CanResume(plan, profile, resume)
            : await Task.Run(() => PendingCache.HasPending(plan.WriteRoot(profile))))
            throw new IOException("PC 저장본을 먼저 확인하세요.");
        // Keep the trust file stable while rclone reads it. A later change cannot
        // authorize a new host to supply evidence for an already open volume.
        using var trust = profile.ReadOnly ? null : File.OpenRead(plan.KnownHosts);
        using var reader = trust == null ? null : new StreamReader(trust);
        var pin = reader == null ? null : ServerIdentity.ParseSaved(reader.ReadToEnd(), profile)
            ?? throw new MountPlan.ReadHostKeyFailure(false);
        pc = new PcDrive(plan, profile, command, ReportNetworkFailure)
        {
            StreamReads = streamReads,
            ResumeItems = resume,
            Writes = explorerWrites && pin != null ? new ExplorerWrites(plan, profile, secret, pin) : null,
            CaptureBase = pin == null ? null : (name, digest, token) =>
                SftpEditBase.TryCapture(plan, profile, secret, pin, name, digest, token)
        };
        await Start(command, profile.Drive);
    }
}

// The rclone bridge stays read-only even during an explicit SFTP write session.
sealed partial class PcDrive : IDisposable
{
    readonly Profile profile;
    readonly MountPlan plan;
    readonly string? networkPrefix;
    readonly string remote, controlToken, token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    Reader? reader;
    FileSystemHost? host;
    ChangeQueue? notifications;
    EditVolume? volume;
    public bool Attached => host != null;
    public bool HasLocalChanges => volume is { Edited: true } or { Failed: true };
    public bool TryReserveReconnect() => Attached && volume!.TryReserveReconnect();
    internal bool StreamReads { get; init; }
    public string Status => StreamReads ? "읽기 전용" + (notifications?.Warning ?? "") :
        volume?.ExplorerStatus ?? (volume?.Failed == true ? "PC 저장 상태 확인 필요 · 서버 미전송"
        : volume?.LastSpaceIssue switch
        {
            DriveVolume.SpaceIssue.Cache => CacheWarning,
            DriveVolume.SpaceIssue.Disk => DiskWarning,
            _ => (volume?.Edited == true ? "PC 편집본 있음 · 서버 미전송" : IdleStatus) +
                (notifications?.Warning ?? "")
        });
    internal const string CacheWarning = "캐시 한도 초과 · 별도 저장 후 캐시를 늘리세요.";
    internal const string DiskWarning = "PC 공간 부족 · 공간 확보 후 다시 시도하세요.";
    internal const string IdleStatus = "PC 편집 모드 · 서버 미전송";

    readonly Action reportTimeout;
    bool startupTimedOut;
    internal sealed class RootRequestFailure(HttpRequestException cause)
        : IOException("시작 폴더와 접근 권한, Windows 파일 이름 호환성을 확인하세요.", cause);

    public PcDrive(MountPlan plan, Profile p, ProcessStartInfo cmd, Action reportTimeout)
    {
        this.reportTimeout = reportTimeout;
        this.plan = plan;
        profile = p;
        remote = cmd.ArgumentList[1];
        int label = cmd.ArgumentList.IndexOf("--volname");
        if (label >= 0 && p.Network) networkPrefix = cmd.ArgumentList[label + 1][1..];
        controlToken = cmd.Environment["RCLONE_RC_PASS"]!;
    }

    internal List<RecoveryItem>? ResumeItems { get; init; }
    internal ExplorerWrites? Writes { get; init; }
    internal Func<string, string, CancellationToken, SftpEditBase?>? CaptureBase { get; init; }

    internal static bool CanResume(MountPlan plan, Profile p, List<RecoveryItem> items)
    {
        if (p.Protocol != "SFTP" || items.Count == 0) return false;
        string stage = Path.Combine(plan.CachePath(p), "stage");
        return items.All(item => item is { Complete: true, PreviousEdit: false, Receipt: not null,
                InspectedHash.Length: 32, Variant: null } &&
            item.PathOnDisk == Path.Combine(stage, item.Name) &&
            !item.Name.Split('\\').Any(MountPlan.AmbiguousWindowsName));
    }

    void CheckPending(string state)
    {
        string root = plan.WriteRoot(profile);
        if (ResumeItems == null)
        {
            if (PendingCache.HasPending(root)) throw new IOException("PC 저장본 확인 필요");
            return;
        }

        // Login may have taken time. Recheck the whole set, not just the
        // selected row. A changed receipt or extra file requires a fresh review.
        var current = PendingCache.ForReview(root, state);
        if (current.Count != ResumeItems.Count || !CanResume(plan, profile, current)) throw new RecoveryChanged();
        var expected = ResumeItems.ToDictionary(x => x.PathOnDisk, StringComparer.Ordinal);
        foreach (var item in current)
            if (!expected.TryGetValue(item.PathOnDisk, out var old) || old.Receipt != item.Receipt ||
                !CryptographicOperations.FixedTimeEquals(old.InspectedHash!, item.InspectedHash!))
                throw new RecoveryChanged();
    }

    public void Configure(ProcessStartInfo cmd)
    {
        var a = cmd.ArgumentList;
        // Evaluate the saved preset before removing the mount-only flag.
        // Changing Network on the profile would disable NAS idle pooling.
        int network = Mount.OptionIndex(cmd, "--network-mode");
        if (network >= 0) a.RemoveAt(network);
        int label = cmd.ArgumentList.IndexOf("--volname");
        if (label >= 0) { a.RemoveAt(label + 1); a.RemoveAt(label); }
        a[0] = "serve";
        a[2] = remote;
        a[1] = "webdav";
        int mode = a.IndexOf("--vfs-cache-mode");
        if (mode < 0 || mode + 1 >= a.Count) throw new IOException("읽기 캐시 설정을 확인하세요.");
        a[mode + 1] = "off";
        foreach (var arg in new[] { "--rc-serve", "--addr", "127.0.0.1:0", "--user", "trial" }) a.Add(arg);
        cmd.Environment["RCLONE_PASS"] = token;
    }

    internal void PrepareVolume(int control, Func<string, CancellationToken, Entry[]> listRemote)
    {
        string state = plan.CachePath(profile);
        RecoveryItem.CheckWorkPath(plan.Root, state);
        string Area(string name) => StreamReads ? Path.Combine(state, name) :
            Directory.CreateDirectory(Receipts.Child(state, name)).FullName;
        if (!StreamReads) Directory.CreateDirectory(state);
        var reads = Area("reads");
        var stage = Area("stage");
        var history = Area("history");
        Area("receipts");
        // Only pinned SFTP writers can defer the independent read to edit open.
        bool verifyOnEdit = !StreamReads && !profile.ReadOnly && CaptureBase != null;
        reader = new Reader(control) { VerifyDownloads = !verifyOnEdit };
        HttpRequestException? rootFailure = null;
        Entry[] List(string dir) => Read(cancel =>
        {
            try { return listRemote(dir, cancel); }
            catch (HttpRequestException e) when (!Attached && dir.Length == 0 && !cancel.IsCancellationRequested)
            {
                rootFailure = e;
                throw;
            }
        });
        Downloaded? Fetch(string name, long size, CancellationToken refresh) => Read(cancel =>
        {
            string path = Receipts.Child(reads, Guid.NewGuid().ToString("N"));
            using var linked = refresh.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancel, refresh) : null;
            try
            {
                return new Downloaded(path, reader.FetchRemote(name, path, size, remote, control, controlToken,
                    linked?.Token ?? cancel));
            }
            catch (OperationCanceledException) when (refresh.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                // A superseded disk read retries through OpenFile, not the
                // session timeout handler. No write handle has been issued yet.
                return null;
            }
        });
        volume = new EditVolume(stage, history, StreamReads ? null : new Receipts(state, profile.Id), List, Fetch, profile, StreamReads)
        {
            OpenRemote = StreamReads ? (name, token) => Read(token,
                cancel => reader.OpenStream(name, remote, control, controlToken, cancel, expired => CancelReads(expired))) : null,
            CacheLimit = (long)profile.SizeGB << 30,
            ReportChanges = changes => notifications?.Enqueue(changes),
            ReportRename = (from, to) => notifications?.Renamed(from, to),
            ReadToken = CurrentReadToken,
            CaptureBase = CaptureBase,
            VerifyOnEdit = verifyOnEdit,
            Publish = Writes == null ? null : Writes.Publish,
            Retention = Writes?.Retention,
            PrepareMove = Writes == null ? null : Writes.Prepare,
            ChangeFolder = Writes == null ? null : Writes.Folder,
            FetchInSession = (name, size, token) => Read(token,
                cancel => reader.FetchSmall(name, size, remote, control, controlToken, cancel))
        };
        if (!StreamReads) volume.CountExistingCopies(reads, Area("preview"));
        if (ResumeItems != null) volume.RestoreLocal(ResumeItems);
        try { volume.LoadRoot(); }
        // LoadRoot maps all listing failures to IOException. Preserve only
        // failures from this session's first remote request for classification.
        catch (IOException) when (startupTimedOut) { throw new NetworkUnavailable(); }
        catch (IOException) when (rootFailure != null) { throw new RootRequestFailure(rootFailure); }
        catch (IOException e) { throw new IOException("시작 폴더와 접근 권한, Windows 파일 이름 호환성을 확인하세요.", e); }
        // The server lookup may have stalled since the user chose to resume.
        CheckPending(state);
    }

    public void Attach(int control)
    {
        PrepareVolume(control, (dir, cancel) => reader!.ListRemote(dir, remote, control, controlToken, cancel));
        var candidate = new FileSystemHost(volume!)
        {
            SectorSize = 512, SectorsPerAllocationUnit = 8, FileInfoTimeout = 0,
            PassQueryDirectoryFileName = true,
            CasePreservedNames = true, FlushAndPurgeOnCleanup = true, FileSystemName = "DK-Drive"
        };
        if (StreamReads && networkPrefix != null) candidate.Prefix = networkPrefix;
        notifications = new ChangeQueue(() => candidate.NotifyBegin(0), candidate.Notify, candidate.NotifyEnd);
        try
        {
            if (candidate.Mount(profile.Drive, null, false, 0) < 0)
                throw new IOException("WinFsp 연결 실패 · 드라이브 문자를 확인하세요.");
            notifications.Start();
            host = candidate;
            volume!.StartMaintenance();
        }
        catch
        {
            notifications.Dispose();
            notifications = null;
            candidate.Dispose();
            throw;
        }
    }

    // Keep Windows callbacks local until the monitor verifies the SFTP root
    // and acknowledges the same failure generation. Only reads are cancelled.
    readonly object readGate = new();
    volatile CancellationTokenSource? readSession = new();

    public void Pause() => CancelReads(null);

    void CancelReads(CancellationToken? expired)
    {
        CancellationTokenSource active;
        lock (readGate)
        {
            if (readSession == null || (expired.HasValue && expired.Value != readSession.Token)) return;
            active = readSession;
            readSession = null;
            volume?.RequestRefresh();
            if (expired.HasValue)
            {
                if (!Attached) startupTimedOut = true;
                reportTimeout();
            }
        }
        // Cancellation callbacks may complete a Windows read. Never run
        // them under the lock used to acquire the next session's token.
        using (active) active.Cancel();
    }

    CancellationToken CurrentReadToken()
    {
        lock (readGate)
            return readSession?.Token ?? throw new IOException("SFTP 연결 확인 대기 중");
    }

    T Read<T>(Func<CancellationToken, T> fetch) => Read(CurrentReadToken(), fetch);

    T Read<T>(CancellationToken cancel, Func<CancellationToken, T> fetch)
    {
        try { return fetch(cancel); }
        catch (OperationCanceledException)
        {
            // A cancelled read can finish after a successful reconnect.
            // Only a timeout in the current session may pause that session.
            CancelReads(cancel);
            throw;
        }
    }

    public void Resume()
    {
        lock (readGate)
        {
            if (readSession != null) return;
            volume?.RequestRefresh();
            readSession = new();
        }
    }

    // During reconnect ordinary reads are paused. Only probe the pinned
    // backend here. RefreshStatus still owns failure and host key checks.
    public Task<bool> RefreshRoot(int control) => Task.Run(() =>
    {
        if (volume == null || reader == null) return false;
        try
        {
            var root = reader.ListRemote("", remote, control, controlToken);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.Any(entry => !names.Add(entry.Name))) return false;
            volume.RefreshListing();
            return true;
        }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException
            or System.Text.Json.JsonException or InvalidOperationException) { return false; }
    });

    public bool WatchDue => readSession != null && volume?.WatchDue == true;

    public Task<bool> RefreshOpenDirectories() => Task.Run(() =>
    {
        try { return volume != null && volume.PollDirectories(CurrentReadToken()); }
        catch (IOException) { return false; }
    });

    // Callbacks can hold both the volume gate and the driver's rename lock.
    // Never call the host or wait for the worker under either gate or sync.
    internal sealed class ChangeQueue(Func<int> begin, Func<NotifyInfo[], int> send, Func<int> end) : IDisposable
    {
        internal const int MaxCount = 65536, MaxChars = 4 * 1024 * 1024;
        const int MaxBatch = 128, MaxBytes = 32 * 1024;
        readonly object sync = new();
        readonly Queue<NotifyInfo> pending = new();
        readonly CancellationTokenSource stop = new();
        Task worker = Task.CompletedTask;
        int chars;
        bool mounted, running, stopped;
        volatile bool incomplete, broken;
        internal bool Incomplete => incomplete;
        internal string Warning => broken ? " · 알림 중단, 다시 연결 필요"
            : incomplete ? " · 알림 누락 가능, 폴더 새로 고침 필요" : "";
        internal Task Completion { get { lock (sync) return worker; } }
        internal int PendingCount { get { lock (sync) return pending.Count; } }

        // Mount can dispatch callbacks before the host is ready for Notify.
        internal void Start()
        {
            lock (sync)
            {
                mounted = true;
                StartWorker();
            }
        }

        void StartWorker()
        {
            if (!mounted || running || pending.Count == 0) return;
            running = true;
            worker = Task.Run(Drain);
        }

        internal void Enqueue(NotifyInfo[] changes)
        {
            lock (sync)
            {
                if (stopped || broken) return;
                foreach (var item in changes)
                {
                    // Do not let the WinFsp binding truncate a path.
                    int length = item.FileName.Length;
                    if (length > 2048 || pending.Count == MaxCount || chars + length > MaxChars)
                    {
                        incomplete = true;
                        continue;
                    }
                    chars += length;
                    pending.Enqueue(item);
                }
                StartWorker();
            }
        }

        internal void Renamed(string from, string to)
        {
            lock (sync)
            {
                for (int i = pending.Count; i > 0; i--)
                {
                    var item = pending.Dequeue();
                    if (item.FileName.Equals(from, StringComparison.OrdinalIgnoreCase) ||
                        item.FileName.Equals(to, StringComparison.OrdinalIgnoreCase))
                        chars -= item.FileName.Length;
                    else pending.Enqueue(item);
                }
            }
        }

        // Only take a batch after Begin excludes renames. While waiting,
        // even the first item can still be invalidated by a successful move.
        NotifyInfo[] TakeBatch()
        {
            lock (sync)
            {
                int count = 0, bytes = 0;
                foreach (var item in pending)
                {
                    bytes += 24 + item.FileName.Length * 2; // includes header and alignment allowance
                    if (bytes > MaxBytes) break;
                    if (++count == MaxBatch) break;
                }
                var batch = new NotifyInfo[count];
                for (int i = 0; i < count; i++)
                {
                    batch[i] = pending.Dequeue();
                    chars -= batch[i].FileName.Length;
                }
                return batch;
            }
        }

        async Task Drain()
        {
            int delay = 20;
            while (true)
            {
                lock (sync)
                {
                    if (pending.Count == 0)
                    {
                        if (pending.Capacity > 4096) pending.TrimExcess();
                        running = false;
                        return;
                    }
                }
                int status;
                try { status = begin(); }
                catch (Exception) { Fail(false); return; }
                if (status == FileSystemBase.STATUS_CANT_WAIT)
                {
                    try { await Task.Delay(delay, stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    delay = Math.Min(200, delay * 2);
                    continue;
                }
                if (status != 0) { Fail(false); return; }
                delay = 20;
                bool ended = false;
                try
                {
                    var batch = TakeBatch();
                    if (batch.Length != 0 && send(batch) != 0) incomplete = true;
                }
                catch (Exception) { incomplete = true; } // delivery unknown, never replay
                finally
                {
                    try { ended = end() == 0; }
                    catch (Exception) { ended = false; }
                }
                // After a failed End the state of the driver's lock is unknown.
                if (!ended) { Fail(true); return; }
            }
        }

        void Fail(bool disable)
        {
            lock (sync)
            {
                incomplete = true;
                broken = disable;
                running = false;
                pending.Clear();
                chars = 0;
            }
        }

        public void Dispose()
        {
            Task last;
            bool cancel;
            lock (sync)
            {
                cancel = !stopped;
                stopped = true;
                pending.Clear();
                chars = 0;
                last = worker;
            }
            if (cancel) stop.Cancel();
            last.GetAwaiter().GetResult();
            if (cancel) stop.Dispose();
        }
    }

    internal const string CloseWriter = "편집 중인 파일을 닫은 뒤 연결을 끊으세요.";
    internal const string PendingOperation = "파일 처리 중입니다. 잠시 후 다시 종료하세요.";
    public void ReserveQuit() => volume?.ReserveQuit();
    public void CancelQuit() => volume?.CancelQuit();
    public bool WaitingForClose => volume?.WaitingForClose == true;
    public bool CanCancelWrites => volume?.CanCancelWrites == true && Attached;
    public void CancelWrites() => volume?.CancelWrites();
    public void CheckRetention() => volume?.StartMaintenance();

    public void Detach()
    {
        if (host == null) return;
        if (!volume!.BeginStop()) throw new IOException(volume.CanCancelWrites ? PendingOperation : CloseWriter);
        Pause();
        notifications?.Dispose();
        notifications = null;
        host.Unmount();
        host.Dispose();
        host = null;
        volume.ReleaseReads();
    }

    public void Dispose()
    {
        Detach();
        Pause();
        reader?.Dispose();
    }

    internal sealed partial class EditVolume(string stage, string history, Receipts? receipts, Func<string, Entry[]> list,
        Func<string, long, CancellationToken, Downloaded?> fetch, Profile p, bool streamReads = false) : DriveVolume(stage, "", history, receipts, list,
            (name, size) => fetch(name, size, CancellationToken.None),
            _ => throw new IOException("PC 편집 연결에서 서버 폴더 생성은 지원하지 않습니다."),
            () => { }, p.DirTime * 1000L, (long)p.SizeGB << 30, streamReads)
    {
        readonly DriveInfo disk = new(Path.GetPathRoot(stage)!);
        public required Action<Fsp.Interop.NotifyInfo[]> ReportChanges { get; init; }
        public Action<string, string>? ReportRename { get; init; }
        readonly Dictionary<string, Dictionary<string, Entry>> snapshots = new(StringComparer.OrdinalIgnoreCase);

        readonly Dictionary<string, (Entry Entry, string Hash)> observations = new(StringComparer.Ordinal);

        protected override void Observed(Entry entry, string hash)
        {
            // Equal SFTP timestamps and lengths do not prove equal contents.
            // Only signal this case after reading actual bytes.
            if (observations.TryGetValue(entry.Name, out var prior) && prior.Entry == entry)
            {
                // Keep sharing the original hash when a new download agrees.
                if (prior.Hash == hash) return;
                ReportChanges([new()
                {
                    FileName = @"\" + entry.Name,
                    Action = Fsp.Interop.NotifyAction.Modified,
                    Filter = Fsp.Interop.NotifyFilter.ChangeLastWrite
                }]);
            }
            observations[entry.Name] = (entry, hash);
        }

        protected override void RemovedDescendant(string name)
        {
            ForgetSnapshots(name);
            observations.Remove(name);
        }

        // An outage can retire the directory cache before a later successful
        // listing confirms removal. Walk the last known snapshots in that case.
        void ForgetSnapshots(string dir)
        {
            if (!snapshots.Remove(dir, out var previous)) return;
            var pending = new Stack<Dictionary<string, Entry>>();
            pending.Push(previous);
            while (pending.TryPop(out var children))
                foreach (var entry in children.Values)
                {
                    observations.Remove(entry.Name);
                    if (entry.Directory && snapshots.Remove(entry.Name, out var nested))
                        pending.Push(nested);
                }
        }

        protected override void Listed(string dir, Dictionary<string, Entry> batch, HashSet<string> localNames)
        {
            snapshots.TryGetValue(dir, out var previous);
            snapshots[dir] = batch;
            if (previous == null) return;
            List<NotifyInfo> changes = [];
            void Record(NotifyInfo item)
            {
                changes.Add(item);
                if (changes.Count < 512) return;
                ReportChanges(changes.ToArray());
                changes.Clear();
            }
            void Add(Entry entry, Fsp.Interop.NotifyAction action) => Record(new()
            {
                FileName = @"\" + entry.Name,
                Action = action,
                Filter = entry.Directory ? Fsp.Interop.NotifyFilter.ChangeDirName : Fsp.Interop.NotifyFilter.ChangeFileName
            });
            // SFTP listings do not prove a rename. Report removals before additions.
            foreach (var (name, old) in previous)
            {
                if (localNames.Contains(name)) continue;
                if (batch.TryGetValue(name, out var current) && old.Name == current.Name &&
                    old.Directory == current.Directory)
                {
                    if (!old.Directory && (current.Size != old.Size || current.LastWrite != old.LastWrite))
                        Record(new()
                        {
                            FileName = @"\" + current.Name,
                            Action = Fsp.Interop.NotifyAction.Modified,
                            Filter = Fsp.Interop.NotifyFilter.ChangeLastWrite |
                                (current.Size == old.Size ? Fsp.Interop.NotifyFilter.None : Fsp.Interop.NotifyFilter.ChangeSize)
                        });
                    continue;
                }
                observations.Remove(old.Name);
                Add(old, Fsp.Interop.NotifyAction.Removed);
                if (old.Directory) ForgetSnapshots(name);
            }
            foreach (var (name, current) in batch)
            {
                if (localNames.Contains(name)) continue;
                if (previous.TryGetValue(name, out var old) && old.Name == current.Name &&
                    old.Directory == current.Directory) continue;
                Add(current, Fsp.Interop.NotifyAction.Added);
            }
            TrimSparse(observations);
            TrimSparse(snapshots);
            if (changes.Count != 0) ReportChanges(changes.ToArray());
        }
        // WinFsp fine-grained dispatch. All mutable filesystem state stays
        // under gate. Downloads and private preview copies can release it.
        readonly object gate = new();
        int opening;
        readonly SemaphoreSlim slots = new(4, 4);
        readonly Dictionary<(long, string), Lazy<byte[]>> pending = [];
        internal Func<CancellationToken>? ReadToken { get; init; }
        internal Func<string, long, CancellationToken, byte[]>? FetchInSession { get; init; }
        protected override bool CanReadSmall => FetchInSession != null || base.CanReadSmall;

        protected override byte[] ReadSmall(string name, long size, long generation)
        {
            var key = (generation, name);
            if (!pending.TryGetValue(key, out var read))
            {
                // Capture before releasing gate. A queued request must never
                // borrow a new session after a pause and reconnect.
                var cancel = ReadToken?.Invoke() ?? default;
                pending[key] = read = new(() =>
                {
                    slots.Wait(cancel);
                    try
                    {
                        lock (gate)
                        {
                            cancel.ThrowIfCancellationRequested();
                            if (stopping) throw new IOException("연결 종료 중");
                            if (!ReadCurrent(generation)) throw new Reader.RevisionChanged();
                        }
                        return FetchInSession != null ? FetchInSession(name, size, cancel) : FetchSmall(name, size);
                    }
                    finally { slots.Release(); }
                });
            }
            opening++;
            Monitor.Exit(gate);
            byte[] data;
            try { data = read.Value; }
            finally
            {
                Monitor.Enter(gate);
                opening--;
                if (pending.GetValueOrDefault(key) == read) pending.Remove(key);
            }
            if (stopping) throw new IOException("연결 종료 중");
            return data;
        }

        // Only one disk download at a time. Waiters release gate so writes
        // on existing handles and local directory queries can still run.
        readonly object downloadGate = new();
        CancellationTokenSource? currentDownload;
        public void RefreshListing()
        {
            CancellationTokenSource? obsolete;
            lock (downloadGate)
            {
                RequestRefresh();
                obsolete = currentDownload;
                currentDownload = null;
            }
            // Ownership transfers to the refresher. The dispatcher never
            // disposes the source while its cancellation callbacks are running.
            if (obsolete != null)
                using (obsolete) obsolete.Cancel();
        }

        bool downloading;
        int copying;
        bool cleaning;
        readonly Queue<string> retired = new();
        protected override bool DiskReadActive => downloading || copying != 0 || cleaning;
        protected override void RetireListingRead(string path) => retired.Enqueue(path);

#if DK_DEVELOPMENT
        internal Action? BeforeRetiredHash { get; init; }
#endif
#if DK_DEVELOPMENT
        internal Action<string, uint, uint, int>? TraceOpen { get; init; }
#endif
        protected override bool VerifyRetired(FileStream file, string expected) =>
            VerifyOutsideGate(() =>
            {
#if DK_DEVELOPMENT
                BeforeRetiredHash?.Invoke();
#endif
                return base.VerifyRetired(file, expected);
            });

        // Listing updates detach reads under gate. Only hash them once the
        // callback has finished mutating the listing. Charges stay live until
        // deletion succeeds and the last handle has closed.
        void DrainReads(long size = -1, int copies = 1, Func<bool>? needed = null)
        {
            if (cleaning || (retired.Count == 0 && size < 0)) return;
            cleaning = true;
            try
            {
                if (needed != null) BeginReclaim();
                while (!stopping && retired.Count >= MinBatch) RetireBatch(retired, RunCleanup);
                while (!stopping && retired.TryDequeue(out var path)) Retire(path, outsideGate: true);
                if (needed != null && needed()) ReclaimForDownload(size, copies, needed, RunCleanup);
                TrimReadTables();
                if (retired.Capacity >= 4096 && retired.Count <= retired.Capacity / 4) retired.TrimExcess();
            }
            finally
            {
                cleaning = false;
                Monitor.PulseAll(gate);
            }
        }

        void RunCleanup(Action work)
        {
            opening++;
            Monitor.Exit(gate);
            try
            {
#if DK_DEVELOPMENT
                BeforeRetiredHash?.Invoke();
#endif
                work();
            }
            finally
            {
                Monitor.Enter(gate);
                opening--;
            }
        }

        internal override void ReleaseReads()
        {
            // The dispatcher has stopped. No volume gate is held here.
            base.ReleaseReads(retired);
        }

        protected override bool VerifyRead(FileStream input, string expected) =>
            VerifyOutsideGate(() => base.VerifyRead(input, expected));

        protected override bool CopyVerified(FileStream input, FileStream output, string expected, long length) =>
            VerifyOutsideGate(() => base.CopyVerified(input, output, expected, length));

        internal Func<string, string, CancellationToken, SftpEditBase?>? CaptureBase { get; init; }

        protected override SftpEditBase? CaptureOriginal(string name, string digest)
        {
            if (p.ReadOnly || CaptureBase == null) return null;
            CancellationToken token;
            try { token = ReadToken?.Invoke() ?? default; }
            catch (IOException) { return null; }
            var evidence = VerifyOutsideGate(() =>
            {
                try
                {
                    slots.Wait(token);
                    try { return CaptureBase(name, digest, token); }
                    finally { slots.Release(); }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
            });
            return token.IsCancellationRequested ? null : evidence;
        }

        T VerifyOutsideGate<T>(Func<T> verify)
        {
            opening++;
            copying++;
            Monitor.Exit(gate);
            T valid;
            try { valid = verify(); }
            finally
            {
                Monitor.Enter(gate);
                copying--;
                opening--;
            }
            if (stopping) throw new IOException("연결 종료 중");
            return valid;
        }

        protected override Downloaded? ReadDisk(string name, long size, int copies, Func<bool> needed)
        {
            opening++;
            try
            {
                while ((downloading || cleaning) && !stopping) Monitor.Wait(gate);
                if (stopping) throw new IOException("연결 종료 중");
                if (!needed()) return null;
                DrainReads(size, copies, () => !stopping && needed());
                if (stopping) throw new IOException("연결 종료 중");
                if (!needed()) return null;
                RequireSpace(size, copies, retriesChecked: true);
                CancellationTokenSource download;
                CancellationToken refresh;
                lock (downloadGate)
                {
                    if (!needed()) return null;
                    currentDownload = download = new();
                    refresh = download.Token;
                }
                DownloadingBytes = checked(Charge(size) * copies);
                downloading = true;
                Monitor.Exit(gate);
                Downloaded? copy;
                try { copy = fetch(name, size, refresh); }
                finally
                {
                    Monitor.Enter(gate);
                    lock (downloadGate)
                    {
                        if (currentDownload == download)
                        {
                            currentDownload = null;
                            download.Dispose();
                        }
                    }
                    DownloadingBytes = 0;
                    downloading = false;
                    Monitor.PulseAll(gate);
                }
                if (!stopping) return copy;
                if (copy != null) Retire(copy.Path);
                throw new IOException("연결 종료 중");
            }
            finally { opening--; }
        }

        public override int GetSecurityByName(string raw, out uint attrs, ref byte[] data)
        {
            lock (gate)
            {
                try { return base.GetSecurityByName(raw, out attrs, ref data); }
                finally { DrainReads(); }
            }
        }
        public override int GetDirInfoByName(object n, object d, string name, out string? normalized, out Info info)
        {
            lock (gate)
            {
                try { return base.GetDirInfoByName(n, d, name, out normalized, out info); }
                finally { DrainReads(); }
            }
        }
        public override bool ReadDirectoryEntry(object n, object d, string pattern, string marker, ref object context, out string leaf, out Info info)
        {
            lock (gate)
            {
                try { return base.ReadDirectoryEntry(n, d, pattern, marker, ref context, out leaf, out info); }
                finally { DrainReads(); }
            }
        }
        public override int GetFileInfo(object n, object d, out Info info)
        {
            lock (gate) return base.GetFileInfo(n, d, out info);
        }
        public override int Overwrite(object n, object d, uint a, bool replace, ulong size, out Info info)
        {
            lock (gate)
            {
                int status = STATUS_IO_DEVICE_ERROR;
                try { return status = base.Overwrite(n, d, a, replace, size, out info); }
                finally { if (status != 0) FailedWrite(n, d); }
            }
        }
        public override int Read(object n, object d, IntPtr buf, ulong offset, uint len, out uint bytes)
        {
            if (d is Reader.RemoteRead)
            {
                try { return base.Read(n, d, buf, offset, len, out bytes); }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
                {
                    RequestRefresh();
                    bytes = 0;
                    return STATUS_IO_DEVICE_ERROR;
                }
            }
            lock (gate) return base.Read(n, d, buf, offset, len, out bytes);
        }
        public override int Write(object n, object d, IntPtr buf, ulong offset, uint len, bool append, bool constrained, out uint bytes, out Info info)
        {
            lock (gate)
            {
                int status = STATUS_IO_DEVICE_ERROR;
                try { return status = base.Write(n, d, buf, offset, len, append, constrained, out bytes, out info); }
                finally { if (status != 0) FailedWrite(n, d); }
            }
        }
        public override int SetFileSize(object n, object d, ulong size, bool allocation, out Info info)
        {
            lock (gate)
            {
                int status = STATUS_IO_DEVICE_ERROR;
                try { return status = base.SetFileSize(n, d, size, allocation, out info); }
                finally { if (status != 0) FailedWrite(n, d); }
            }
        }
        public override int Flush(object n, object d, out Info info)
        {
            lock (gate)
            {
                int status = STATUS_IO_DEVICE_ERROR;
                try { return status = base.Flush(n, d, out info); }
                finally { if (status != 0) FailedWrite(n, d); }
            }
        }
        readonly HashSet<FileStream> active = [];
        readonly Dictionary<string, int> directories = new(StringComparer.OrdinalIgnoreCase);
        long nextWatch;
        public bool WatchDue
        {
            get
            {
                // The UI timer must not wait behind a network read.
                if (!Monitor.TryEnter(gate)) return false;
                try
                {
                    // Reopening a cached folder must not restart its lifetime.
                    // Keep the earlier watch deadline if another folder renewed the cache.
                    return !stopping && !quitPending && opening == 0 && !DiskReadActive && directories.Count != 0 &&
                        Environment.TickCount64 >= Math.Min(nextWatch, ListingDeadline);
                }
                finally { Monitor.Exit(gate); }
            }
        }

        internal bool PollDirectories(CancellationToken session = default)
        {
            lock (gate)
            {
                if (stopping || quitPending || directories.Count == 0) return true;
                if (session.IsCancellationRequested) return false;
                BeginWatch();
                nextWatch = ListingDeadline;
                if (Offline) return false;
                opening++;
                try
                {
                    foreach (string path in directories.Keys.ToArray())
                    {
                        while (directories.ContainsKey(path) && PendingWatch(path) is string dir)
                        {
                            // A slow server must not hold up existing local
                            // handles. Only the fetch runs outside the gate.
                            long version = ListingGeneration;
                            if (session.IsCancellationRequested) return false;
                            if (!ReadCurrent(version))
                            {
                                nextWatch = Environment.TickCount64;
                                return true;
                            }
                            Entry[]? listing;
                            Monitor.Exit(gate);
                            try { listing = FetchWatch(dir); }
                            // Decoding a malformed JSON string can fail after parsing.
                            catch (Exception e) when (ReadFailed(e) || e is UnauthorizedAccessException or InvalidOperationException)
                            {
                                listing = null;
                            }
                            finally { Monitor.Enter(gate); }
                            if (session.IsCancellationRequested || Offline) return false;
                            if (stopping || quitPending) return true;
                            if (!ReadCurrent(version))
                            {
                                // Discard both stale errors and stale results.
                                // Give other watched paths a turn even if a
                                // foreground lookup renewed the listing.
                                nextWatch = Environment.TickCount64;
                                break;
                            }
                            if (!directories.ContainsKey(path) || PendingWatch(path) != dir) continue;
                            if (listing == null)
                            {
                                ListingFailed();
                                return false;
                            }
                            ApplyWatch(dir, listing);
                        }
                    }
                    return true;
                }
                catch (IOException) { return false; }
                finally { opening--; DrainReads(); }
            }
        }

        int openFiles;
        bool stopping;
        volatile bool quitPending;

        // Reserve all editing volumes before detaching the first one. A new
        // write handle must not slip in between the check and the unmount.
        public void ReserveQuit()
        {
            if (!Monitor.TryEnter(gate)) throw new IOException(PendingOperation);
            try
            {
                if (active.Count != 0) throw new IOException(CloseWriter);
                if (opening != 0 || busyPaths.Count != 0 || trimming) throw new IOException(PendingOperation);
                quitPending = true;
            }
            finally { Monitor.Exit(gate); }
        }

        public void CancelQuit() => quitPending = false;

        public bool WaitingForClose
        {
            get
            {
                if (!Monitor.TryEnter(gate)) return true;
                try { return active.Count != 0 || busyPaths.Count != 0 || trimming; }
                finally { Monitor.Exit(gate); }
            }
        }
        public volatile bool Edited;

        // A failed bridge may be replaced only between opens. Never wait on
        // the UI thread for a callback that is still reading the network.
        public bool TryReserveReconnect()
        {
            if (!Monitor.TryEnter(gate)) return false;
            try
            {
                if (stopping || opening != 0 || Edited || Failed || openFiles != 0 || active.Count != 0 || busyPaths.Count != 0 || trimming) return false;
                stopping = true;
                return true;
            }
            finally { Monitor.Exit(gate); }
        }

        public bool BeginStop()
        {
            // The last confirmation can be followed immediately by a short
            // retention pass. Let it finish outside the lock, then recheck
            // writers and queued paths before accepting a disconnect.
            for (int attempt = 0; ; attempt++)
            {
                if (!Monitor.TryEnter(gate, 20)) return false;
                try
                {
                    if (active.Count != 0 || busyPaths.Count != 0) return false;
                    if (!trimming)
                    {
                        stopping = true;
                        // Pausing reads during a normal detach must not look like a
                        // cancelled transfer in the final status.
                        linkedSession?.Dispose();
                        return true;
                    }
                }
                finally { Monitor.Exit(gate); }
                if (attempt != 0 || !SpinWait.SpinUntil(() => !trimming, 250)) return false;
            }
        }

        public override int GetVolumeInfo(out Fsp.Interop.VolumeInfo info)
        {
            info = default;
            info.TotalSize = (ulong)disk.TotalSize;
            info.FreeSize = (ulong)disk.AvailableFreeSpace;
            info.SetVolumeLabel(p.Name.Length > 32 ? p.Name[..32] : p.Name);
            return 0;
        }

        internal Func<string, CancellationToken, Reader.RemoteRead>? OpenRemote { get; init; }
        protected override Reader.RemoteRead? OpenStream(string name)
        {
            if (OpenRemote == null) throw new IOException("Reader unavailable");
            var token = ReadToken!();
            Reader.RemoteRead? stream = null;
            try
            {
                VerifyOutsideGate(() => stream = OpenRemote(name, token));
                token.ThrowIfCancellationRequested();
                return stream;
            }
            catch { stream?.Dispose(); throw; }
        }

        readonly HashSet<string> preparing = new(StringComparer.OrdinalIgnoreCase);
        public override int Open(string raw, uint opts, uint access, out object? n, out object? d, out Info info, out string? normal)
        {
            lock (gate)
            {
                // ReplaceFile opens the old file for deletion and data writes before
                // moving it aside. The PC overlay cannot commit that multi-step swap.
                // Reject this open before creating a preview or moving the old edit.
                const uint openReparsePoint = 0x00200000;
                const uint deleteAndWrite = (uint)(System.Security.AccessControl.FileSystemRights.Delete |
                    System.Security.AccessControl.FileSystemRights.WriteData);
                // Windows 11 retries without WriteData after ACCESS_DENIED.
                // Match only the observed non-directory retry, not ordinary rename opens.
                const uint retryOptions = 0x01200060;
                const uint retryRights = 0x00130088;
                // Delete-on-close bypasses CanDelete. Explorer would hide a file we retained.
                if ((opts & FILE_DELETE_ON_CLOSE) != 0 ||
                    ((opts & openReparsePoint) != 0 && (access & deleteAndWrite) == deleteAndWrite) ||
                    (opts == retryOptions && access == retryRights))
                {
#if DK_DEVELOPMENT
                    TraceOpen?.Invoke(raw, opts, access, STATUS_ACCESS_DENIED);
#endif
                    n = d = normal = null; info = default; return STATUS_ACCESS_DENIED;
                }
                // Two write opens of the same file must share one verified preview.
                // Serialize preparation only, never the lifetime of a writer.
                bool writer = (access & 6) != 0;
                if (BusyPath(raw) || (writer && Publish != null && SftpCreate.Reserved(raw)))
                { n = d = normal = null; info = default; return STATUS_SHARING_VIOLATION; }
                if (writer && preparing.Contains(raw))
                {
                    opening++;
                    try { while (!stopping && preparing.Contains(raw)) Monitor.Wait(gate); }
                    finally { opening--; }
                }
                if (stopping || (quitPending && writer) || BusyPath(raw))
                { n = d = normal = null; info = default; return STATUS_DEVICE_NOT_READY; }
                int status;
                if (writer) preparing.Add(raw);
                try { status = base.Open(raw, opts, access, out n, out d, out info, out normal); }
                finally
                {
                    if (writer)
                    {
                        preparing.Remove(raw);
                        Monitor.PulseAll(gate);
                    }
                }
#if DK_DEVELOPMENT
                TraceOpen?.Invoke(raw, opts, access, status);
#endif
                if (status == 0 && d == null && (access & 1) != 0)
                {
                    // FILE_LIST_DIRECTORY is also requested by directory watchers.
                    d = normal;
                    if (directories.Count == 0) nextWatch = ListingDeadline;
                    directories[normal] = directories.GetValueOrDefault(normal) + 1;
                }
                if (status == 0 && ChangeFolder != null)
                    folderHandles[n!] = (normal![1..], folderHandles.GetValueOrDefault(n!).Count + 1);
                if (status == 0 && d is FileStream or byte[] or AttributesOnly or Reader.RemoteRead) openFiles++;
                if (status == 0 && d is FileStream { CanWrite: true } stream) active.Add(stream);
                if (Publish != null && status == 0 && d is FileStream { CanWrite: true } writerFile)
                {
                    writers.Add(writerFile, n);
                    writerCounts[n] = writerCounts.GetValueOrDefault(n) + 1;
                }
                DrainReads();
                return status;
            }
        }
        public override int Create(string raw, uint opts, uint access, uint attrs, byte[] security, ulong alloc,
            out object? n, out object? d, out Info info, out string? normal)
        {
            lock (gate)
            {
                if (stopping || quitPending || BusyPath(raw) || (Publish != null && SftpCreate.Reserved(raw)) ||
                    (opts & FILE_DELETE_ON_CLOSE) != 0 ||
                    ((opts & FILE_DIRECTORY_FILE) == 0 && (access & 6) == 0))
                { n = d = normal = null; info = default; return STATUS_ACCESS_DENIED; }
                if ((opts & FILE_DIRECTORY_FILE) != 0)
                {
                    n = d = normal = null;
                    info = default;
                    int status = MutateFolder(null, null, raw);
                    return status == 0 ? Open(raw, opts, access, out n, out d, out info, out normal) : status;
                }
                try { return base.Create(raw, opts, access, attrs, security, alloc, out n, out d, out info, out normal); }
                finally { DrainReads(); }
            }
        }
        public override void Cleanup(object n, object d, string raw, uint flags)
        {
            lock (gate)
            {
                if ((flags & CleanupDelete) != 0) SuppressPartial(n);
                try { base.Cleanup(n, d, raw, flags); }
                finally { if (d is FileStream file) active.Remove(file); }
                if ((flags & CleanupDelete) != 0)
                {
                    if (IsFolder(n)) CommitFolderDelete(n);
                    else if (PrepareMove != null) CommitDelete(n);
                }
            }
        }
        public override void Close(object n, object d)
        {
            if (d is Reader.RemoteRead stream) stream.Dispose();
            lock (gate)
            {
                if (folderHandles.TryGetValue(n, out var held))
                {
                    if (held.Count > 1) folderHandles[n] = (held.Name, held.Count - 1);
                    else { folderHandles.Remove(n); folderDeletes.Remove(n); }
                }
                if (d is string path && --directories[path] == 0) directories.Remove(path);
                if (d is FileStream or byte[] or AttributesOnly or Reader.RemoteRead) openFiles--;
                if (d is FileStream file) active.Remove(file);
                base.Close(n, d);
                if (Publish != null && d is FileStream) Closed(n, d);
            }
        }
        public override int Rename(object n, object d, string from, string to, bool replace)
        {
            lock (gate)
            {
                if (stopping || quitPending) return STATUS_DEVICE_NOT_READY;
                // Open releases gate while fetching the writer's initial bytes.
                // Do not replace its path before it joins the node's Writers.
                if (preparing.Contains(from) || preparing.Contains(to)) return STATUS_SHARING_VIOLATION;
                int status = IsFolder(n) ? MutateFolder(n, from, to)
                    : PrepareMove == null ? base.Rename(n, d, from, to, replace)
                    : MoveServer(n, from, to, replace);
                if (status == 0)
                {
                    // Windows already saw the move. A server entry uncovered
                    // on the next listing must generate a separate addition.
                    string source = from.TrimStart(Path.DirectorySeparatorChar);
                    if (snapshots.TryGetValue(Path.GetDirectoryName(source) ?? "", out var snapshot) &&
                        snapshot.Remove(source, out var old))
                        observations.Remove(old.Name);
                    ReportRename?.Invoke(from, to);
                }
                DrainReads();
                return status;
            }
        }
        protected override void Staged() => Edited = true;
    }
}
