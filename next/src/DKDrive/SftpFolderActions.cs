using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace DKDrive;

// Only for the mounted, explicitly writable SFTP session. RMDIR is never recursive.
internal static class SftpFolderActions
{
    sealed record Folder(int Owner, int Group, int Mode, DateTime Modified);

    static Folder? Describe(ISftpFile item, string path)
    {
        var a = item.Attributes;
        if (item.FullName != path || !a.IsDirectory || a.IsSymbolicLink || a.UserId < 0 || a.GroupId < 0)
            return null;
        static int Bits(bool read, bool write, bool execute) => (read ? 4 : 0) + (write ? 2 : 0) + (execute ? 1 : 0);
        int mode = Bits(a.IsUIDBitSet, a.IsGroupIDBitSet, a.IsStickyBitSet) * 512 +
            Bits(a.OwnerCanRead, a.OwnerCanWrite, a.OwnerCanExecute) * 64 +
            Bits(a.GroupCanRead, a.GroupCanWrite, a.GroupCanExecute) * 8 +
            Bits(a.OthersCanRead, a.OthersCanWrite, a.OthersCanExecute);
        return new(a.UserId, a.GroupId, mode, a.LastWriteTimeUtc);
    }

    // Get can resolve a link. Check the original directory entry before using it.
    static Folder? Inspect(SftpClient client, string path, CancellationToken token)
    {
        int slash = path.LastIndexOf('/');
        string parent = slash == 0 ? "/" : path[..slash];
        string leaf = path[(slash + 1)..];
        Folder? listed = null;
        bool stable = SftpCreate.CheckDirectory(parent, ancestor =>
        {
            token.ThrowIfCancellationRequested();
            var item = client.Get(ancestor);
            return item.FullName == ancestor && item.IsDirectory && !item.IsSymbolicLink;
        }, () =>
        {
            token.ThrowIfCancellationRequested();
            var items = client.ListDirectory(parent);
            if (!SftpCreate.NameMatches(items.Select(x => x.Name), leaf, true, token)) return false;
            listed = Describe(items.Single(x => x.Name == leaf), path);
            return listed != null && Describe(client.Get(path), path) == listed;
        });
        return stable ? listed : null;
    }

    static bool Missing(SftpClient client, string path, CancellationToken token) =>
        SftpCreate.CheckName(client, path, false, token) && !client.Exists(path);

    static bool Empty(SftpClient client, string path) =>
        client.ListDirectory(path).All(item => item.Name is "." or "..");

