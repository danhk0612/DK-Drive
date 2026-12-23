namespace DKDrive;

// Exists only for one explicitly approved connection. No startup replay.
internal sealed class ExplorerWrites(MountPlan plan, Profile profile, string secret, ServerIdentity pin)
{
    internal VerifiedRetention Retention { get; } = new(plan, profile);
    internal bool Publish(string name, byte[] digest, CancellationToken token, NewFileObservation.Batch batch) =>
        ExplorerSave.Publish(plan, profile, secret, pin, name, digest, Retention, token, batch);

    internal bool Folder(SftpFolderActions.Request request, CancellationToken token) =>
        SftpFolderActions.Apply(plan, profile, secret, pin, request, token);

    internal Func<bool> Prepare(string source, string? destination, string digest, CancellationToken token)
    {
        var store = new SftpFileActions(plan, profile);
        var preview = store.Preview(secret, source, destination, token, pin, digest);
        return () => store.Apply(preview, secret, token).Status == SftpFileActions.State.Moved;
    }
}

sealed partial class PcDrive
{
    internal sealed partial class EditVolume
    {
        internal Func<string, byte[], CancellationToken, NewFileObservation.Batch, bool>? Publish { get; init; }
        internal VerifiedRetention? Retention { get; init; }
        internal Func<string, string?, string, CancellationToken, Func<bool>>? PrepareMove { get; init; }
        readonly Dictionary<FileStream, object> writers = [];
        readonly Dictionary<object, int> writerCounts = [];
        readonly Dictionary<object, (string Name, byte[] Digest, CancellationToken Token)> sealedEdits = [];
        readonly HashSet<string> busyPaths = new(StringComparer.OrdinalIgnoreCase);
        readonly SemaphoreSlim publishing = new(1);
        readonly CancellationTokenSource writeStop = new();
        CancellationTokenSource? linkedSession;
        CancellationToken WriteToken() =>
            (linkedSession ??= CancellationTokenSource.CreateLinkedTokenSource(writeStop.Token,
                ReadToken?.Invoke() ?? default)).Token;
        internal bool CanCancelWrites => Publish != null && !writeStop.IsCancellationRequested &&
            linkedSession?.IsCancellationRequested != true;
        internal void CancelWrites()
        {
            if (!CanCancelWrites) return;
            review = true;
            _ = writeStop.CancelAsync();
            // A running SFTP call can be waiting for its I/O timeout. Release
            // unrelated pending paths without waiting for that call or the UI.
            _ = Task.Run(() =>
            {
                while (true)
                {
                    lock (gate)
                    {
                        if (!queue.TryDequeue(out var item)) return;
                        FinishWork(item, false);
                    }
                }
            });
        }
        sealed record Work(string Name, CancellationToken Token, Func<CancellationToken, NewFileObservation.Batch, bool> Apply, object? WriterNode)
        {
            internal CancellationTokenSource? Active;
            internal bool Suppressed;
        }
        readonly Queue<Work> queue = new();
        readonly Dictionary<object, Work> submissions = [];
        bool worker;
        long nextMaintenance;
        CancellationTokenSource? trimStop;
        volatile bool trimming;
        volatile bool retentionDeferred;
        volatile string? retentionUsage;
        volatile bool review;
        volatile int pendingWrites;
        volatile bool unsupportedServer;
        internal string? ExplorerStatus => Publish == null ? null :
            !CanCancelWrites ? pendingWrites > 0
                ? $"탐색기 반영 확인 필요 · 중지 중 · 남은 경로 {pendingWrites}개"
                : unsupportedServer ? "탐색기 반영 확인 필요 · 서버 이름 보호 또는 권한 확인 불가 · 자동 전송 중지 · PC 사본 확인"
                : "탐색기 반영 확인 필요 · 자동 전송 중지 · PC 사본 확인" :
            pendingWrites > 0 ? $"탐색기 서버 반영 중 · 처리 경로 {pendingWrites}개" + (review ? " · 복구 확인 필요" : "") :
            review || Failed ? "탐색기 반영 확인 필요 · 복구 및 파일 작업 기록 확인" :
            trimming ? "탐색기 · 전송 완료 사본 확인 중" :
            LastSpaceIssue == SpaceIssue.Cache ? "탐색기 · " + CacheWarning :
            LastSpaceIssue == SpaceIssue.Disk ? "탐색기 · " + DiskWarning :
            retentionDeferred ? "탐색기 · 전송 완료 사본 정리 보류" + retentionUsage :
            "탐색기 서버 반영 모드" + retentionUsage;

        bool BusyPath(string raw) => busyPaths.Count != 0 && (busyPaths.Contains(raw.TrimStart('\\')) ||
            Inside(raw, changingFrom) || Inside(raw, changingTo));
        void FailedWrite(object node, object descriptor)
        {
            if (Publish == null || descriptor is not FileStream writer || !writers.ContainsKey(writer)) return;
            MarkFailedWrite(node);
            review = true;
        }

