using Renci.SshNet;
using Renci.SshNet.Common;

namespace DKDrive;

internal static class SftpReplacement
{
    public enum Review { Unverified, Published, BackupChanged, TargetChanged, CanRestore, Restored, CandidateSaved }

    static string Prefix(NewFileRequest.Entry entry) =>
        entry.Target[..(entry.Target.LastIndexOf('/') + 1)] + ".dk-" + entry.Id.ToString("N");

    internal static SftpCreate.Confirmation Observe(SftpClient reader, NewFileRequest store,
        NewFileRequest.Entry entry, ServerIdentity pin, bool restore, CancellationToken token)
    {
        var original = entry.Original ?? throw new RecoveryChanged();
        var prefix = Prefix(entry);
        bool Exists(string path)
        {
            token.ThrowIfCancellationRequested();
            return reader.Exists(path);
        }
        bool Matches(string path, string digest) =>
            SftpEditBase.Matches(reader, path, digest, original.Access, token);
        if (!original.Applies(entry.Target, pin.Fingerprint) || Exists(prefix + ".a") || Exists(prefix + ".b"))
            return SftpCreate.Confirmation.Unverified;
        // The same layout is possible before the first move and after a restore.
        // Report what is present, without attributing a successful operation.
        if (!Exists(prefix + ".original"))
        {
            bool Intact() => !Exists(prefix + ".original") &&
                SftpCreate.CheckName(reader, prefix + ".original", false, token) &&
                SftpCreate.CheckName(reader, entry.Target, true, token) &&
                SftpCreate.CheckName(reader, prefix + ".upload", true, token);
            return SftpCreate.ConfirmNew(Intact, () => Matches(prefix + ".upload", entry.Digest) &&
                Matches(entry.Target, original.Digest)) == SftpCreate.Confirmation.Confirmed
                ? SftpCreate.Confirmation.OriginalPresent : SftpCreate.Confirmation.Unverified;
        }
        var state = RecheckExisting(entry.Target, prefix + ".upload", prefix + ".original", restore, Exists,
            path => Matches(path, original.Digest), path => Matches(path, entry.Digest),
            () => store.Pin() == pin && SftpSend.CheckRename(reader, prefix, token),
            (from, to) =>
            {
                token.ThrowIfCancellationRequested();
                if (store.Pin() != pin || !SftpCreate.CheckName(reader, to, false, token)) throw new RecoveryChanged();
                reader.RenameFile(from, to, false);
            }, (path, present) => SftpCreate.CheckName(reader, path, present, token));
        return state switch
        {
            Review.Published => SftpCreate.Confirmation.Confirmed,
            Review.BackupChanged => SftpCreate.Confirmation.BackupChanged,
            Review.TargetChanged => SftpCreate.Confirmation.Changed,
            Review.CanRestore => SftpCreate.Confirmation.RestoreAvailable,
            Review.Restored => SftpCreate.Confirmation.Restored,
            _ => SftpCreate.Confirmation.Unverified
        };
    }

    internal static bool Export(MountPlan plan, Profile p, string secret, NewFileRequest.Entry entry,
        string destination, CancellationToken token)
    {
        var store = new NewFileRequest(plan, p);
        var pin = store.Pin();
        if (entry.Original is not { } original || !original.Applies(entry.Target, pin.Fingerprint)) return false;
        string backup = Prefix(entry) + ".original";
        bool Exact(SftpClient reader) => store.Pin() == pin &&
            store.Target(entry.Name, reader.WorkingDirectory) == entry.Target &&
            SftpCreate.CheckName(reader, backup, true, token) &&
            NewFileObservation.ReadAccess(reader, backup) == original.Access;
        return NewFileObservation.Connected(p, secret, plan, pin, reader =>
        {
            if (!Exact(reader)) return false;
            using var source = reader.OpenRead(backup);
            return SaveCandidate(source, Convert.FromHexString(original.Digest), destination, digest =>
                Exact(reader) && NewFileObservation.Connected(p, secret, plan, pin, other =>
                    Exact(other) && SftpEditBase.Matches(other, backup, Convert.ToHexString(digest), original.Access, token)
                    && Exact(other), token), token);
        }, token);
    }

