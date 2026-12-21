using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;

namespace DKDrive;

sealed class NetworkUnavailable() : IOException("서버에 연결할 수 없습니다. 네트워크와 포트를 확인하세요.");

sealed class UploadHold(string status, string[] files) : IOException($"{status} · 연결 해제를 보류했습니다.")
{
    public string[] Files { get; } = files;
}

enum Phase { Offline, Starting, Online, Stopping, Failed }

sealed partial class Mount : IDisposable
{
    readonly HttpClient rc = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(4) };
    readonly Process process = new();
    SafeFileHandle? readOnlyJob;
    readonly TaskCompletionSource<Uri> endpoint = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal const string CredentialFailure = "인증에 실패했습니다. 계정과 암호 또는 키 파일을 확인하세요.";
    // Refresh may clear a transient warning, but cannot validate previously rejected credentials.
    volatile bool credentialRejected;
    internal bool CredentialRejected => credentialRejected;
    volatile string? trustFailure;
    enum KeyWarning { None, Unavailable, Mismatch }
    volatile KeyWarning keyWarning;
    internal bool HostKeyReview => keyWarning != KeyWarning.None;
    // A mount starts once. Online refreshes use failureVersion, not this one-shot signal.
    readonly TaskCompletionSource startupRejected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal string? TrustFailure => trustFailure;
    internal string MarkHostKeyUnavailable() =>
        ReportTrustFailure("등록된 서버 지문 미확인 · 자동 확인 중지 · 등록 기록을 확인하세요.", KeyWarning.Unavailable);
    internal string MarkHostKeyMismatch() =>
        ReportTrustFailure("서버 지문 불일치 · 자동 확인 중지 · 등록된 지문을 확인하세요.", KeyWarning.Mismatch);
    string Failure => trustFailure ?? "서버 주소, 계정, 경로와 WinFsp 설치를 확인하세요.";
    volatile bool networkFailure;
    internal bool NetworkFailure => networkFailure;
    readonly Lock failureLock = new();
    int failureVersion;
    internal int FailureVersion { get { lock (failureLock) return failureVersion; } }

    string ReportTrustFailure(string warning, KeyWarning key = KeyWarning.None)
    {
        lock (failureLock)
        {
            failureVersion++;
            if (warning == CredentialFailure) credentialRejected = true;
            if (key < keyWarning) return trustFailure!;
            keyWarning = key;
            trustFailure = warning;
            startupRejected.TrySetResult();
            return warning;
        }
    }

    internal bool TryClearFailure(int observed, bool hostKeyMatched = false)
    {
        lock (failureLock)
        {
            if (observed != failureVersion || (HostKeyReview && !hostKeyMatched)) return false;
            keyWarning = KeyWarning.None;
            networkFailure = false;
            trustFailure = null;
            return true;
        }
    }

    // Owned by the UI thread. A replacement mount must not inherit the request.
    internal bool ResumePending { get; set; }
    internal bool StopRequested { get; private set; }
    public Phase State { get; private set; }
    bool started;
    string? localStage, writeRoot, activeCachePath;
    const string Staged = "PC 저장본 있음 · 서버 미전송";
    internal int ProcessId => process.Id;
    public bool Running => started && !process.HasExited;
    public bool Accessible(string drive) => Running && Directory.Exists(drive + @"\") && Running;

    // Refresh calls are serialized on the UI thread. A timeout stops the wait,
    // but Windows may still be checking the directory after this mount closes.
    Task<bool>? accessProbe;
    internal Task<bool> ProbeAccess(Func<Task<bool>> start, TimeSpan timeout)
    {
        if (accessProbe is { IsCompleted: false }) return Task.FromResult(false);
        accessProbe = start();
        return accessProbe.WaitAsync(timeout);
    }

    internal async Task<bool> AccessibleAsync(string drive) =>
        Running && await ProbeAccess(() => Task.Run(() => Directory.Exists(drive + @"\")), TimeSpan.FromSeconds(5))
        && Running;

    void ReadError(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is string line) ReadErrorLine(line);
    }

    void ReportNetworkFailure()
    {
        lock (failureLock)
        {
            failureVersion++;
            networkFailure = true;
        }
    }

    internal void ReadErrorLine(string line)
    {
        const string prefix = "Serving remote control on http://127.0.0.1:";
        int start = line.IndexOf(prefix, StringComparison.Ordinal);
        if (start >= 0 && int.TryParse(line[(start + prefix.Length)..].TrimEnd('/'), out int port))
            endpoint.TrySetResult(new Uri($"http://127.0.0.1:{port}/"));
        ClassifyFailure(line[MountPlan.DiagnosticOffset(line)..]);
    }

    void ClassifyFailure(string line, bool rootListing = false)
    {
        bool Has(string message) => line.Contains(message, StringComparison.OrdinalIgnoreCase);
        // A remote path may itself contain ": ". Skip it for network hints,
        // without concealing an earlier trust failure in an ambiguous message.
        const string marker = "ERROR : ";
        int prefix = line.IndexOf(marker, StringComparison.Ordinal);
        int body = prefix < 0 ? -1 : line.IndexOf(": Failed to ", prefix + marker.Length, StringComparison.OrdinalIgnoreCase);
        bool Network(string text) => line.AsSpan(body < 0 ? 0 : body + 2).Contains(text, StringComparison.OrdinalIgnoreCase);
        if (Network("connection refused") || Network("i/o timeout") || Network("no such host") ||
            Network("network is unreachable") || Network("connectex:") || Network("connection reset") ||
            Network("connection lost") || Network("forcibly closed"))
            ReportNetworkFailure();
        const string folderDenied = "접근이 거부되었습니다. 계정의 폴더 권한을 확인하세요.";
        if (Has("knownhosts: key mismatch"))
            ReportTrustFailure("등록한 서버 지문과 다릅니다. 연결을 중지했습니다. 관리자에게 확인하세요.", KeyWarning.Mismatch);
        else if (Has("knownhosts:") || Has("no common algorithm for host key") ||
            Has("host key verification failed") || Has("host key mismatch") || Has("host key has changed") ||
            Has("failed to load knownhosts") || Has("failed to parse knownhosts"))
            ReportTrustFailure("서버 지문 미확인 · 서버 주소, 포트와 등록된 키 종류를 확인하세요.", KeyWarning.Unavailable);
        else if (Has("failed to parse private key file:"))
            ReportTrustFailure(Has("decryption password incorrect") || Has("passphrase protected")
                ? CredentialFailure : "개인키 형식과 키 암호를 확인하세요. 호환되는 PEM 키를 선택하세요.");
        else if (Has("x509:") || (Has("tls:") && Has("certificate")) || Has("certificate verify failed") ||
            Has("certificate signed by") || Has("certificate has expired") || Has("certificate is not valid"))
            ReportTrustFailure("서버 인증서와 주소를 확인하세요.");
        else if (Has("403 Forbidden")) ReportTrustFailure(folderDenied);
        else if (Has("failed to read private key file"))
            ReportTrustFailure("개인키 파일 경로와 읽기 권한을 확인하세요.");
        else if (Has("unable to authenticate") || Has("failed to authenticate") || Has("401 Unauthorized"))
            ReportTrustFailure(CredentialFailure);
        // An unreadable SFTP file does not imply that the drive root is inaccessible.
        else if (rootListing && (Has("permission denied") || Has("SSH_FX_PERMISSION_DENIED")))
            ReportTrustFailure(folderDenied);
    }

    internal static bool? CheckRoot(string drive)
    {
        // Listing succeeds even for an empty root. Avoid a separate metadata
        // request on every successful mount, especially on network drives.
        string root = drive + @"\";
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
            _ = entries.MoveNext();
            return true;
        }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException)
        {
            // A drive letter can appear before WinFsp accepts filesystem calls.
            return Directory.Exists(root) ? null : false;
        }
    }

    internal async Task<bool> WaitForRoot(Task<bool?> probe, Task exited, Task deadline, TimeSpan limit)
    {
        // The root probe shares the startup deadline with RC and drive assignment.
        try
        {
            await Task.WhenAny(probe, exited, deadline, startupRejected.Task).WaitAsync(limit);
        }
        catch (TimeoutException) when (TrustFailure != null) { throw new IOException(Failure); }
        if (TrustFailure != null) throw new IOException(Failure);
        if (deadline.IsCompleted) throw new TimeoutException();
        if (exited.IsCompleted) return false;
        return await probe ?? throw new IOException(Failure);
    }

    // A local drive label can itself be "--read-only" or "--contimeout".
    internal static int OptionIndex(ProcessStartInfo cmd, string option)
    {
        for (int i = 0; i < cmd.ArgumentList.Count; i++)
        {
            if (cmd.ArgumentList[i] == "--volname") { i++; continue; }
            if (cmd.ArgumentList[i] == option) return i;
        }
        return -1;
    }

    public async Task Start(ProcessStartInfo cmd, string drive)
    {
        if (State != Phase.Offline) throw new InvalidOperationException();
        if (cmd.ArgumentList.Count > 1 && cmd.ArgumentList[0] == "mount" && OptionIndex(cmd, "--read-only") < 0)
        {
            int cache = OptionIndex(cmd, "--cache-dir");
            if (cache < 0 || cache + 1 >= cmd.ArgumentList.Count)
                throw new IOException("쓰기 캐시 경로를 확인할 수 없습니다.");
            var target = cmd.ArgumentList[cache + 1];
            writeRoot = Directory.GetParent(target)?.FullName ?? throw new IOException("쓰기 캐시 경로를 확인할 수 없습니다.");
            if (cmd.ArgumentList[1].StartsWith("stage", StringComparison.Ordinal))
                localStage = Path.Combine(target, "stage");
        }
        State = Phase.Starting;
        process.StartInfo = cmd;
        process.ErrorDataReceived += ReadError;
        Task? exited = null;
        var auth = Encoding.UTF8.GetBytes("dk:" + cmd.Environment["RCLONE_RC_PASS"]);
        rc.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(auth));
        try
        {
            if (cmd.ArgumentList.FirstOrDefault() == "mount" && OptionIndex(cmd, "--read-only") >= 0)
                readOnlyJob = ReadOnlyJob.Create();
#if WINFSP_DEV
            pc?.Configure(cmd);
#endif
            process.Start();
            started = true;
            if (readOnlyJob != null) ReadOnlyJob.Attach(readOnlyJob, process.SafeHandle);
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            cmd.Environment.Clear();
            exited = process.WaitForExitAsync();
            int index = OptionIndex(cmd, "--contimeout");
            int seconds = index >= 0 ? int.Parse(cmd.ArgumentList[index + 1].TrimEnd('s')) : 60;
            var deadline = Task.Delay(TimeSpan.FromSeconds(seconds + 5));
            await Task.WhenAny(endpoint.Task, exited, deadline, startupRejected.Task);
#if WINFSP_DEV
            if (pc != null && endpoint.Task.IsCompletedSuccessfully && Running && TrustFailure == null && !deadline.IsCompleted)
                await Task.Run(() => pc.Attach(endpoint.Task.Result.Port));
#endif
            // RC can start before WinFsp assigns the letter. Poll the local drive list
            // briefly, then back off for slow servers without probing missing paths.
            int probe = 0;
            while (!exited.IsCompleted && !deadline.IsCompleted && TrustFailure == null)
            {
                if (Running && Environment.GetLogicalDrives().Contains(drive + @"\", StringComparer.OrdinalIgnoreCase) &&
                    await WaitForRoot(Task.Run(() => CheckRoot(drive)), exited, deadline, TimeSpan.FromSeconds(seconds)))
                {
                    if (!Running || exited.IsCompleted || deadline.IsCompleted || TrustFailure != null) break;
                    rc.BaseAddress = await endpoint.Task;
                    State = Phase.Online;
                    return;
                }
                await Task.WhenAny(exited, deadline, startupRejected.Task, Task.Delay(probe++ < 40 ? 25 : 150));
            }
            if (deadline.IsCompleted && trustFailure == null) throw new TimeoutException();
            if (NetworkFailure && trustFailure == null) throw new NetworkUnavailable();
            throw new IOException(Failure);
        }
        catch (Exception error)
        {
            State = Phase.Failed;
#if WINFSP_DEV
            pc?.Dispose();
#endif
            if (Running) process.Kill();
            exited ??= started ? process.WaitForExitAsync() : Task.CompletedTask;
            if (await StartupFailure(error, exited) is IOException failure) throw failure;
            throw;
        }
    }

    internal async Task<IOException?> StartupFailure(Exception error, Task exited)
    {
        // HasExited can become true before the final stderr callbacks run.
        // A late login or host key warning must win over a transport error.
        await exited.ConfigureAwait(false);
#if WINFSP_DEV
        if (pc != null || error is PcDrive.RootRequestFailure)
        {
            if (TrustFailure is string warning) return new IOException(warning, error);
            // A 5xx alone does not distinguish an outage from a backend rejection.
            if (error is PcDrive.RootRequestFailure { InnerException: HttpRequestException request } &&
                (request.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded ||
                 (int?)request.StatusCode >= 500 && NetworkFailure))
                return new NetworkUnavailable();
        }
#endif
        return error is (TimeoutException or NetworkUnavailable) && TrustFailure != null
            ? new IOException(Failure, error) : null;
    }

    static readonly JsonDocumentOptions RcJson = new() { AllowDuplicateProperties = false };

    // Duplicate-name checks decode property names during parsing. String values
    // are decoded later. Either step can reject malformed Unicode.
    static JsonElement RcReply(byte[] response)
    {
        try
        {
            var data = JsonElement.Parse(response, RcJson);
            // An error alongside a success payload cannot confirm a refresh or a safe stop.
            return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("error", out _) ? default : data;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return default; }
    }

    static string? RcText(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    public async Task<bool> RefreshDirectories()
    {
#if WINFSP_DEV
        // WinFsp reads the backend directly. The separate WebDAV VFS may
        // still be starting when the drive is already serving files.
        if (Editing) return await pc!.RefreshRoot(rc.BaseAddress!.Port);
#endif
        // Invalidate nested listings without crawling the entire NAS.
        using var forget = await rc.PostAsync("vfs/forget", null);
        forget.EnsureSuccessStatusCode();
        var cleared = RcReply(await forget.Content.ReadAsByteArrayAsync());
        if (cleared.ValueKind != JsonValueKind.Object || !cleared.TryGetProperty("forgotten", out var forgotten) ||
            forgotten.ValueKind != JsonValueKind.Array) return false;

        using var refresh = await rc.PostAsync("vfs/refresh", null);
        refresh.EnsureSuccessStatusCode();
        return CheckRootRefresh(await refresh.Content.ReadAsByteArrayAsync());
    }

    internal bool CheckRootRefresh(byte[] response)
    {
        var data = RcReply(response);
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("result", out var result) ||
            result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("", out var root) ||
            RcText(root) is not string status) return false;
        if (status == "OK") return true;

        // vfs/refresh may return HTTP 200 with a TLS or login failure only
        // in the root result. Never treat that text as a startup endpoint.
        ClassifyFailure(status, rootListing: true);
        return false;
    }

    // A flushed but still open file can be dirty before it appears in vfs/queue.
    Task<List<RecoveryItem>> PendingItems() => Task.Run(() => PendingCache.Inspect(writeRoot!));

    bool ConfirmedStage(RecoveryItem item) => item.Complete &&
        item.PathOnDisk.StartsWith(localStage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal async Task<string?> RefreshStatus(int observed, bool hostKeyMatched)
    {
        if (!await RefreshDirectories()) return null;
#if WINFSP_DEV
        // The read-only bridge has no VFS disk cache. Only WinFsp knows
        // whether local edits exist. Keep the generation and identity checks.
        if (Editing)
        {
            if (!Running || !TryClearFailure(observed, hostKeyMatched)) return null;
            pc!.Resume();
            if (!await pc.RefreshOpenDirectories()) return null;
            return Running && FailureVersion == observed && TrustFailure == null ? EditStatus : null;
        }
#endif
        string status = await TransferStatus();
        // An unreadable stats reply cannot establish that a trust warning is resolved.
        // A reported transfer failure, however, is a valid reply and must remain visible.
        if (TrustFailure != null && status is not ("준비" or "전송 대기" or "전송 중" or "전송 실패")) return null;
        // A successful older request cannot dismiss a warning received in flight.
        return TryClearFailure(observed, hostKeyMatched) ? status : null;
    }

    public async Task<string> TransferStatus() => (await CheckTransfers()).Status;

    // Only the hold message for this check can reuse its disk inspection.
    // A subsequent stop or a post-verification check always reads the cache again.
    async Task<(string Status, List<RecoveryItem>? Items)> CheckTransfers()
    {
        activeCachePath = null;
        using var result = await rc.PostAsync("vfs/stats", null);
        result.EnsureSuccessStatusCode();
        try
        {
            string status = ParseTransferStatus(await result.Content.ReadAsByteArrayAsync(), out activeCachePath);
            if (writeRoot == null) return (status, null);
            if (localStage != null && status is "전송 중" or "전송 대기") return ("PC 저장 중 · 서버 미전송", null);
            if (status != "준비") return (status, null);
            var items = await PendingItems();
            if (items.Count != 0)
            {
                if (localStage == null) return (items.All(item => item.Complete) ? "전송 대기" : "전송 상태 미확인", items);
                if (!items.All(ConfirmedStage)) return ("PC 저장 상태 미확인 · 서버 미전송", items);
            }
            // Stats and cache inspection are separate snapshots. A conflicting queue vetoes both exit paths.
            using var response = await rc.PostAsync("vfs/queue", null);
            response.EnsureSuccessStatusCode();
            if (!QueueIsEmpty(await response.Content.ReadAsByteArrayAsync())) return ("전송 상태 미확인", items);
            return (items.Count == 0 ? "준비" : Staged, items);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or
            HttpRequestException or TaskCanceledException)
        { return ("전송 상태 미확인", null); }
    }

    internal static bool QueueIsEmpty(byte[] response)
    {
        var data = RcReply(response);
        return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("queue", out var queue) &&
            (queue.ValueKind == JsonValueKind.Null || queue.ValueKind == JsonValueKind.Array && queue.GetArrayLength() == 0);
    }

    internal static string ParseTransferStatus(byte[] response) => ParseTransferStatus(response, out _);

    static string ParseTransferStatus(byte[] response, out string? cachePath)
    {
        cachePath = null;
        var data = RcReply(response);
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("diskCache", out var disk) ||
            disk.ValueKind != JsonValueKind.Object ||
            !disk.TryGetProperty("outOfSpace", out var space) || space.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return "전송 상태 미확인";
        if (disk.TryGetProperty("path", out var path))
        {
            var value = RcText(path);
            if (string.IsNullOrWhiteSpace(value)) return "전송 상태 미확인";
            cachePath = value;
        }
        bool Count(string key, out int count)
        {
            count = 0;
            return disk.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out count) && count >= 0;
        }
        if (!Count("erroredFiles", out var errors) || !Count("uploadsInProgress", out var active) ||
            !Count("uploadsQueued", out var queued)) return "전송 상태 미확인";
        if (errors > 0 || space.GetBoolean()) return "전송 실패";
        if (active > 0) return "전송 중";
        if (queued > 0) return "전송 대기";
        return "준비";
    }

    async Task<string[]> UploadList(List<RecoveryItem>? inspected = null)
    {
        byte[]? response = null;
        try
        {
            using var result = await rc.PostAsync("vfs/queue", null);
            result.EnsureSuccessStatusCode();
            response = await result.Content.ReadAsByteArrayAsync();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            // Keep the independently inspected cache entries.
        }
        if (inspected == null && writeRoot != null)
        {
            try { inspected = await PendingItems(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // Queue entries can still identify the files holding the connection.
            }
        }
        return UploadFiles(response, inspected ?? [], activeCachePath);
    }

    internal string[] UploadFiles(byte[]? response, List<RecoveryItem> inspected, string? cacheRoot = null)
    {
        var files = new List<string>();
        var queued = new HashSet<string>(StringComparer.Ordinal);
        var data = response == null ? default : RcReply(response);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("queue", out var queue) &&
            queue.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in queue.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var path) ||
                    RcText(path) is not string text || string.IsNullOrWhiteSpace(text)) continue;
                string name = text.Replace('/', Path.DirectorySeparatorChar);
                string state = "전송 상태 미확인";
                if (localStage != null) state = "PC 저장 중";
                else if (item.TryGetProperty("uploading", out var active))
                {
                    if (active.ValueKind == JsonValueKind.True) state = "업로드 중";
                    else if (active.ValueKind == JsonValueKind.False && item.TryGetProperty("tries", out var tries) &&
                        tries.ValueKind == JsonValueKind.Number && tries.TryGetInt32(out int attempts) && attempts >= 0)
                        state = attempts > 0 ? "재시도 대기" : "업로드 대기";
                }
                queued.Add(name);
                files.Add($"{state}    {name}");
            }
        }
        // An identical name in a previous cache is not evidence of a queued upload.
        var pending = inspected.Select(item => (Item: item, Relative: ActiveName(item, cacheRoot)))
            .Where(x => x.Relative == null || !queued.Contains(x.Relative))
            .GroupBy(x => x.Relative ?? x.Item.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var group in pending)
        {
            int count = group.Count(), index = 0;
            foreach (var (item, relative) in group.OrderBy(x => x.Item.PathOnDisk, StringComparer.Ordinal))
            {
                string name = relative ?? item.Name;
                string state = localStage == null ? item.Reason :
                    ConfirmedStage(item) ? "서버 미전송" : "PC 저장 상태 미확인";
                string label = count > 1 ? $"PC 후보 {++index}/{count} · " : queued.Contains(name) ? "PC 캐시 · " : "";
                files.Add($"{label}{state}    {name}");
            }
        }
        return files.Distinct().ToArray();
    }

    // Queue names are mount-relative. Use the reported VFS root only for display, never for file I/O.
    internal static string HoldName(RecoveryItem item, string? root) => ActiveName(item, root) ?? item.Name;

    static string? ActiveName(RecoveryItem item, string? root)
    {
        if (string.IsNullOrEmpty(root)) return null;
        static string Normal(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        string prefix = Normal(root).TrimEnd('\\') + "\\";
        string path = Normal(item.PathOnDisk);
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? path[prefix.Length..] : null;
    }

    public Task Stop() => StopCore(null);

    // Trial mounts only. A receipt applies to the exact bytes just checked
    // through an independent server connection. Never persist or replay it.
    internal Task FinishLocalStage(Func<string, Task<byte[]?>> verifyServer)
    {
        if (localStage == null || !Running || State != Phase.Online) throw new InvalidOperationException();
        return StopCore(verifyServer);
    }

    internal static async Task<Dictionary<string, byte[]>> StageSnapshot(string localStage, List<RecoveryItem> inspected)
    {
        var expected = new Dictionary<string, RecoveryItem>(StringComparer.Ordinal);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            // Never adopt a different file set between cache inspection and server verification.
            if (inspected.Count == 0) throw new RecoveryChanged();
            foreach (var item in inspected)
            {
                if (!item.Complete || item.InspectedHash == null || item.CacheBase == null ||
                    Path.GetRelativePath(localStage, item.PathOnDisk) != item.Name ||
                    !expected.TryAdd(item.PathOnDisk, item)) throw new RecoveryChanged();
            }
            RecoveryItem.CheckWorkPath(inspected[0].CacheBase!, localStage);
            foreach (var path in PendingCache.CacheFiles(localStage, emptyFolder: _ => throw new RecoveryChanged()))
            {
                if (!expected.Remove(path, out var item)) throw new RecoveryChanged();
                using var file = item.OpenSource();
                result.Add(item.Name, await item.CheckedHash(file));
            }
            if (expected.Count != 0) throw new RecoveryChanged();
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UploadHold("PC 저장본 변경 또는 확인 실패", inspected.Select(item => item.Name).ToArray());
        }
    }

    async Task<bool> MatchesSnapshot(Dictionary<string, byte[]> verified)
    {
        var pending = await PendingItems();
        if (pending.Count != verified.Count || pending.Any(item => !item.Complete ||
            !verified.ContainsKey(Path.GetRelativePath(localStage!, item.PathOnDisk)))) return false;
        Dictionary<string, byte[]> current;
        try { current = await Task.Run(() => StageSnapshot(localStage!, pending)); }
        catch (UploadHold) { return false; } // The caller knows whether the process has already exited.
        return current.Count == verified.Count && current.All(pair =>
            verified.TryGetValue(pair.Key, out var hash) && hash.SequenceEqual(pair.Value));
    }

    // Monitoring needs the RC error for reconnect decisions. Only a stop request converts it to a hold.
    async Task<(string Status, List<RecoveryItem>? Items)> CheckBeforeStop()
    {
        try { return await CheckTransfers(); }
        catch (Exception e) when (writeRoot != null && e is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new UploadHold("전송 상태 미확인", await UploadList());
        }
    }

    async Task StopCore(Func<string, Task<byte[]?>>? verifyServer)
    {
        if (State != Phase.Online) return;
#if WINFSP_DEV
        if (Editing)
        {
            await Task.Run(pc!.Detach);
            StopRequested = true;
            readOnlyJob!.Dispose();
            if (Running) await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            State = Phase.Offline;
            return;
        }
#endif
        State = Phase.Stopping;
        try
        {
            if (Running)
            {
                Dictionary<string, byte[]>? verified = null;
                if (readOnlyJob == null)
                {
                    var (status, inspected) = await CheckBeforeStop();
                    if (verifyServer != null && status == Staged)
                    {
                        verified = await Task.Run(() => StageSnapshot(localStage!, inspected!));
                        var held = new List<string>();
                        bool interrupted = false;
                        foreach (var (name, digest) in verified)
                        {
                            if (interrupted)
                            {
                                held.Add("서버 대조 전    " + name);
                                continue;
                            }
                            try
                            {
                                var remote = await verifyServer(name);
                                if (remote == null || !CryptographicOperations.FixedTimeEquals(digest, remote))
                                    held.Add("서버 대조 필요    " + name);
                            }
                            catch (Exception e) when (e is HttpRequestException or TimeoutException or
                                IOException or TaskCanceledException or UnauthorizedAccessException or
                                System.Net.Sockets.SocketException)
                            {
                                interrupted = true;
                                held.Add("서버 대조 중단    " + name);
                            }
                        }
                        if (held.Count != 0) throw new UploadHold("서버 대조 필요", held.ToArray());
                        status = (await CheckBeforeStop()).Status;
                        if (status == Staged && await MatchesSnapshot(verified))
                            status = "준비";
                        else throw new UploadHold("저장 상태 변경", await UploadList());
                    }
                    if (status != "준비") throw new UploadHold(status, await UploadList(inspected));
                }
                // A timeout can precede a late process exit. A transfer hold above never requests shutdown.
                StopRequested = true;
                using var result = await rc.PostAsync("core/quit", null);
                result.EnsureSuccessStatusCode();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                if (verified != null)
                {
                    if (!await MatchesSnapshot(verified))
                        throw new IOException("연결 해제 중 파일이 변경되어 PC 저장본을 보존했습니다.");
                    Directory.Move(localStage!, localStage + ".verified-" + Guid.NewGuid().ToString("N"));
                }
            }
        }
        finally { State = Running ? Phase.Online : Phase.Offline; }
    }

    public void Dispose()
    {
#if WINFSP_DEV
        pc?.Dispose();
#endif
        rc.Dispose();
        process.Dispose();
        readOnlyJob?.Dispose();
    }
}

// Only the read-only worker belongs to this unnamed job. A normal stop still uses
// core/quit. If the owner disappears Windows closes its last handle to the job.
static class ReadOnlyJob
{
    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Other, ReadBytes, WrittenBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, in ExtendedLimits limits, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    static IOException Failure() => new("읽기 전용 연결의 종료 관리를 설정할 수 없습니다.",
        new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));

    internal static SafeFileHandle Create()
    {
        const int JobObjectExtendedLimitInformation = 9;
        const uint KillOnJobClose = 0x2000;
        var limits = new ExtendedLimits { Flags = KillOnJobClose };
        var job = CreateJobObjectW(0, 0);
        if (!job.IsInvalid && SetInformationJobObject(job, JobObjectExtendedLimitInformation,
                in limits, (uint)Marshal.SizeOf<ExtendedLimits>())) return job;
        var error = Failure();
        job.Dispose();
        throw error;
    }

    internal static void Attach(SafeFileHandle job, SafeProcessHandle process)
    {
        if (!AssignProcessToJobObject(job, process)) throw Failure();
    }
}