        void SuppressPartial(object node)
        {
            // A separate handle can report deletion after the last writer has
            // closed. A reused path must never cancel another node's save.
            if (submissions.TryGetValue(node, out var submitted))
            {
                review = submitted.Suppressed = true;
                if (submitted.Active != null) _ = submitted.Active.CancelAsync();
                return;
            }
            if (Publish == null || !writerCounts.ContainsKey(node)) return;
            MarkFailedWrite(node);
            review = true;
            if (!sealedEdits.Remove(node, out var edit)) return;
            try { RetireReceipt(edit.Name); }
            finally { Release(edit.Name); }
        }

        protected override byte[] SealReceipt(string name, FileStream file, string? baseline, SftpEditBase? evidence)
        {
            if (Publish == null) return base.SealReceipt(name, file, baseline, evidence);
            Reserve(name);
            try { return VerifyOutsideGate(() => base.SealReceipt(name, file, baseline, evidence)); }
            finally { Release(name); }
        }
        void Reserve(string name)
        {
            busyPaths.Add(name);
            pendingWrites = busyPaths.Count;
        }
        void Release(string name)
        {
            busyPaths.Remove(name);
            pendingWrites = busyPaths.Count;
        }

        protected override void Saved(object node, string name, byte[] digest, bool eligible)
        {
            if (Publish == null) return;
            if (!eligible || !CanCancelWrites || Offline || p.ReadOnly || SftpCreate.Reserved(name))
            { review = true; return; }
            try
            {
                sealedEdits.Add(node, (name, digest, WriteToken()));
                Reserve(name);
            }
            catch (IOException) { review = true; }
        }

        // Cleanup seals while the writer is still open. Only the last Close can
        // safely acquire the deny-write handle required by the transfer store.
        void Closed(object node, object file)
        {
            if (!writers.Remove((FileStream)file) || --writerCounts[node] != 0) return;
            writerCounts.Remove(node);
            if (!sealedEdits.Remove(node, out var edit)) return;
            RunBackground(edit.Name, edit.Token, (token, batch) => Publish!(edit.Name, edit.Digest, token, batch), node);
        }

        void RunBackground(string name, CancellationToken token, Func<CancellationToken, NewFileObservation.Batch, bool> work, object? writerNode)
        {
            var entry = new Work(name, token, work, writerNode);
            if (writerNode != null) submissions.Add(writerNode, entry);
            if (!CanCancelWrites || token.IsCancellationRequested)
            {
                FinishWork(entry, false);
                return;
            }
            queue.Enqueue(entry);
            if (trimStop != null) _ = trimStop.CancelAsync();
            StartWorker();
        }

        internal void StartMaintenance()
        {
            if (Retention == null || !CanCancelWrites || !Monitor.TryEnter(gate)) return;
            try
            {
                if (!stopping && !quitPending && !worker && Environment.TickCount64 >= nextMaintenance)
                    StartWorker();
            }
            finally { Monitor.Exit(gate); }
        }

        void StartWorker()
        {
            if (worker) return;
            worker = true;
            _ = Task.Run(ProcessQueue);
        }