    // Moving a retained original would break the recovery journal's absolute path.
    // Inspect the tree but never copy, follow links, or delete any child.
    static bool Movable(SftpClient client, string root, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var path))
        {
            token.ThrowIfCancellationRequested();
            if (Describe(client.Get(path), path) == null) return false;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in client.ListDirectory(path))
            {
                token.ThrowIfCancellationRequested();
                if (item.Name is "." or "..") continue;
                if (item.IsSymbolicLink || !SftpCreate.ValidName(item.Name) || SftpCreate.Reserved(item.Name) ||
                    !names.Add(item.Name) || item.FullName != path + "/" + item.Name) return false;
                if (item.IsDirectory) pending.Push(item.FullName);
                else if (!item.IsRegularFile) return false;
            }
        }
        return true;
    }

    // Some servers reject file collisions but replace empty directories.
    static bool RefusesReplacement(SftpClient client, string from, string to, CancellationToken token)
    {
        string prefix = ".dk-" + Guid.NewGuid().ToString("N");
        string first = from[..(from.LastIndexOf('/') + 1)] + prefix + ".a";
        string second = to[..(to.LastIndexOf('/') + 1)] + prefix + ".b";
        if (!Missing(client, first, token) || !Missing(client, second, token)) return false;
        Folder? a = null, b = null;
        // Dot-prefixed probes can be hidden from listings. Check their exact
        // canonical names and attributes recorded after successful mkdir.
        bool Owned(string path, Folder expected) =>
            Describe(client.Get(path), path) == expected && Empty(client, path);
        try
        {
            token.ThrowIfCancellationRequested();
            client.CreateDirectory(first);
            a = Describe(client.Get(first), first);
            if (a == null) return false;
            token.ThrowIfCancellationRequested();
            client.CreateDirectory(second);
            b = Describe(client.Get(second), second);
            if (b == null || !Owned(first, a) || !Owned(second, b)) return false;
            token.ThrowIfCancellationRequested();
            try { client.RenameFile(first, second, false); }
            catch (SftpException e) when (e.StatusCode == StatusCode.Failure)
            {
                return Owned(first, a) && Owned(second, b);
            }
            b = a;
            a = null;
            return false;
        }
        finally
        {
            if (a != null && Owned(first, a)) client.DeleteDirectory(first);
            if (b != null && Owned(second, b)) client.DeleteDirectory(second);
        }
    }

    internal sealed record Request(string? From, string? To, ulong OpenedAtStamp, bool CheckOnly);

    internal static bool Apply(MountPlan plan, Profile profile, string secret, ServerIdentity pin,
        Request request, CancellationToken token)
    {
        var (from, to, stamp, checkOnly) = request;
        if (checkOnly && (from == null || to != null)) return false;
        token.ThrowIfCancellationRequested();
        if (profile.Protocol != "SFTP" || profile.ReadOnly || profile.Id == Guid.Empty ||
            (from == null && to == null)) return false;
        bool Allowed(string? name) => name == null || (name.Length > 0 && !name.Contains('/') &&
            !SftpCreate.Reserved(name) && !SftpCreate.FolderConflicts(plan, profile,
                SftpCreate.RelativePath(profile, name), token));
        if (!Allowed(from) || !Allowed(to)) return false;
        if (from != null && to != null && (to + "\\").StartsWith(from + "\\", StringComparison.OrdinalIgnoreCase))
            return false;
        var journal = new SftpActionJournal(plan, profile);
        using var lease = from == null ? null : journal.Lease();
        if (from != null && journal.BlocksFolderChange(from, to, token)) return false;
        var store = new NewFileRequest(plan, profile);
        using var trust = File.OpenRead(plan.KnownHosts);
        if (store.Pin() != pin) return false;
        return NewFileObservation.Connected(profile, secret, plan, pin, client =>
        {
            string? Resolve(string? name)
            {
                if (name == null) return null;
                var path = store.Target(name, client.WorkingDirectory);
                for (int i = path.Length - name.Length; i < path.Length; i++)
                    if (path[i] == '/' && Inspect(client, path[..i], token) == null)
                        throw new RecoveryChanged();
                return path;
            }
            string? source = Resolve(from), destination = Resolve(to);
            var original = source == null ? null : Inspect(client, source, token);
            // Compare with the directory Windows opened, not just two fresh
            // observations of a possible replacement at the same path.
            if (source != null && (original == null || stamp == 0 ||
                (ulong)original.Modified.ToFileTimeUtc() != stamp)) return false;
            if (checkOnly) return Empty(client, source!);
            if (destination != null && !Missing(client, destination, token)) return false;
            if (source != null && destination != null &&
                (!Movable(client, source, token) || !RefusesReplacement(client, source, destination, token)))
                return false;
            if (!Allowed(from) || !Allowed(to) || Resolve(from) != source || Resolve(to) != destination)
                return false;
            if (source != null && (destination == null && !Empty(client, source) ||
                Inspect(client, source, token) != original)) return false;
            if (destination != null && !Missing(client, destination, token)) return false;
            if (store.Pin() != pin) return false;
            token.ThrowIfCancellationRequested();
            if (source == null) client.CreateDirectory(destination!);
            else if (destination == null) client.DeleteDirectory(source);
            else client.RenameFile(source, destination, false);
            if (source != null && !Missing(client, source, token)) return false;
            if (destination != null && (Inspect(client, destination, token) is not { } current ||
                original != null && current != original)) return false;
            return store.Pin() == pin;
        }, token);
    }
}
