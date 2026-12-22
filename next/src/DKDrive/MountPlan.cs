using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DKDrive;

sealed record MountPlan(string Exe, string Root, string KnownHosts)
{
    internal string? WebDavCaCertificate { get; init; }

    public static MountPlan Default => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DK-Drive", "Next", "rclone.exe"),
        ProfileStore.Home, Path.Combine(ProfileStore.Home, "trust", "unregistered.hosts"));

    public string WriteRoot(Profile p) => Path.Combine(Root, "cache", p.Id.ToString("N"));

    public string CachePath(Profile p)
    {
        var target = Encoding.UTF8.GetBytes(string.Join('\0', p.Protocol, p.Host, p.Port, p.User, p.Folder, p.Https));
        return Path.Combine(Root, "cache", p.Id.ToString("N"), Convert.ToHexString(SHA256.HashData(target)));
    }

    ProcessStartInfo Command(params string[] args)
    {
        var cmd = new ProcessStartInfo(Exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var name in cmd.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToArray())
            cmd.Environment.Remove(name);
        foreach (string arg in args.Concat(["--config", "NUL"])) cmd.ArgumentList.Add(arg);
        return cmd;
    }

    // rclone includes environment overrides in the VFS directory suffix. Reuse the
    // same random obscure output for a saved credential across process restarts.
    public async Task<Profile> Remember(Profile p) =>
        p with { Obscured = await Obscure(p.Secret) };

    static void ValidateRemote(Profile p)
    {
        if (p.Protocol is not ("SFTP" or "WebDAV"))
            throw new IOException("드라이브 설정에서 SFTP 또는 WebDAV 프로토콜을 선택하세요.");
        if (p.Port is < 1 or > 65535)
            throw new IOException("드라이브 설정에서 포트를 1~65535 사이로 입력하세요.");
        if (p.Protocol == "WebDAV" && !DavAddress.ValidHost(p.Host))
            throw new IOException("드라이브 설정에서 WebDAV 서버 주소를 확인하세요.");
        if (p.Protocol == "WebDAV" && !DavAddress.ValidFolder(p.Folder))
            throw new IOException(DavAddress.FolderError);
        var options = Performance.From(p);
        if (options != options.Repair(Performance.For(p.Protocol, "일반 NAS")))
            throw new IOException("드라이브 설정에서 고급 옵션을 확인하고 저장하세요.");
    }

    internal static void ValidateEndpoint(Profile p)
    {
        ValidateRemote(p);
        if (!ProfileStore.ValidDrive(p.Drive))
            throw new IOException("드라이브 설정에서 사용할 문자를 선택하고 저장하세요.");
    }

    // Recovery must not combine previously cached ranges with a new server version.
    // Keep both the saved tuning and the pending edit's cache identity intact.
    internal static Profile RecoveryView(Profile p)
    {
        ValidateEndpoint(p);
        return p with { ReadOnly = true, Cache = "writes", DirTime = 0 };
    }

    public async Task<ProcessStartInfo> Prepare(Profile p, string input, bool readTrial = true,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!readTrial && !p.ReadOnly)
        {
            var items = await Task.Run(() => PendingCache.Inspect(WriteRoot(p)));
            if (items.Count != 0) throw new PendingCache(items);
        }
        ValidateEndpoint(p);
        var (obscured, algorithms) = await Credentials(p, input, cancellation);
        return Build(p, obscured, readTrial, algorithms);
    }

    async Task<(string Obscured, string? Algorithms)> Credentials(Profile p, string input, CancellationToken cancellation)
    {
        // Negotiate the same host key type the user verified. The known_hosts
        // check still validates the actual key bytes for this host and port.
        string? algorithms = p.Protocol == "SFTP" ? ServerIdentity.TrustedAlgorithms(KnownHosts, p) : null;
        string obscured = p.Secret == input && p.Obscured != "" ? p.Obscured : await Obscure(input, cancellation);
        return (obscured, algorithms);
    }

    // Experimental only. The VFS may finish writing locally while SFTP still
    // has a different version. Never treat an empty VFS queue as publication.
    internal async Task<ProcessStartInfo> PrepareLocalStage(Profile p, string input)
    {
        if (p.Protocol != "SFTP" || p.ReadOnly || p.Folder.Contains('"'))
            throw new IOException("격리된 SFTP 쓰기 시험 설정을 확인하세요.");
        var cmd = await Prepare(p, input, false);
        var local = Path.Combine(CachePath(p), "stage");
        Directory.CreateDirectory(local);
        var source = cmd.ArgumentList[1].Replace('\\', '/');
        // A new staging session must not serve stale VFS bytes from a verified edit.
        var overlay = "stage" + Guid.NewGuid().ToString("N");
        var prefix = "RCLONE_CONFIG_" + overlay.ToUpperInvariant() + "_";
        cmd.Environment[prefix + "TYPE"] = "union";
        cmd.Environment[prefix + "UPSTREAMS"] = $"\"{local.Replace('\\', '/')}\" \"{source}:ro\"";
        cmd.Environment[prefix + "ACTION_POLICY"] = "all";
        cmd.Environment[prefix + "CREATE_POLICY"] = "all";
        cmd.Environment[prefix + "SEARCH_POLICY"] = "ff";
        cmd.ArgumentList[1] = overlay + ":";
        return cmd;
    }

    string WorkBase => Path.Combine(Root, "work");
    internal string WorkRoot(Profile p) =>
        Path.Combine(WorkBase, p.Id.ToString("N"), Path.GetFileName(CachePath(p)));

    internal (int Pending, int Copies) ReviewChange(Profile current, Profile? replacement)
    {
        if (replacement != null && CachePath(current) == CachePath(replacement)) return (0, 0);
        // Inspect every pending target for this registration, but only count
        // working copies about to leave the current drive's list.
        return (PendingCache.CountPending(WriteRoot(current)), WorkFiles(WorkRoot(current)).Count());
    }

    // Only a missing directory means there are no copies to review.
    static bool WorkDirectory(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("작업 사본 폴더가 파일 또는 링크로 바뀌었습니다.");
        return true;
    }

    internal List<RecoveryItem> PreviousFiles(Profile[] profiles, CancellationToken cancellation = default,
        Action? archiveUnavailable = null, bool includeCurrentWork = false)
    {
        cancellation.ThrowIfCancellationRequested();
        var registered = profiles.Select(p => p.Id).ToHashSet();
        var files = PendingCache.FromRemovedProfiles(Root, registered, cancellation, archiveUnavailable);
        RecoveryItem.AppendSavedCopies(new ProfileStore(Root).RecoveryRoot, registered, files, cancellation, archiveUnavailable);
        var work = WorkBase;
        List<string> Children(string path) => RecoveryItem.ReviewFolder<string>(() => WorkDirectory(path)
            ? Directory.EnumerateFileSystemEntries(path).Order(StringComparer.OrdinalIgnoreCase).ToList()
            : [], archiveUnavailable);
        var current = profiles.Select(WorkRoot).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int group = 0;
        foreach (var folder in Children(work))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out var id)) continue;
            foreach (var target in Children(folder))
            {
                cancellation.ThrowIfCancellationRequested();
                var hash = Path.GetFileName(target);
                bool active = current.Contains(target);
                if ((active && !includeCurrentWork) || hash.Length != 64 || !hash.All(Uri.IsHexDigit)) continue;
                var copies = RecoveryItem.ReviewFolder(() => WorkCopies(target, cancellation), archiveUnavailable);
                if (copies.Count == 0) continue;
                var source = active ? $"현재 {profiles.First(p => p.Id == id).Drive}" :
                    registered.Contains(id) ? "변경 전" : "삭제 전";
                string label = $"{source} 작업 사본 {++group}";
                foreach (var item in copies)
                    files.Add(item with { RemovedProfileId = id, PreviousWorkGroup = label });
            }
        }
        return files;
    }

    internal List<RecoveryItem> WorkCopies(Profile p) => WorkCopies(WorkRoot(p));

    // Both the change warning and the full list must use the same traversal and link checks.
    IEnumerable<string> WorkFiles(string root)
    {
        RecoveryItem.CheckWorkPath(WorkBase, root);
        if (!WorkDirectory(WorkBase) || !WorkDirectory(Path.GetDirectoryName(root)!) || !WorkDirectory(root))
            return [];
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false };
        return Directory.EnumerateFiles(root, "*", options);
    }

    List<RecoveryItem> WorkCopies(string root, CancellationToken cancellation = default)
    {
        var items = WorkFiles(root)
            .Select(file => { cancellation.ThrowIfCancellationRequested(); return file; })
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(file => new RecoveryItem(file, Path.GetRelativePath(root, file), true, "PC 작업 사본")
                { WorkBase = this.WorkBase }).ToList();
        RecoveryItem.NumberSimilarNames(items);
        return items;
    }

    internal static string WorkCopyName(Profile p, string source)
    {
        var drive = p.Drive + @"\";
        source = source.Replace('/', '\\');
        if (!p.CanCompareFiles || !Path.IsPathFullyQualified(source) ||
            !source.StartsWith(drive, StringComparison.OrdinalIgnoreCase))
            throw new IOException("연결된 SFTP 또는 HTTPS WebDAV 드라이브에서 파일을 선택하세요.");
        // Inspect the picker result before Windows normalizes dots or spaces.
        var name = source[drive.Length..];
        if (name.Split('\\').Any(AmbiguousWindowsName) || Path.GetRelativePath(drive, source) != name)
            throw new IOException("Windows에서 구분하기 어려운 파일 또는 폴더 이름입니다. 경로를 확인하세요.");
        return name;
    }

    internal async Task<RecoveryItem> CreateWorkCopy(Profile p, string secret, string source, CancellationToken cancellation,
        Func<Task<bool>>? confirmDownload = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var name = WorkCopyName(p, source);
        var target = Path.Combine(WorkRoot(p), name);
        var item = new RecoveryItem(target, name, true, "PC 작업 사본") { WorkBase = this.WorkBase };
        string path = ComparisonPath(p, item) ?? throw new IOException("파일 경로를 확인하세요.");
        RecoveryItem.CheckWorkPath(WorkBase, target);
        if (File.Exists(target)) throw new IOException("기존 작업 사본을 유지했습니다. 목록에서 선택하세요.");

        // Incomplete copies must stay outside the editable tree and write-back cache.
        string temp = Path.Combine(Root, Path.GetRandomFileName() + ".partial");
        string verifiedHash;
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            RecoveryItem.VerificationBufferSize, FileOptions.SequentialScan);
        try
        {
            // Keep the same private file across the confirmation and both server reads.
            await using var held = output;
            cancellation.ThrowIfCancellationRequested();
            await using (var input = File.OpenRead(source))
                await input.CopyToAsync(held, cancellation);
            held.Position = 0;
            var match = await CompareFile(p, secret, item, path, cancellation, staged: held);
            if (match is { Equal: false } initial && confirmDownload != null)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!await confirmDownload()) throw new OperationCanceledException();
                cancellation.ThrowIfCancellationRequested();
                await DownloadFile(p, secret, path, held, cancellation);
                held.Position = 0;
                match = await CompareFile(p, secret, item, path, cancellation, staged: held);
                // Bind the retry to the server revision that prompted the confirmation.
                if (match is { } current && current.ServerHash != initial.ServerHash)
                    throw new IOException("확인 중 서버 파일이 바뀌었습니다. 다시 확인한 뒤 사본을 만드세요.");
            }
            if (match?.Equal != true)
                throw new IOException("서버 원본과 일치하는지 확인할 수 없어 사본을 만들지 않았습니다.");
            cancellation.ThrowIfCancellationRequested();
            RecoveryItem.CheckWorkPath(WorkBase, target);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            RecoveryItem.CheckWorkPath(WorkBase, target);
            verifiedHash = match.Value.ServerHash;
            held.Flush(flushToDisk: true);
            await held.DisposeAsync();
            cancellation.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite: false);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
        ClassifyWork(p, path, verifiedHash, verifiedHash);
        return item;
    }

    // A Windows device name still refers to the device when followed by an extension.
    internal static bool AmbiguousWindowsName(string part)
    {
        if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return true;

        int dot = part.IndexOf('.');
        string stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ');
        if (stem.Length is not (3 or 4)) return false;
        stem = stem.ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL") return true;
        return stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "123456789¹²³".Contains(stem[3]);
    }

    internal string? ComparisonPath(Profile p, RecoveryItem item)
    {
        if (item.RemovedProfileId != null || !item.Complete || item.Receipt is { Baseline: null } ||
            string.IsNullOrEmpty(item.Name)) return null;
        if (!p.CanCompareFiles) return null;
        bool dav = p.Protocol == "WebDAV";
        string path = item.Name.Replace('\\', '/');
        // An unpaired surrogate would be sent as a different file name on stdin.
        for (int i = 0; i < path.Length;)
        {
            if (!Rune.TryGetRuneAt(path, i, out var rune)) return null;
            i += rune.Utf16SequenceLength;
        }
        if (path.Split('/').Any(AmbiguousWindowsName)) return null;
        if (Path.GetRelativePath(WorkRoot(p), item.PathOnDisk).Replace('\\', '/') == path) return path;
        var relative = Path.GetRelativePath(CachePath(p), item.PathOnDisk).Replace('\\', '/');
        if (!dav && relative == "stage/" + path) return path;
        var fields = relative.Split('/', 3);
        if (fields.Length != 3 || fields[0] != "vfs" || fields[2] != path) return null;

        // rclone can append an environment override hash in braces to the remote name.
        string remote = fields[1];
        int suffix = remote.IndexOf('{');
        if (suffix >= 0)
        {
            // rclone starts at five characters and extends up to the full base64url MD5.
            int hashLength = remote.Length - suffix - 2;
            if (!remote.EndsWith('}') || hashLength is < 5 or > 22 ||
                remote[(suffix + 1)..^1].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
                return null;
            remote = remote[..suffix];
        }
        if (!dav && remote.StartsWith("stage", StringComparison.Ordinal) &&
            Guid.TryParseExact(remote.AsSpan(5), "N", out _) && remote.Length == 37) return path;
        if (remote != "dk" + p.Id.ToString("N")) return null;

        // WebDAV's root is already in the URL. Only direct SFTP caches include the folder.
        string folder = p.Folder.Trim('/');
        if (dav || folder == "") return path;
        return path.StartsWith(folder + "/", StringComparison.Ordinal) ? path[(folder.Length + 1)..] : null;
    }

    internal enum Comparison { Unknown, Same, Different, LocalChanged, ServerChanged, BothChanged }

    internal Comparison ClassifyWork(Profile profile, string path, string local, string server)
    {
        bool equal = local == server;
        string identity = Path.Combine(WorkRoot(profile), path.Replace('/', '\\'));
        var baseline = new ProfileStore(Root).WorkBaseline(identity, equal ? Convert.FromHexString(server) : null);
        return Classify(local, server, baseline == null ? null : Convert.ToHexString(baseline));
    }

    static Comparison Classify(string local, string server, string? original)
    {
        if (local == server) return Comparison.Same;
        if (original == null) return Comparison.Different;
        if (server == original) return Comparison.LocalChanged;
        if (local == original) return Comparison.ServerChanged;
        return Comparison.BothChanged;
    }

    internal async Task<bool?> CompareServer(Profile p, string input, RecoveryItem item, CancellationToken cancellation) =>
        await CompareDetails(p, input, item, cancellation) switch
        {
            Comparison.Unknown => null,
            Comparison.Same => true,
            _ => false
        };

    // Read the selected object directly via the authenticated remote, bypassing both
    // Explorer and the VFS. A missing hash must never imply an empty file.
    internal sealed record ServerVersion(string WorkFolder, string Path, string Hash);

    internal async Task<Comparison> CompareDetails(Profile p, string input, RecoveryItem item, CancellationToken cancellation) =>
        (await CompareVersions(p, input, item, cancellation)).Status;

    internal async Task<(Comparison Status, ServerVersion? Version)> CompareVersions(
        Profile p, string input, RecoveryItem item, CancellationToken cancellation)
    {
        var path = ComparisonPath(p, item);
        if (path == null) return (Comparison.Unknown, null);
        bool working = Path.GetRelativePath(WorkRoot(p), item.PathOnDisk).Replace('\\', '/') == path;
        var result = await CompareFile(p, input, item, path, cancellation, working);
        if (result is not { } pair) return (Comparison.Unknown, null);
        if (!working) return (Classify(pair.LocalHash, pair.ServerHash, item.Receipt?.Baseline), null);
        var status = await Task.Run(() => ClassifyWork(p, path, pair.LocalHash, pair.ServerHash), cancellation);
        return (status, pair.Equal ? null : new ServerVersion(WorkRoot(p), path, pair.ServerHash));
    }

    internal static string NormalizeExportDestination(string destination)
    {
        // Check before normalization too. Windows can silently trim the final component.
        string leaf = Path.GetFileName(destination);
        destination = Path.GetFullPath(destination);
        if (AmbiguousWindowsName(leaf) ||
            destination[Path.GetPathRoot(destination)!.Length..].Split('\\').Any(AmbiguousWindowsName))
            throw new IOException("Windows에서 사용할 수 있는 새 파일 이름을 선택하세요.");
        return destination;
    }

    internal static string CheckServerDestination(Profile p, string destination)
    {
        destination = NormalizeExportDestination(destination);
        string volume = Path.GetPathRoot(destination)!;
        if (volume.Length != 3 || !char.IsAsciiLetter(volume[0]) ||
            (p.Drive.Length != 0 && volume.StartsWith(p.Drive, StringComparison.OrdinalIgnoreCase)) ||
            new DriveInfo(volume).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("PC 드라이브에서 새 파일 이름을 선택하세요.");
        RecoveryItem.CheckWorkPath(volume, destination);
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("이미 사용 중인 이름입니다. 새 이름을 선택하세요.");
        if (!Directory.Exists(Path.GetDirectoryName(destination)))
            throw new IOException("저장 폴더를 찾을 수 없습니다. 다른 폴더를 선택하세요.");
        return destination;
    }

    internal Task ExportLocalCopy(RecoveryItem item, string destination, CancellationToken cancellation) =>
        (item with { ExportExcludedRoot = Root }).CopyTo(destination, cancellation);

    internal string CheckExportDestination(Profile p, string destination)
    {
        destination = CheckServerDestination(p, destination);
        // A downloaded server version must never become a pending PC edit.
        if (destination.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root)) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new IOException("DK-Drive 데이터 폴더 밖에 새 파일을 저장하세요.");
        return destination;
    }

    internal async Task SaveServerVersion(Profile p, string secret, RecoveryItem item, ServerVersion version,
        string destination, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var path = ComparisonPath(p, item);
        if (path == null || path != version.Path || version.WorkFolder != WorkRoot(p) ||
            Path.GetRelativePath(WorkRoot(p), item.PathOnDisk).Replace('\\', '/') != path)
            throw new IOException("작업 사본을 선택하고 서버와 다시 비교하세요.");

        destination = CheckExportDestination(p, destination);
        string volume = Path.GetPathRoot(destination)!;

        // Bind the download to the exact comparison. Never update the work baseline here.
        string temp = Path.Combine(Root, Path.GetRandomFileName() + ".partial");
        await using var held = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            RecoveryItem.VerificationBufferSize, FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        await DownloadFile(p, secret, path, held, cancellation);
        held.Position = 0;
        var match = await CompareFile(p, secret, item, path, cancellation, staged: held);
        if (match is not { Equal: true } verified || verified.ServerHash != version.Hash)
            throw new IOException("서버 내용이 바뀌었거나 확인할 수 없습니다. 다시 비교하세요.");
        await RecoveryItem.WriteVerified(held, Convert.FromHexString(version.Hash), destination, volume, cancellation);
    }

    internal sealed class ReadCredentialRejected() : IOException("인증 실패 · 다음 시도에서 인증 정보를 다시 입력하세요.");

    internal enum ReadIssue { None, Credentials, KeyUnknown, KeyMismatch }

    internal sealed class ReadHostKeyFailure(bool mismatch) : IOException(mismatch
        ? "서버 지문 불일치 · 서버 읽기 중지 · 관리자에게 확인하세요."
        : "서버 지문 미확인 · 서버 읽기 중지 · 등록된 지문을 확인하세요.")
    {
        internal bool Mismatch => mismatch;
    }

    // In "ERROR : path: Failed to ..." the path itself may look like a diagnostic.
    internal static int DiagnosticOffset(ReadOnlySpan<char> line)
    {
        const string prefix = "ERROR : ";
        int error = line.IndexOf(prefix, StringComparison.Ordinal);
        if (error < 0) return 0;
        int path = error + prefix.Length;
        int separator = line[path..].IndexOf(": ", StringComparison.Ordinal);
        if (separator < 0) return 0;
        int body = path + separator + 2;
        return line[body..].StartsWith("Failed to ", StringComparison.OrdinalIgnoreCase) ? body : 0;
    }

    internal static async Task<ReadIssue> ReadDiagnostic(TextReader reader, bool sftp)
    {
        var issue = ReadIssue.None;
        void Inspect(ReadOnlySpan<char> line)
        {
            if (issue == ReadIssue.KeyMismatch) return;
            var text = line[DiagnosticOffset(line)..];
            if (sftp && text.Contains("knownhosts: key mismatch", StringComparison.OrdinalIgnoreCase))
                issue = ReadIssue.KeyMismatch;
            else if (sftp && (text.Contains("knownhosts: key is unknown", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("no common algorithm for host key", StringComparison.OrdinalIgnoreCase)))
                issue = ReadIssue.KeyUnknown;
            else if (issue == ReadIssue.None && (text.Contains("401 Unauthorized", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("ssh: unable to authenticate", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("decryption password incorrect", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("private key is passphrase protected", StringComparison.OrdinalIgnoreCase)))
                issue = ReadIssue.Credentials;
        }

        // Wait for the path separator even when the name straddles two reads.
        // Bound memory on unterminated output and keep split error tokens intact.
        var buffer = new char[4096];
        int retained = 0;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(retained)).ConfigureAwait(false)) > 0)
        {
            if (issue == ReadIssue.KeyMismatch) continue;
            int end = retained + count;
            int start = 0;
            for (int i = retained; i < end; i++)
            {
                if (buffer[i] is not ('\r' or '\n')) continue;
                Inspect(buffer.AsSpan(start, i - start));
                start = i + 1;
            }
            retained = end - start;
            if (start > 0) buffer.AsSpan(start, retained).CopyTo(buffer);
            if (retained < buffer.Length) continue;
            if (buffer.Length < 65536) Array.Resize(ref buffer, buffer.Length * 2);
            else
            {
                Inspect(buffer);
                retained = 48;
                buffer.AsSpan(buffer.Length - retained).CopyTo(buffer);
            }
        }
        if (retained > 0) Inspect(buffer.AsSpan(0, retained));
        return issue;
    }

    internal static async Task<T> RunReadProcess<T>(ProcessStartInfo cmd, CancellationToken cancellation,
        Func<Process, Task<T>> read)
    {
        cancellation.ThrowIfCancellationRequested();
        using var process = Process.Start(cmd)!;
        bool sftp = cmd.Environment.Any(pair => pair.Key.StartsWith("RCLONE_CONFIG_", StringComparison.OrdinalIgnoreCase)
            && pair.Key.EndsWith("_TYPE", StringComparison.OrdinalIgnoreCase)
            && pair.Value == "sftp");
        cmd.Environment.Clear();
        bool serverRead = cmd.ArgumentList.FirstOrDefault() is "hashsum" or "cat";
        var error = ReadDiagnostic(process.StandardError, sftp);
        // Redirected pipes may still be waiting when the user cancels. Only stop this
        // short-lived reader, never the mounted drive or a transfer worker.
        void StopReader()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
        }
        ReadIssue issue;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? pipeFailure = null;
        T result;
        try
        {
            using var registration = cancellation.Register(() =>
            {
                try { StopReader(); }
                catch (System.ComponentModel.Win32Exception) { } // Retry in finally, outside the UI cancel callback.
            });
            cancellation.ThrowIfCancellationRequested();
            result = await read(process);
        }
        catch (Exception e) when (cancellation.IsCancellationRequested && e is IOException or InvalidOperationException)
        {
            throw new OperationCanceledException("읽기를 취소했습니다.", e, cancellation);
        }
        // Windows ERROR_BROKEN_PIPE, ERROR_NO_DATA or ERROR_PIPE_NOT_CONNECTED.
        catch (IOException errorReading) when (serverRead &&
            unchecked((uint)errorReading.HResult) is 0x8007006D or 0x800700E8 or 0x800700E9)
        {
            // An early server rejection can close stdin before we finish sending the path.
            // Let stderr finish before deciding whether the pipe error is the cause.
            pipeFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errorReading);
            result = default!;
        }
        finally
        {
            StopReader();
            await process.WaitForExitAsync();
            issue = await error;
        }
        cancellation.ThrowIfCancellationRequested();
        if (serverRead && process.ExitCode != 0)
        {
            if (issue == ReadIssue.Credentials) throw new ReadCredentialRejected();
            if (issue is ReadIssue.KeyMismatch or ReadIssue.KeyUnknown)
                throw new ReadHostKeyFailure(issue == ReadIssue.KeyMismatch);
        }
        pipeFailure?.Throw();
        return result;
    }

    internal async Task<ProcessStartInfo> ReadCommand(Profile p, string input, bool hash, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidateRemote(p);
        var (obscured, algorithms) = await Credentials(p, input, cancellation);
        // Recovery can read a verified remote even when the local drive letter needs repair.
        string remote = RemotePath(p);
        string[] operation = hash ? ["hashsum", "sha256", remote, "--download"] : ["cat", remote];
        var cmd = Command([.. operation, "--files-from-raw", "-", "--no-traverse",
            "--retries", "1", "--low-level-retries", "1"]);
        ConfigureRemote(cmd, p, obscured, algorithms);
        AddTransferOptions(cmd, p);
        cmd.RedirectStandardInput = true;
        cmd.StandardInputEncoding = new UTF8Encoding(false);
        return cmd;
    }

    async Task DownloadFile(Profile p, string input, string path, Stream output, CancellationToken cancellation)
    {
        var cmd = await ReadCommand(p, input, hash: false, cancellation);
        cancellation.ThrowIfCancellationRequested();
        output.Position = 0;
        output.SetLength(0);
        bool received = await RunReadProcess(cmd, cancellation, async process =>
        {
            await process.StandardInput.WriteLineAsync(path);
            process.StandardInput.Close();
            await process.StandardOutput.BaseStream.CopyToAsync(output, cancellation);
            await process.WaitForExitAsync(cancellation);
            return process.ExitCode == 0;
        });
        if (!received) throw new IOException("서버에서 파일을 받지 못했습니다.");
    }

    internal static async Task<string?> ReadHashReply(Stream output, string path, CancellationToken cancellation)
    {
        // Accept one SHA-256 record only. Compare the raw UTF-8 path without
        // replacement characters or normalization. Read one byte beyond CRLF.
        byte[] suffix = Encoding.UTF8.GetBytes("  " + path);
        int length = 64 + suffix.Length;
        byte[] bytes = new byte[length + 3];
        int count = await output.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellation);
        if (count < length || !bytes.AsSpan(64, suffix.Length).SequenceEqual(suffix)) return null;
        var ending = bytes.AsSpan(length, count - length);
        if (!ending.IsEmpty && !ending.SequenceEqual("\n"u8) && !ending.SequenceEqual("\r\n"u8)) return null;
        for (int i = 0; i < 64; i++)
            if (!char.IsAsciiHexDigit((char)bytes[i])) return null;
        return Encoding.ASCII.GetString(bytes, 0, 64).ToUpperInvariant();
    }

    async Task<(bool Equal, string ServerHash, string LocalHash)?> CompareFile(Profile p, string input, RecoveryItem item,
        string path, CancellationToken cancellation, bool working = false, Stream? staged = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var cmd = await ReadCommand(p, input, hash: true, cancellation);
        using var local = staged == null ? item.OpenSource() : null;
        var prior = local == null ? null : await item.CheckedHash(local, cancellation);
        // Editors replace working files by name. Release only those while the server responds.
        if (working) local?.Dispose();
        return await RunReadProcess<(bool, string, string)?>(cmd, cancellation, async process =>
        {
            var (digest, serverHash) = await ReadComparison(process.StandardInput, process.StandardOutput.BaseStream,
                path, item, prior, staged, cancellation);
            if (serverHash == null) return null;
            await process.WaitForExitAsync(cancellation);
            if (process.ExitCode != 0) return null;
            if (working)
            {
                using var current = item.OpenSource();
                await (item with { InspectedHash = digest }).CheckedHash(current, cancellation);
            }
            var localHash = Convert.ToHexString(digest);
            return (localHash == serverHash, serverHash, localHash);
        });
    }

    internal static async Task<(byte[] Digest, string? ServerHash)> ReadComparison(TextWriter request, Stream reply,
        string path, RecoveryItem item, byte[]? prior, Stream? staged, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        await request.WriteLineAsync(path);
        request.Close();
        // Only the private, exclusively held partial file can be hashed while the server reads.
        // Ordinary files already have a digest from before the request.
        var digest = prior ?? await item.CheckedHash(staged!, cancellation);
        return (digest, await ReadHashReply(reply, path, cancellation));
    }

    async Task<string> Obscure(string secret, CancellationToken cancellation = default)
    {
        if (secret.Length == 0) return "";
        var cmd = Command("obscure", "-");
        cmd.RedirectStandardInput = true;
        cmd.StandardInputEncoding = new UTF8Encoding(false);
        return await RunReadProcess(cmd, cancellation, async process =>
        {
            await process.StandardInput.WriteLineAsync(secret);
            process.StandardInput.Close();
            string result = (await process.StandardOutput.ReadToEndAsync(cancellation)).Trim();
            await process.WaitForExitAsync(cancellation);
            if (process.ExitCode != 0 || result.Length == 0) throw new IOException("인증 정보를 전달할 수 없습니다.");
            return result;
        });
    }

    public ProcessStartInfo Build(Profile p, string obscured, bool readTrial = true, string? algorithms = null)
    {
        ValidateEndpoint(p);
        string path = RemotePath(p);
        bool sftp = p.Protocol == "SFTP";
        var cmd = Command("mount", path, p.Drive, "--cache-dir", readTrial || p.ReadOnly ? Path.Combine(Root, "read-cache", p.Id.ToString("N"), Path.GetFileName(CachePath(p))) : CachePath(p),
            "--vfs-cache-mode", p.Cache, "--vfs-write-back", p.WriteBack + "s", "--dir-cache-time", p.DirTime + "s",
            "--vfs-cache-max-size", p.SizeGB + "G", "--vfs-cache-max-age", p.Hours + "h", "--buffer-size", p.BufferMB + "M",
            "--rc", "--rc-addr", "127.0.0.1:0");
        ConfigureRemote(cmd, p, obscured, algorithms);
        if (p.Network) cmd.ArgumentList.Add("--network-mode");
        if (!string.IsNullOrWhiteSpace(p.Name))
        {
            // A distinct UNC namespace lets two profiles use the same display name.
            var invalid = Path.GetInvalidFileNameChars();
            string label = string.Concat(p.Name.Select(c => invalid.Contains(c) ? '_' : c)).TrimEnd(' ', '.');
            cmd.ArgumentList.Add("--volname");
            // rclone truncates the entire --volname to 32 characters on Windows.
            // A truncated UNC prefix can make the drive inaccessible.
            string prefix = p.Network ? $@"\\DK-{p.Drive[0]}\" : "";
            int limit = 32 - prefix.Length;
            if (label.Length > limit)
                label = label[..(char.IsHighSurrogate(label[limit - 1]) ? limit - 1 : limit)].TrimEnd(' ', '.');
            cmd.ArgumentList.Add(prefix + (label.Length == 0 ? "DK-Drive" : label));
        }
        if (readTrial || p.ReadOnly)
        {
            cmd.ArgumentList.Add("--read-only");
            // The general NAS directory cache and the SFTP idle pool otherwise expire together.
            if (sftp && p.Usage == "일반 NAS")
            {
                var options = Performance.From(p);
                var nas = Performance.For("SFTP", p.Usage);
                // Preserve idle pooling for both older 32 MiB presets and their default-request variants.
                var previous = nas with { Cache = "writes", DirTime = 0, BufferMB = 32, SftpRequests = options.SftpRequests };
                bool legacy = options.SftpRequests is 0 or 4 &&
                    (options == previous || options == (previous with { Cache = "full", DirTime = 60 }));
                if (legacy || options == nas || options == (nas with { SftpRequests = 0 }))
                {
                    cmd.ArgumentList.Add("--sftp-idle-timeout");
                    cmd.ArgumentList.Add("120s");
                }
            }
        }
        AddTransferOptions(cmd, p);
        cmd.Environment["RCLONE_RC_USER"] = "dk";
        cmd.Environment["RCLONE_RC_PASS"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        return cmd;
    }

    static string RemotePath(Profile p) => RemoteName(p) + ":" + (p.Protocol == "SFTP" ? p.Folder : "");
    static string RemoteName(Profile p) => "dk" + p.Id.ToString("N");

    void ConfigureRemote(ProcessStartInfo cmd, Profile p, string obscured, string? algorithms)
    {
        string remote = RemoteName(p);
        bool sftp = p.Protocol == "SFTP";
        void Field(string key, string value) => cmd.Environment[$"RCLONE_CONFIG_{remote.ToUpperInvariant()}_{key}"] = value;
        Field("TYPE", sftp ? "sftp" : "webdav");
        Field("USER", p.User);
        if (sftp)
        {
            Field("HOST", p.Host);
            Field("PORT", p.Port.ToString());
            Field("KNOWN_HOSTS_FILE", KnownHosts);
            if (algorithms != null) Field("HOST_KEY_ALGORITHMS", algorithms);
            Field("SHELL_TYPE", "none");
            if (p.Key != "") Field("KEY_FILE", p.Key);
        }
        else
        {
            var uri = new UriBuilder(p.Https ? "https" : "http", p.Host, p.Port, string.Join("/", p.Folder.Trim('/').Split('/').Select(Uri.EscapeDataString)) + "/");
            Field("URL", uri.Uri.AbsoluteUri);
            Field("VENDOR", "other");
            if (p.Https && WebDavCaCertificate != null) cmd.Environment["RCLONE_CA_CERT"] = WebDavCaCertificate;
        }
        if (obscured != "") Field(sftp && p.Key != "" ? "KEY_FILE_PASS" : "PASS", obscured);
    }

    static void AddTransferOptions(ProcessStartInfo cmd, Profile p)
    {
        void Optional(string option, int value, string unit)
        {
            if (value == 0) return;
            cmd.ArgumentList.Add(option);
            cmd.ArgumentList.Add(value + unit);
        }
        if (p.Protocol == "SFTP") Optional("--sftp-concurrency", p.SftpRequests, "");
        Optional("--transfers", p.Transfers, "");
        Optional("--bwlimit", p.Bandwidth, "M");
        Optional("--contimeout", p.Timeout, "s");
    }
}
