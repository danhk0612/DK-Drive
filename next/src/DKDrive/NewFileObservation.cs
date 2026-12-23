using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace DKDrive;

// Recovery opens a fresh pinned session. It never runs the trial's mutation probes.
internal static class NewFileObservation
{
    // Scoped to a single serial queue drain. Never share a writer with either verifier.
    internal sealed class Batch : IDisposable
    {
        internal readonly Session Writer = new(), Reader = new(), Verifier = new();
        int used;
        long deadline;

        internal void BeginFile()
        {
            if (used >= 64 || Environment.TickCount64 >= deadline) Reset();
            if (used++ == 0) deadline = Environment.TickCount64 + 15000;
        }

        internal void Reset()
        {
            // A failed transport shutdown must not strand the remaining queue.
            static void Release(Session session)
            {
                try { session.Close(); }
                catch (Exception) { /* Close detaches both resources before disposal. */ }
            }
            Release(Writer);
            Release(Reader);
            Release(Verifier);
            used = 0;
        }

        public void Dispose() => Reset();
    }

    internal sealed class Session : IDisposable
    {
        internal PrivateKeyFile? Key;
        internal SftpClient? Client;
        internal Profile? Owner;
        internal ServerIdentity? Pin;

        internal void Close()
        {
            var client = Client;
            var key = Key;
            Client = null;
            Key = null;
            Owner = null;
            Pin = null;
            try { client?.Dispose(); }
            finally { key?.Dispose(); }
        }

        public void Dispose() => Close();
    }

    internal static T Connected<T>(Profile p, string secret, MountPlan plan, ServerIdentity pin,
        Func<SftpClient, T> run, CancellationToken token = default, Session? session = null)
    {
        token.ThrowIfCancellationRequested();
        using var single = session == null ? new Session() : null;
        session ??= single!;
        if (session.Client != null)
        {
            if (!ReferenceEquals(p, session.Owner) || session.Pin != pin) throw new RecoveryChanged();
            if (session.Client.IsConnected) return run(session.Client);
            session.Close();
        }
        session.Owner = p;
        session.Pin = pin;
        var key = session.Key = SftpCreate.OpenKey(p.Key, secret);
        var connection = session.Client = key == null
            ? new SftpClient(p.Host.Trim('[', ']'), p.Port, p.User, secret)
            : new SftpClient(p.Host.Trim('[', ']'), p.Port, p.User, key);
        MountPlan.ReadHostKeyFailure? trustFailure = null;
        SftpCreate.ConfigureClient(connection, plan, p, pin, error => trustFailure = error);
        try
        {
            if (token.CanBeCanceled) connection.ConnectAsync(token).GetAwaiter().GetResult();
            else connection.Connect();
        }
        catch (Exception) when (trustFailure != null) { throw trustFailure; }
        catch (SshAuthenticationException) { throw new MountPlan.ReadCredentialRejected(); }
        token.ThrowIfCancellationRequested();
        return run(connection);
    }

    internal static SftpCreate.Confirmation Query(MountPlan plan, Profile p, string secret,
        NewFileRequest.Entry entry, NewFileRequest.Permissions access, CancellationToken token, bool restore = false,
        Session? session = null)
    {
        token.ThrowIfCancellationRequested();
        _ = SftpCreate.RelativePath(p, entry.Name);
        var store = new NewFileRequest(plan, p);
        var pin = store.Pin();
        if (pin.Fingerprint != entry.Fingerprint) return SftpCreate.Confirmation.Unverified;
        return Connected(p, secret, plan, pin, reader =>
        {
            if (store.Target(entry.Name, reader.WorkingDirectory) != entry.Target)
                return SftpCreate.Confirmation.Unverified;
            var status = entry.Original != null
                ? SftpReplacement.Observe(reader, store, entry, pin, restore && !p.ReadOnly, token)
                : Observe(reader, entry, access, token);
            token.ThrowIfCancellationRequested();
            return store.Pin() == pin ? status : SftpCreate.Confirmation.Unverified;
        }, token, session);
    }

    internal static NewFileRequest.Permissions? ReadAccess(SftpClient client, string path) =>
        Permissions(client.Get(path).Attributes);

    // SSH.NET exposes POSIX permissions, not the NAS-specific ACL.
    static NewFileRequest.Permissions? Permissions(SftpFileAttributes a)
    {
        if (!a.IsRegularFile || a.IsSymbolicLink || a.UserId < 0 || a.GroupId < 0 ||
            a.IsUIDBitSet || a.IsGroupIDBitSet || a.IsStickyBitSet) return null;
        static int Bits(bool read, bool write, bool execute) => (read ? 4 : 0) + (write ? 2 : 0) + (execute ? 1 : 0);
        return new(a.UserId, a.GroupId,
            Bits(a.OwnerCanRead, a.OwnerCanWrite, a.OwnerCanExecute) * 64 +
            Bits(a.GroupCanRead, a.GroupCanWrite, a.GroupCanExecute) * 8 +
            Bits(a.OthersCanRead, a.OthersCanWrite, a.OthersCanExecute));
    }

    internal static SftpCreate.Confirmation Observe(SftpClient reader, NewFileRequest.Entry entry,
        NewFileRequest.Permissions access, CancellationToken token = default)
    {
        var path = entry.Target;
        var prefix = path[..(path.LastIndexOf('/') + 1)] + ".dk-" + entry.Id.ToString("N");
        bool Exists(string name)
        {
            token.ThrowIfCancellationRequested();
            return reader.Exists(name);
        }
        var name = SftpCreate.NameState.Unverified;
        bool Intact()
        {
            name = SftpCreate.InspectName(reader, path, token);
            return name == SftpCreate.NameState.Exact && Exists(path) &&
                !Exists(prefix + ".upload") && !Exists(prefix + ".original") &&
                !Exists(prefix + ".a") && !Exists(prefix + ".b");
        }
        var result = SftpCreate.ConfirmNew(Intact,
            () =>
            {
                token.ThrowIfCancellationRequested();
                var file = reader.Get(path).Attributes;
                if (!file.IsRegularFile || file.IsSymbolicLink) throw new RecoveryChanged();
                var before = Permissions(file);
                using var input = reader.OpenRead(path);
                if (Convert.ToHexString(RecoveryItem.ReviewHash(input, token)) != entry.Digest) return false;
                token.ThrowIfCancellationRequested();
                var after = ReadAccess(reader, path);
                if (before == null || after == null) throw new RecoveryChanged();
                return before == access && after == access;
            });
        if (name == SftpCreate.NameState.Conflict) return SftpCreate.Confirmation.NameConflict;
        // An interrupted transfer may leave a partial upload. Its name alone proves
        // neither ownership nor completeness, even when the target also exists.
        if (entry.Source != null && result == SftpCreate.Confirmation.Unverified &&
            name is SftpCreate.NameState.Exact or SftpCreate.NameState.Missing &&
            SftpCreate.CheckName(reader, prefix + ".upload", true, token) &&
            SftpCreate.InspectName(reader, path, token) == name)
            return name == SftpCreate.NameState.Exact
                ? SftpCreate.Confirmation.TemporaryAndTarget : SftpCreate.Confirmation.TemporaryOnly;
        return result;
    }
}