    internal static bool SaveCandidate(Stream source, byte[]? original, string destination,
        Func<byte[], bool> verify, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var root = Path.GetPathRoot(destination)!;
        RecoveryItem.CheckWorkPath(root, destination);
        var temp = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        using var local = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            RecoveryItem.VerificationBufferSize, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        source.CopyToAsync(local, cancel).GetAwaiter().GetResult();
        local.Position = 0;
        var digest = RecoveryItem.ReviewHash(local, cancel);
        if ((original != null && digest.SequenceEqual(original)) || !verify(digest)) return false;
        RecoveryItem.WriteVerified(local, digest, destination, root, cancel).GetAwaiter().GetResult();
        return true;
    }

    internal static Review RecheckExisting(string target, string upload, string backup, bool restore,
        Func<string, bool> exists, Func<string, bool> originalIntact, Func<string, bool> editedIntact,
        Func<bool> checkRename, Action<string, string> rename, Func<string, bool, bool>? exactName = null)
    {
        bool Exact(string path, bool present) => exactName?.Invoke(path, present) ?? true;
        if (!exists(backup) || !Exact(backup, true)) return Review.Unverified;
        if (!originalIntact(backup)) return Review.BackupChanged;
        // A write to either file can overlap the other file's hash. Sample the pair
        // twice and reopen the edit after hashing the backup. No final read locks out later writes.
        Review InspectPair(bool published)
        {
            string edit = published ? target : upload;
            for (int pass = 0; pass < 2; pass++)
            {
                if (!editedIntact(edit)) return published ? Review.TargetChanged : Review.Unverified;
                if (!originalIntact(backup)) return Review.BackupChanged;
                if (!exists(edit)) return Review.Unverified;
                if (published && exists(upload)) return Review.Unverified;
                if (!published && exists(target)) return Review.TargetChanged;
            }
            // The final read of the old handle can overlap a change to the edit, too.
            if (!editedIntact(edit)) return published ? Review.TargetChanged : Review.Unverified;
            if (!published && exists(target)) return Review.TargetChanged;
            if (!exists(backup) || !exists(edit) || (published && exists(upload)) ||
                !Exact(backup, true) || !Exact(edit, true) || !Exact(published ? upload : target, false))
                return Review.Unverified;
            return published ? Review.Published : Review.CanRestore;
        }

        var state = InspectPair(exists(target));
        if (!restore || state != Review.CanRestore) return state;
        if (!checkRename() || exists(target)) return Review.Unverified;
        state = InspectPair(false);
        if (state != Review.CanRestore) return state;
        try { rename(backup, target); }
        catch (SshException) when (exists(target)) { return Review.TargetChanged; }
        // A successful rename response alone cannot account for all three names.
        for (int pass = 0; pass < 2; pass++)
            if (exists(backup) || !editedIntact(upload) || !originalIntact(target) ||
                !exists(upload) || !exists(target) || !Exact(upload, true) || !Exact(target, true) ||
                !Exact(backup, false)) return Review.Unverified;
        return !exists(backup) && editedIntact(upload) ? Review.Restored : Review.Unverified;
    }

    internal static bool TryPublishNames(string target, string upload, string backup, bool replace,
        Func<string, bool> exists, Func<string, bool> originalIntact, Func<bool> uploadIntact,
        Action<string, string> rename, Action? beforeBackup, Action? beforeRename,
        Func<bool>? newNameAvailable = null)
    {
        if (replace)
        {
            beforeBackup?.Invoke();
            if (exists(backup) || !uploadIntact() || !originalIntact(target)) return false;
            if (!exists(upload) || exists(backup) || !exists(target)) return false;
            try { rename(target, backup); }
            catch (SftpPathNotFoundException) { return false; }
            catch (SshException) when (exists(backup)) { return false; }
            // An unexpected backup may belong to another writer. Only explicit
            // recovery can restore a verified original into an unoccupied name.
            if (!originalIntact(backup)) return false;
        }
        // Never use posix-rename here. A new arrival wins and both copies remain.
        beforeRename?.Invoke();
        if (!uploadIntact() || (replace && !originalIntact(backup))) return false;
        // Reopen the upload: a writer may have changed it while the backup was being read.
        if (replace && !uploadIntact()) return false;
        if (!(newNameAvailable?.Invoke() ?? replace)) return false;
        if (!exists(upload) || exists(backup) != replace || exists(target)) return false;
        try { rename(upload, target); }
        catch (SshException) when (exists(target)) { return false; }
        return true;
    }
}
