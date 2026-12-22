namespace DKDrive;

// Exists only for one explicitly approved connection. No startup replay.
internal sealed class ExplorerWrites(MountPlan plan, Profile profile, string secret, ServerIdentity pin)
{
    internal bool Publish(string name, byte[] digest, CancellationToken token) =>
        ExplorerSave.Publish(plan, profile, secret, pin, name, digest, token);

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
        internal Func<string, byte[], CancellationToken, bool>? Publish { get; init; }
        internal Func<string, string?, string, CancellationToken, Func<bool>>? PrepareMove { get; init; }
        readonly Dictionary<FileStream, object> writers = [];
        readonly Dictionary<object, (string Name, byte[] Digest, CancellationToken Token)> sealedEdits = [];
        readonly HashSet<string> busyPaths = new(StringComparer.OrdinalIgnoreCase);
        readonly SemaphoreSlim publishing = new(1);
        volatile bool review;
        volatile int pendingWrites;
        internal string? ExplorerStatus => Publish == null ? null :
            review || Failed ? "탐색기 반영 확인 필요 · 복구 및 파일 작업 기록 확인" :
            pendingWrites > 0 ? "탐색기 서버 반영 중" :
            LastSpaceIssue == SpaceIssue.Cache ? "탐색기 · " + CacheWarning :
            LastSpaceIssue == SpaceIssue.Disk ? "탐색기 · " + DiskWarning : "탐색기 서버 반영 모드";

        bool BusyPath(string raw) => busyPaths.Count != 0 && busyPaths.Contains(raw.TrimStart('\\'));
        void FailedWrite(object node, object descriptor)
        {
            if (Publish == null || descriptor is not FileStream writer || !writers.ContainsKey(writer)) return;
            MarkFailedWrite(node);
            review = true;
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
            if (!eligible || Offline || p.ReadOnly || SftpCreate.Reserved(name))
            { review = true; return; }
            try
            {
                sealedEdits.Add(node, (name, digest, ReadToken?.Invoke() ?? default));
                Reserve(name);
            }
            catch (IOException) { review = true; }
        }

        // Cleanup seals while the writer is still open. Only the last Close can
        // safely acquire the deny-write handle required by the transfer store.
        void Closed(object node, object file)
        {
            if (!writers.Remove((FileStream)file) || writers.ContainsValue(node) ||
                !sealedEdits.Remove(node, out var edit)) return;
            RunBackground(edit.Name, edit.Token, () => Publish!(edit.Name, edit.Digest, edit.Token));
        }

        void RunBackground(string name, CancellationToken token, Func<bool> work, bool deletion = false)
        {
            _ = Task.Run(async () =>
            {
                bool ok = false;
                try
                {
                    await publishing.WaitAsync(token).ConfigureAwait(false);
                    try { ok = work(); }
                    finally { publishing.Release(); }
                }
                catch (Exception) { /* Keep the PC edit or journal for explicit review. */ }
                finally
                {
                    lock (gate)
                    {
                        try
                        {
                            if (ok) Published(name);
                            else
                            {
                                review = true;
                                // Windows has already acknowledged the removal. Make a
                                // surviving entry visible as an addition on refresh.
                                if (deletion && snapshots.TryGetValue(Path.GetDirectoryName(name) ?? "", out var snapshot))
                                {
                                    EditableChildren(Path.GetDirectoryName(name) ?? "");
                                    snapshot.Remove(name);
                                    observations.Remove(name);
                                }
                                RequestRefresh();
                            }
                        }
                        catch (Exception) { review = true; RequestRefresh(); }
                        finally { Release(name); }
                    }
                }
            });
        }

        bool Available(string raw) => !stopping && !quitPending && !Offline && !p.ReadOnly &&
            !preparing.Contains(raw) && !BusyPath(raw) && !SftpCreate.Reserved(raw);

        int MoveServer(object node, string from, string to, bool replace)
        {
            if (replace || !Available(from) || !Available(to) || !to.StartsWith('\\') ||
                ServerSource(node, from, out var digest) is not { } source) return STATUS_ACCESS_DENIED;
            string destination = to[1..];
            if (Occupied(destination)) return STATUS_OBJECT_NAME_COLLISION;
            if (!publishing.Wait(0)) return STATUS_SHARING_VIOLATION;
            Reserve(source);
            Reserve(destination);
            try
            {
                var token = ReadToken?.Invoke() ?? default;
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
                if (PrepareMove == null || !Available(raw) ||
                    ServerSource(n, raw, out var digest) is not { } name) return STATUS_ACCESS_DENIED;
                removals.Remove(n);
                Reserve(name);
                try
                {
                    var token = ReadToken?.Invoke() ?? default;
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
            RunBackground(request.Name, request.Token, request.Apply, deletion: true);
        }
    }
}
