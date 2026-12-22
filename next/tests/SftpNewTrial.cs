using System.Security.Cryptography;
using Renci.SshNet;

namespace DKDrive;

internal sealed partial class SftpPublishTrial
{
    NewFileRequest? requests;
    NewFileRequest.Entry? request;

    static T Connected<T>(Profile p, string secret, MountPlan plan, ServerIdentity pin, Func<SftpClient, T> run)
    {
        using var key = SftpCreate.OpenKey(p.Key, secret);
        using var connection = key == null
            ? new SftpClient(p.Host.Trim('[', ']'), p.Port, p.User, secret)
            : new SftpClient(p.Host.Trim('[', ']'), p.Port, p.User, key);
        SftpCreate.ConfigureClient(connection, plan, p, pin);
        connection.Connect();
        return run(connection);
    }

    // Explicit submit only. Recovery never calls this method.
    internal static bool SubmitNew(MountPlan plan, Profile p, string secret, RecoveryItem item)
    {
        var store = new NewFileRequest(plan, p);
        using var held = store.HoldCurrent(item);
        var pin = store.Pin();
        return Connected(p, secret, plan, pin, writer => Connected(p, secret, plan, pin, reader =>
        {
            var path = store.Target(item.Name, writer.WorkingDirectory);
            if (store.Target(item.Name, reader.WorkingDirectory) != path) return false;
            var trial = new SftpPublishTrial(writer, path[..(path.LastIndexOf('/') + 1)], Path.GetFileName(path), true)
            {
                VerificationClient = reader, requests = store
            };
            trial.request = new(trial.id, item.Name, path, Convert.ToHexString(item.InspectedHash!), pin.Fingerprint);
            return trial.Publish(item.PathOnDisk);
        }));
    }

    internal static IEnumerable<NewFileRequest.Result> ReviewNew(MountPlan plan, Profile p, string secret)
    {
        var store = new NewFileRequest(plan, p);
        return store.Review((entry, permissions) =>
        {
            var pin = store.Pin();
            if (pin.Fingerprint != entry.Fingerprint) return SftpCreate.Confirmation.Unverified;
            return Connected(p, secret, plan, pin, reader =>
                store.Target(entry.Name, reader.WorkingDirectory) == entry.Target
                    ? Observe(reader, entry, permissions) : SftpCreate.Confirmation.Unverified);
        });
    }

    static SftpCreate.Confirmation Observe(SftpClient reader, NewFileRequest.Entry entry, NewFileRequest.Permissions permissions)
    {
        var path = entry.Target;
        var prefix = path[..(path.LastIndexOf('/') + 1)] + ".dk-" + entry.Id.ToString("N");
        var access = new Access(permissions.Owner, permissions.Group, permissions.Mode);
        return SftpCreate.ConfirmNew(
            () => SftpCreate.CheckName(reader, path, true) && reader.Exists(path) &&
                !reader.Exists(prefix + ".upload") && !reader.Exists(prefix + ".original") &&
                !reader.Exists(prefix + ".a") && !reader.Exists(prefix + ".b"),
            () =>
            {
                var file = reader.Get(path);
                if (!file.IsRegularFile || file.IsSymbolicLink) throw new RecoveryChanged();
                var before = ReadAccess(reader, path);
                using var input = reader.OpenRead(path);
                if (Convert.ToHexString(SHA256.HashData(input)) != entry.Digest) return false;
                var after = ReadAccess(reader, path);
                if (before == null || after == null) throw new RecoveryChanged();
                return before == access && after == access;
            });
    }
}
