namespace DKDrive;

sealed partial class PcDrive
{
    internal sealed partial class EditVolume
    {
        internal Func<SftpFolderActions.Request, CancellationToken, bool>? ChangeFolder { get; init; }

        // File and directory opens can share a node. Keep a count until the last
        // Close, including metadata handles that do not own a stream.
        readonly Dictionary<object, (string Name, int Count)> folderHandles = [];
        readonly Dictionary<object, (string Raw, CancellationToken Token)> folderDeletes = [];
        string? changingFrom, changingTo;
        protected override bool FolderOpen(object node) => folderHandles.ContainsKey(node);

        static bool Inside(string path, string? folder) => folder != null &&
            path.TrimStart('\\').StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);

        bool FolderBusy(string folder) => PendingBelow(folder) ||
            folderHandles.Values.Any(h => Inside(h.Name, folder)) ||
            busyPaths.Any(path => Inside(path, folder)) ||
            preparing.Any(path => Inside(path, folder));

        int PrepareFolderDelete(object node, string raw)
        {
            folderDeletes.Remove(node);
            if (ChangeFolder == null || !Available(raw) || FolderSource(node, raw) is not { } name)
                return STATUS_ACCESS_DENIED;
            if (opening != 0 || publishing.CurrentCount == 0 || FolderBusy(name)) return STATUS_SHARING_VIOLATION;
            if (!FolderEmpty(name)) return STATUS_DIRECTORY_NOT_EMPTY;
            if (FolderSource(node, raw) != name) return STATUS_ACCESS_DENIED;
            // Cleanup cannot return an error. Reject known conflicts while
            // Windows can still report a failure, then recheck at commit.
            int status = MutateFolder(node, raw, null, checkOnly: true);
            if (status != 0) return status;
            if (FolderSource(node, raw) != name || !Available(raw)) return STATUS_SHARING_VIOLATION;
            folderDeletes.Add(node, (raw, WriteToken()));
            return 0;
        }

        void CommitFolderDelete(object node)
        {
            // CleanupDelete is the commit signal. Never queue a path-only retry.
            if (!folderDeletes.Remove(node, out var request) || request.Token.IsCancellationRequested ||
                MutateFolder(node, request.Raw, null) != 0)
            {
                review = true;
                RequestRefresh();
            }
        }

        int MutateFolder(object? node, string? from, string? to, bool checkOnly = false)
        {
            if (ChangeFolder == null || (from == null && to == null) ||
                (from != null && !Available(from)) || (to != null && !Available(to)))
                return STATUS_ACCESS_DENIED;
            string? source = from == null ? null : FolderSource(node!, from);
            string? destination = to == null ? null : FolderDestination(to);
            if (Offline || (from != null && source == null) || (to != null && string.IsNullOrEmpty(destination)) ||
                (destination != null && Inside(destination, source))) return STATUS_ACCESS_DENIED;
            if (source != null && FolderSource(node!, from!) != source) return STATUS_SHARING_VIOLATION;
            if (destination != null && Occupied(destination)) return STATUS_OBJECT_NAME_COLLISION;
            if (opening != 0 || (source != null && FolderBusy(source)) ||
                (destination != null && FolderBusy(destination)) || !publishing.Wait(0))
                return STATUS_SHARING_VIOLATION;
            changingFrom = source;
            changingTo = destination;
            if (source != null) Reserve(source);
            if (destination != null) Reserve(destination);
            try
            {
                var token = WriteToken();
                var request = new SftpFolderActions.Request(source, destination,
                    node == null ? 0 : FolderStamp(node), checkOnly);
                if (!VerifyOutsideGate(() => ChangeFolder(request, token)))
                    return STATUS_ACCESS_DENIED;
                if (!checkOnly && source != null) ForgetFolder(source);
                return 0;
            }
            catch (Exception)
            {
                review = true;
                return STATUS_IO_DEVICE_ERROR;
            }
            finally
            {
                if (!checkOnly) RequestRefresh();
                if (source != null) Release(source);
                if (destination != null) Release(destination);
                changingFrom = changingTo = null;
                publishing.Release();
            }
        }
    }
}
