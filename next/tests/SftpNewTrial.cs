using Renci.SshNet;

namespace DKDrive;

internal sealed partial class SftpPublishTrial
{
    NewFileRequest? requests;
    NewFileRequest.Entry? request;

    // Explicit submit only. Recovery never calls this method.
    internal static bool SubmitNew(MountPlan plan, Profile p, string secret, RecoveryItem item,
        Action<string>? beforeFinalCheck = null, Action? beforeNewRename = null)
    {
        var store = new NewFileRequest(plan, p);
        using var held = store.HoldCurrent(item);
        var pin = store.Pin();
        return NewFileObservation.Connected(p, secret, plan, pin, writer =>
            NewFileObservation.Connected(p, secret, plan, pin, reader =>
            {
                var path = store.Target(item.Name, writer.WorkingDirectory);
                if (store.Target(item.Name, reader.WorkingDirectory) != path) return false;
                var trial = new SftpPublishTrial(writer, path[..(path.LastIndexOf('/') + 1)], Path.GetFileName(path), true)
                {
                    VerificationClient = reader, requests = store
                };
                trial.request = new(trial.id, item.Name, path, Convert.ToHexString(item.InspectedHash!), pin.Fingerprint);
                return trial.Publish(item.PathOnDisk, beforeRename: () => beforeFinalCheck?.Invoke(trial.Upload),
                    beforeNewRename: beforeNewRename);
            }));
    }

    internal static IEnumerable<NewFileRequest.Result> ReviewNew(MountPlan plan, Profile p, string secret)
    {
        var store = new NewFileRequest(plan, p);
        return store.Review((entry, permissions) =>
            NewFileObservation.Query(plan, p, secret, entry, permissions, CancellationToken.None));
    }

    static SftpCreate.Confirmation Observe(SftpClient reader, NewFileRequest.Entry entry,
        NewFileRequest.Permissions permissions) => NewFileObservation.Observe(reader, entry, permissions);
}