        void ProcessQueue()
        {
            using var batch = new NewFileObservation.Batch();
            bool due = true;
            while (true)
            {
                Work? entry;
                lock (gate)
                {
                    if (!queue.TryDequeue(out entry))
                    {
                        if (!due || Retention == null || !CanCancelWrites || stopping || quitPending)
                        { worker = false; return; }
                        trimStop = CancellationTokenSource.CreateLinkedTokenSource(writeStop.Token);
                        trimming = true;
                    }
                    else if (entry.Suppressed)
                    {
                        FinishWork(entry, false);
                        continue;
                    }
                    else if (entry.WriterNode != null)
                        entry.Active = CancellationTokenSource.CreateLinkedTokenSource(entry.Token);
                }
                if (entry == null)
                {
                    due = false;
                    try
                    {
                        batch.Reset();
                        Retention!.Trim(trimStop!.Token);
                        retentionDeferred = Retention.Deferred;
                        retentionUsage = $" · 중복본 {Retention.ManagedBytes / 1048576d:N1} MiB";
                    }
                    catch (OperationCanceledException) { due = true; }
                    catch (Exception) { retentionDeferred = true; }
                    finally
                    {
                        lock (gate)
                        {
                            trimStop!.Dispose();
                            trimStop = null;
                            nextMaintenance = Environment.TickCount64 + (retentionDeferred ? 30000 : 60000);
                            trimming = false;
                        }
                    }
                    continue;
                }
                var token = entry.Active?.Token ?? entry.Token;
                bool ok = false;
                try
                {
                    writeStop.Token.ThrowIfCancellationRequested();
                    publishing.Wait(token);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry.WriterNode == null) batch.Reset();
                        else batch.BeginFile();
                        ok = entry.Apply(token, batch);
                        due |= ok;
                    }
                    finally { publishing.Release(); }
                }
                catch (SftpCreate.Rejected ex) when (ex.StopAutomaticWrites)
                {
                    // Avoid repeating a failed server capability probe for every queued file.
                    unsupportedServer = true;
                    CancelWrites();
                }
                catch (Exception) { /* Keep the PC edit or journal for explicit review. */ }
                finally
                {
                    lock (gate) FinishWork(entry, ok);
                    if (!ok || token.IsCancellationRequested) batch.Reset();
                }
            }
        }

        void FinishWork(Work entry, bool ok)
        {
            string name = entry.Name;
            if (entry.WriterNode != null) submissions.Remove(entry.WriterNode);
            entry.Active?.Dispose();
            try
            {
                if (ok) Published(name);
                else
                {
                    review = true;
                    // Windows acknowledged removal. Report any surviving file as an addition.
                    string parent = Path.GetDirectoryName(name) ?? "";
                    if (entry.Suppressed) RetireReceipt(name);
                    if (entry.WriterNode == null && snapshots.TryGetValue(parent, out var snapshot))
                    {
                        EditableChildren(parent);
                        snapshot.Remove(name);
                        observations.Remove(name);
                    }
                    RequestRefresh();
                }
            }
            catch (Exception) { review = true; RequestRefresh(); }
            finally { Release(name); }
        }

        bool Available(string raw) => CanCancelWrites && !stopping && !quitPending && !Offline && !p.ReadOnly &&
            !preparing.Contains(raw) && !BusyPath(raw) && !SftpCreate.Reserved(raw);

        int MoveServer(object node, string from, string to, bool replace)
        {
            // Explorer sets ReplaceIfExists even for a move into an empty folder.
            // Accept that shape only as a no-clobber move. Never forward replacement
            // permission to the server or relax either destination check below.
            if (replace && (!string.Equals(Path.GetFileName(from), Path.GetFileName(to), StringComparison.Ordinal) ||
                string.Equals(Path.GetDirectoryName(from), Path.GetDirectoryName(to), StringComparison.OrdinalIgnoreCase)))
                return STATUS_ACCESS_DENIED;
            if (!Available(from) || !Available(to) || !to.StartsWith('\\') ||
                ServerSource(node, from, out var digest) is not { } source) return STATUS_ACCESS_DENIED;
            string destination = to[1..];
            if (Occupied(destination)) return STATUS_OBJECT_NAME_COLLISION;
            if (!publishing.Wait(0)) return STATUS_SHARING_VIOLATION;
            Reserve(source);
            Reserve(destination);
            try
            {
                var token = WriteToken();
                var apply = VerifyOutsideGate(() => PrepareMove!(source, destination, digest, token));
                if (ServerSource(node, from, out var current) != source || current != digest ||
                    Occupied(destination)) return STATUS_SHARING_VIOLATION;
                if (!VerifyOutsideGate(apply)) { review = true; return STATUS_IO_DEVICE_ERROR; }
                Published(source);
                return 0;
            }
            catch (Exception) { review = true; return STATUS_IO_DEVICE_ERROR; }
            finally
            {
                RequestRefresh();
                Release(source);
                Release(destination);
                publishing.Release();
            }
        }

        sealed record Removal(string Name, string Digest, CancellationToken Token, Func<bool> Apply);
        readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Removal> removals = new();

        public override int CanDelete(object n, object d, string raw)
        {
            lock (gate)
            {
                if (IsFolder(n)) return PrepareFolderDelete(n, raw);
                SuppressPartial(n);
                if (PrepareMove == null || !Available(raw) ||
                    ServerSource(n, raw, out var digest) is not { } name) return STATUS_ACCESS_DENIED;
                removals.Remove(n);
                Reserve(name);
                try
                {
                    var token = WriteToken();
                    var apply = VerifyOutsideGate(() => PrepareMove(name, null, digest, token));
                    if (ServerSource(n, raw, out var current) != name || current != digest)
                        return STATUS_SHARING_VIOLATION;
                    removals.Add(n, new(name, digest, token, apply));
                    return 0;
                }
                catch (Exception) { return STATUS_ACCESS_DENIED; }
                finally { Release(name); }
            }
        }

        // Windows may cancel disposition after CanDelete. CleanupDelete is the
        // commit signal and has no return status; surface failures separately.
        void CommitDelete(object node)
        {
            if (!removals.TryGetValue(node, out var request)) { review = true; return; }
            removals.Remove(node);
            string raw = @"\" + request.Name;
            if (!Available(raw) || ServerSource(node, raw, out var digest) != request.Name ||
                digest != request.Digest || request.Token.IsCancellationRequested)
            { review = true; RequestRefresh(); return; }
            Reserve(request.Name);
            RunBackground(request.Name, request.Token, (_, _) => request.Apply(), null);
        }
    }
}
