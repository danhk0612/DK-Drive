using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace DKDrive;

// Explicit create only. Never attach the write cache, replace a path or retry a mutation.
internal static class SftpCreate
{
    internal sealed class Rejected(string message) : IOException(message)
    {
        internal bool StopAutomaticWrites { get; init; }
    }

    static bool ValidText(string value)
    {
        // A lone surrogate would be encoded as a different server path.
        for (int i = 0; i < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, i, out var rune)) return false;
            i += rune.Utf16SequenceLength;
        }
        return true;
    }

    internal static bool ValidFolder(string folder) => ValidText(folder) && !folder.Contains('\\') &&
        !folder.Split('/').Any(part => part is "." or "..");

    internal static bool ValidName(string name) => !MountPlan.AmbiguousWindowsName(name) &&
        ValidText(name) && Encoding.UTF8.GetByteCount(name) <= 255;

    // Temporary uploads, probes and retained originals must never be selected
    // as ordinary files, even if the server exposes hidden entries.
    internal static bool Reserved(string name) => name.Split('/', '\\').Any(part =>
        part.StartsWith(".dk-", StringComparison.OrdinalIgnoreCase) && part.Length >= 37 && part[36] == '.' &&
        Guid.TryParseExact(part.AsSpan(4, 32), "N", out _));

    internal static string RelativePath(Profile p, string value)
    {
        MountPlan.ValidateEndpoint(p);
        var path = value.Replace('\\', '/');
        if (p.Protocol != "SFTP" || string.IsNullOrWhiteSpace(p.Host) || string.IsNullOrWhiteSpace(p.User) ||
            !ValidFolder(p.Folder) || path.Split('/').Any(part => !ValidName(part)))
            throw new IOException("드라이브 안의 폴더 경로와 새 이름을 확인하세요.");
        return path;
    }

    // A case-sensitive server can expose two entries that Windows cannot distinguish.
    // Compare the exact wire name as well. Never rewrite the requested path.
    internal enum NameState { Unverified, Missing, Exact, Conflict }

    internal static NameState InspectNames(IEnumerable<string> names, string leaf,
        CancellationToken cancellation = default, string? missingLeaf = null)
    {
        cancellation.ThrowIfCancellationRequested();
        bool found = false;
        foreach (var name in names)
        {
            cancellation.ThrowIfCancellationRequested();
            string windowsName = name.TrimEnd(' ', '.');
            if (missingLeaf != null && string.Equals(windowsName, missingLeaf, StringComparison.OrdinalIgnoreCase))
                return NameState.Conflict;
            if (!string.Equals(windowsName, leaf, StringComparison.OrdinalIgnoreCase)) continue;
            if (found || name != leaf) return NameState.Conflict;
            found = true;
        }
        cancellation.ThrowIfCancellationRequested();
        return found ? NameState.Exact : NameState.Missing;
    }

    internal static bool NameMatches(IEnumerable<string> names, string leaf, bool present,
        CancellationToken cancellation = default) =>
        InspectNames(names, leaf, cancellation) == (present ? NameState.Exact : NameState.Missing);

    internal static bool CheckName(SftpClient client, string target, bool present,
        CancellationToken cancellation = default) =>
        InspectName(client, target, cancellation) == (present ? NameState.Exact : NameState.Missing);

    internal static NameState InspectName(SftpClient client, string target, CancellationToken cancellation,
        string? missingSibling = null, bool pipelineRecheck = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!target.StartsWith('/') || !ValidFolder(target)) return NameState.Unverified;
        int slash = target.LastIndexOf('/');
        string parent = slash == 0 ? "/" : target[..slash];
        string leaf = target[(slash + 1)..];
        if (!ValidName(leaf)) return NameState.Unverified;
        string? missingLeaf = null;
        if (missingSibling != null)
        {
            if (missingSibling.LastIndexOf('/') != slash ||
                !missingSibling.StartsWith(target[..(slash + 1)], StringComparison.Ordinal)) return NameState.Unverified;
            missingLeaf = missingSibling[(slash + 1)..];
            if (!ValidName(missingLeaf)) return NameState.Unverified;
        }
        bool PlainDirectory(string path)
        {
            cancellation.ThrowIfCancellationRequested();
            var entry = client.Get(path);
            return entry.FullName == path && entry.IsDirectory && !entry.IsSymbolicLink;
        }
        bool Recheck(IEnumerable<string> paths)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(client.OperationTimeout);
            async Task<bool> Probe(string path, CancellationToken token)
            {
                var entry = await client.GetAsync(path, token).ConfigureAwait(false);
                return entry.FullName == path && entry.IsDirectory && !entry.IsSymbolicLink;
            }
            try { return RecheckParents(paths, Probe, deadline.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException e) when (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException("서버 상위 폴더 재확인 시간이 초과되었습니다.", e);
            }
        }
        var state = NameState.Unverified;
        bool stable = CheckDirectory(parent, PlainDirectory, () =>
        {
            state = InspectNames(client.ListDirectory(parent).Select(file => file.Name), leaf, cancellation, missingLeaf);
            return true;
        }, pipelineRecheck ? Recheck : null);
        return stable ? state : NameState.Unverified;
    }

    // Directory enumeration can outlive a change to the path that led to it.
    internal static bool CheckDirectory(string parent, Func<string, bool> plainDirectory, Func<bool> inspect,
        Func<IEnumerable<string>, bool>? recheck = null)
    {
        // Never probe a child until its parent has passed the initial check.
        var parts = parent.Split('/', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<string> Paths()
        {
            string path = "";
            foreach (var part in parts)
            {
                path += "/" + part;
                yield return path;
            }
        }
        return Paths().All(plainDirectory) && inspect() &&
            (recheck == null ? Paths().All(plainDirectory) : recheck(Paths()));
    }

    // Only after the listing, overlap fresh metadata requests for the exact
    // paths checked above. Drain the entire group before reusing this client.
    internal static async Task<bool> RecheckParents(IEnumerable<string> paths,
        Func<string, CancellationToken, Task<bool>> probe, CancellationToken token)
    {
        async Task<bool> Check(string path) => await probe(path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        foreach (var group in paths.Chunk(4))
        {
            var passed = await Task.WhenAll(group.Select(Check)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (Array.Exists(passed, ok => !ok)) return false;
        }
        return true;
    }

    internal enum Confirmation { Unverified, Changed, Confirmed, NameConflict, TemporaryOnly, TemporaryAndTarget,
        BackupChanged, RestoreAvailable, Restored, OriginalPresent }

    // A read handle can still refer to an old file after another client replaces its name.
    // Each call to matches must reopen the path. This is an observation, not a lock.
    internal static Confirmation ConfirmNew(Func<bool> namesIntact, Func<bool> matches)
    {
        if (!namesIntact()) return Confirmation.Unverified;
        for (int i = 0; i < 2; i++)
        {
            bool same = matches();
            if (!namesIntact()) return Confirmation.Unverified;
            if (!same) return Confirmation.Changed;
        }
        return Confirmation.Confirmed;
    }

    internal static PrivateKeyFile? OpenKey(string path, string secret)
    {
        if (path.Length == 0) return null;
        try { return new PrivateKeyFile(path, secret); }
        catch (Exception ex) when (ex is SshException or CryptographicException or FormatException
            or System.Formats.Asn1.AsnContentException or ArgumentException or InvalidOperationException)
        {
            throw new MountPlan.ReadCredentialRejected();
        }
    }

    static ServerIdentity? SavedKey(MountPlan plan, Profile p)
    {
        try { return ServerIdentity.ParseSaved(File.ReadAllText(plan.KnownHosts), p); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool FolderConflicts(MountPlan plan, Profile p, string relative, CancellationToken token)
    {
        var folder = relative.Replace('/', '\\');
        bool Overlap(string? path) => string.IsNullOrEmpty(path) ||
            path.Split('\\').Any(MountPlan.AmbiguousWindowsName) ||
            path.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase) ||
            folder.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase);

        // A saved edit is retained after confirmation. It must not block independent
        // directories forever. Unknown cache layouts and unreadable requests still block.
        var stage = Path.Combine(plan.CachePath(p), "stage");
        foreach (var item in PendingCache.Inspect(plan.WriteRoot(p), token))
            if (Overlap(item.Name) || item.PathOnDisk != Path.Combine(stage, item.Name)) return true;
        return new NewFileRequest(plan, p).Pending().Any(request => Overlap(request.Name));
    }

    static void CheckPending(MountPlan plan, Profile p, string? folder, CancellationToken token)
    {
        try
        {
            if (folder != null ? FolderConflicts(plan, p, folder, token) :
                PendingCache.HasPending(plan.WriteRoot(p)) || new NewFileRequest(plan, p).HasPending())
                throw new Rejected("미전송 파일을 먼저 확인하세요. 서버에 새 항목을 만들지 않았습니다.");
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e is IOException and not Rejected)
        {
            throw new IOException("캐시 상태를 확인할 수 없어 생성을 중단했습니다.", e);
        }
    }

    internal static void ConfigureClient(SftpClient client, MountPlan plan, Profile p, ServerIdentity pin,
        Action<MountPlan.ReadHostKeyFailure>? rejected = null)
    {
        var key = Convert.FromBase64String(pin.PublicKey);
        var timeout = TimeSpan.FromSeconds(p.Timeout > 0 ? p.Timeout : 15);
        client.ConnectionInfo.Timeout = client.OperationTimeout = timeout;
        var algorithms = client.ConnectionInfo.HostKeyAlgorithms;
        foreach (var name in algorithms.Keys.ToArray())
            if (pin.Algorithm == "ssh-rsa" ? name is not ("rsa-sha2-512" or "rsa-sha2-256") : name != pin.Algorithm)
                algorithms.Remove(name);
        if (algorithms.Count == 0) throw new MountPlan.ReadHostKeyFailure(false);
        client.HostKeyReceived += (_, e) =>
        {
            var current = SavedKey(plan, p);
            e.CanTrust = current == pin && CryptographicOperations.FixedTimeEquals(key, e.HostKey);
            if (!e.CanTrust) rejected?.Invoke(new MountPlan.ReadHostKeyFailure(current != null));
        };
    }

    internal static void Create(MountPlan plan, Profile p, string secret, string value, bool folder,
        CancellationToken cancellation, bool allowIndependentFolder = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (p.ReadOnly || p.Id == Guid.Empty) throw new Rejected("새 파일·폴더 생성이 허용되지 않은 드라이브입니다.");
        string relative = RelativePath(p, value);
        if (Reserved(relative)) throw new Rejected("DK-Drive 내부 파일 이름은 사용할 수 없습니다.");
        var pin = SavedKey(plan, p) ?? throw new MountPlan.ReadHostKeyFailure(false);
        string? requestedFolder = folder && allowIndependentFolder ? relative : null;
        CheckPending(plan, p, requestedFolder, cancellation);
        bool submitted = false;
        MountPlan.ReadHostKeyFailure? trustFailure = null;
        try
        {
            using var privateKey = OpenKey(p.Key, secret);
            using var client = privateKey == null
                ? new SftpClient(p.Host.Trim('[', ']'), p.Port, p.User, secret)
                : new SftpClient(p.Host.Trim('[', ']'), p.Port, p.User, privateKey);
            ConfigureClient(client, plan, p, pin, error => trustFailure = error);
            client.Connect();
            cancellation.ThrowIfCancellationRequested();
            string working = p.Folder.StartsWith('/') ? "/" : client.WorkingDirectory;
            string parent = working.TrimEnd('/');
            foreach (string part in p.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
                parent += "/" + part;
            string target = parent + "/" + relative;
            if (!CheckName(client, target, false, cancellation))
                throw new Rejected("같은 이름의 항목이 있거나 상위 폴더를 확인할 수 없습니다.");
            // Login and directory enumeration can outlive the original local checks.
            cancellation.ThrowIfCancellationRequested();
            CheckPending(plan, p, requestedFolder, cancellation);
            var currentPin = SavedKey(plan, p);
            if (currentPin != pin) throw new MountPlan.ReadHostKeyFailure(currentPin != null);
            cancellation.ThrowIfCancellationRequested();
            submitted = true;
            if (folder) client.CreateDirectory(target);
            else
            {
                // EXCL without truncation. Close can report a delayed rejection.
                using var empty = client.Open(target, FileMode.CreateNew, FileAccess.Write);
            }
            // An idempotent MKDIR cannot establish which client created the directory.
            client.Disconnect();
            client.Connect();
            bool NamesIntact() => (p.Folder.StartsWith('/') || client.WorkingDirectory == working) &&
                CheckName(client, target, true);
            bool Matches()
            {
                var found = client.Get(target);
                return !found.IsSymbolicLink && (folder ? found.IsDirectory : found.IsRegularFile && found.Length == 0);
            }
            if (ConfirmNew(NamesIntact, Matches) != Confirmation.Confirmed)
                throw new IOException("생성한 이름과 형식을 확인할 수 없습니다.");
        }
        catch (Exception) when (trustFailure != null)
        {
            if (!submitted) throw trustFailure;
            throw new IOException("생성 결과 미확인 · 서버 지문을 확인한 뒤 서버 폴더를 확인하세요.", trustFailure);
        }
        catch (MountPlan.ReadCredentialRejected) { throw; }
        catch (SshAuthenticationException) when (!submitted) { throw new MountPlan.ReadCredentialRejected(); }
        catch (Rejected) { throw; }
        catch (MountPlan.ReadHostKeyFailure) { throw; }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or TimeoutException
            or UnauthorizedAccessException or ArgumentException or CryptographicException or IOException or FormatException or NotSupportedException)
        {
            throw new IOException(submitted ? "생성 결과 미확인 · 다시 시도하기 전에 서버 폴더를 확인하세요."
                : "SFTP 연결, 개인키와 폴더 접근 권한을 확인하세요.", ex);
        }
    }
}
