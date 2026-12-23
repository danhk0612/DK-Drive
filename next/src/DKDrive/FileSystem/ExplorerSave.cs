namespace DKDrive;

// The volume freezes the path and supplies the digest from the last writer's
// successful seal. Never call this on startup or to drain a recovered queue.
internal static class ExplorerSave
{
    internal static bool Publish(MountPlan plan, Profile profile, string secret, ServerIdentity pin,
        string name, byte[] digest, VerifiedRetention retention, CancellationToken token,
        NewFileObservation.Batch batch)
    {
        token.ThrowIfCancellationRequested();
        if (profile.Protocol != "SFTP" || profile.ReadOnly || profile.Id == Guid.Empty ||
            pin == null || digest is not { Length: 32 } || string.IsNullOrEmpty(name) ||
            name.Contains('/') || SftpCreate.Reserved(name)) return false;
        _ = SftpCreate.RelativePath(profile, name);
        string state = plan.CachePath(profile);
        string path = Path.Combine(state, "stage", name);
        string root = plan.WriteRoot(profile);
        RecoveryItem.CheckWorkPath(plan.Root, path);
        var staged = PendingCache.InspectForTransfer(root, name, name, token)
            .Where(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (staged.Length != 1 || staged[0].PathOnDisk != path) return false;

        var store = new NewFileRequest(plan, profile);
        if (store.Pending().Any(r => r.Name == null || name.Equals(r.Name, StringComparison.OrdinalIgnoreCase)))
            return false;
        using var trust = File.OpenRead(plan.KnownHosts);
        if (store.Pin() != pin) throw new MountPlan.ReadHostKeyFailure(true);
        // Deny additional writes until the verified stage leaves its live name.
        using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var edit = StageReceipt.Review(staged[0], root, token).Last();
        if (edit is not { Complete: true, Receipt: { } receipt, InspectedHash: { } hash,
            PreviousEdit: false, Variant: null } || !hash.SequenceEqual(digest)) return false;

        if (receipt.Baseline != null) batch.Reset();
        Guid completed = Guid.Empty;
        if (receipt.Baseline == Convert.ToHexString(hash))
        {
            // Saving unchanged bytes does not warrant a server replacement.
            if (receipt.EditBase == null ||
                SftpEditBase.TryCapture(plan, profile, secret, pin, name, receipt.Baseline, token) != receipt.EditBase)
                return false;
        }
        else if (!SftpSend.SendClosed(plan, profile, secret, edit, pin, token, id => completed = id, batch)) return false;

        // Preserve a closed copy outside the pending tree. Do not retire a later
        // save that appeared at the same path while verification was in flight.
        string archive = Path.Combine(state, "stage.verified-" + Guid.NewGuid().ToString("N"), name);
        RecoveryItem.CheckWorkPath(plan.Root, archive);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        RecoveryItem.CheckWorkPath(plan.Root, archive);
        RecoveryItem.CheckWorkPath(plan.Root, path);
        if (!DriveVolume.ArchiveVerified(held, path, hash, archive, token)) return false;
        // An unchanged save has no separate confirmed request snapshot.
        if (completed != Guid.Empty) retention.Record(completed, archive, hash, held);
        return true;
    }
}
