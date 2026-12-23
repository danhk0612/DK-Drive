using Microsoft.Win32;

namespace DKDrive;

sealed partial class MainWindow
{
    readonly Dictionary<Guid, Mount> mounts = [];
    readonly HashSet<Guid> busy = [];
    readonly HashSet<Guid> refreshing = [];
    readonly HashSet<Guid> disconnectAfterRead = [];
    readonly NotifyIcon tray = new();
    readonly System.Windows.Forms.Timer monitor = new() { Interval = 2500 };
    bool quitting, resumePending;

    protected override void WndProc(ref Message m)
    {
        const int WM_POWERBROADCAST = 0x0218, PBT_APMRESUMEAUTOMATIC = 0x0012;
        if (m.Msg == WM_POWERBROADCAST && m.WParam == PBT_APMRESUMEAUTOMATIC && !preview && !quitting)
        {
            resumePending = true;
            // Sleeping is not evidence of a healthy connection. Keep the attempt budget.
            foreach (var id in mounts.Keys)
                if (retryCount.TryGetValue(id, out var retry)) retryCount[id] = (retry.Attempt, null);
        }
        base.WndProc(ref m);
    }

    readonly Dictionary<Guid, string> notices = [];
    readonly HashSet<Guid> review = [];
    readonly HashSet<Guid> rejectedCredentials = [];
    readonly HashSet<Guid> pendingHostKeys = [];
    readonly Dictionary<Guid, (long At, int Attempt)> recheck = [];
    readonly Dictionary<Guid, (int Attempt, long? OnlineSince)> retryCount = [];
    readonly Dictionary<Guid, long> retryAt = [];
    static readonly int[] Delays = [5, 15, 30, 60];

    const string RecoveryReadOnly = "복구 보류 · 읽기 전용 연결";
    const string Refreshed = "폴더 목록 갱신";
    const string Cached = " · 파일 캐시는 유지됩니다.";

    const string FullWarning = "전체 캐시 · 변경 전후 내용이 섞일 수 있습니다.";
    const string FolderWarning = "파일 변경 시 새로 고침 후 다시 여세요.";

    internal static int Priority(string message) => message switch
    {
        PcDrive.CloseWriter or PcDrive.PendingOperation => 7,
        // An active drive's failed write must not be hidden by older recovery notices.
        var m when m.StartsWith("탐색기 반영 확인 필요", StringComparison.Ordinal) => 7,
        PcDrive.CacheWarning or PcDrive.DiskWarning => 5,
        PcDrive.IdleStatus => 2,
        var m when m.Contains("복구") => 6,
        var m when m.Contains("실패") || m.Contains("미확인") || m.Contains("초과") => 5,
        var m when m.Contains("전송") => 4,
        var m when m.Contains("지문 불일치") || m.Contains("지문과 다릅니다") => 5,
        var m when m.Contains("인증") || m.Contains("지문") => 3,
        Refreshed or Refreshed + Cached => 1,
        _ => 2
    };
    void ShowNotices()
    {
        var list = profiles.Where(x => notices.ContainsKey(x.Id))
            .Select(x => (x.Drive, Message: notices[x.Id])).OrderByDescending(x => Priority(x.Message)).ToArray();
        int priority = list.Length == 0 ? 0 : Priority(list[0].Message);
        status.Text = list.Length == 0 ? "준비" : list[0].Drive + " " + list[0].Message;
        if (list.Length > 1 && priority == 1)
        {
            int cached = list.Count(x => x.Message == Refreshed + Cached);
            status.Text = $"{list.Length}개 드라이브 {Refreshed}" +
                (cached == 0 ? "" : $" · {cached}곳의 파일 캐시는 유지");
        }
        bool caution = list.Length > 0 && list[0].Message is FullWarning or FolderWarning or Refreshed + Cached;
        status.ForeColor = priority >= 5 || caution ? Color.SandyBrown : Gray(206);
        var details = string.Join(Environment.NewLine, list.Select(x => x.Drive + " " + x.Message));
        if (list.Any(x => x.Message == PcDrive.CacheWarning))
            details += Environment.NewLine + "저장하지 못한 작업은 다른 위치에 먼저 저장하세요." +
                Environment.NewLine + "연결 끊기 → 드라이브 설정 → 고급 옵션 → 캐시(GiB) 늘리기 → 저장 후 다시 연결";
        if (list.Any(x => x.Message is FullWarning or FolderWarning or Refreshed + Cached))
            details += Environment.NewLine + "연결 끊기 → 드라이브 설정 → 고급 옵션 → 쓰기 캐시와 폴더 정보 유지 0초 권장";
        status.AccessibleDescription = details;
        Tips.SetToolTip(status, details);
    }

    void Notice(Profile p, string message)
    {
        if (message == "준비" && review.Contains(p.Id)) message = "복구 확인 필요 · 전송 보류";
        if (message == "준비" && online.Contains(p.Id))
        {
            if (p.Cache == "full") message = FullWarning;
            else if (p.DirTime > 0) message = FolderWarning;
        }
        if (message == "준비") notices.Remove(p.Id);
        else notices[p.Id] = message;
        ShowNotices();
    }

    string ActionText(Profile p)
    {
        if (retryAt.ContainsKey(p.Id)) return "재시도 취소";
        var message = notices.GetValueOrDefault(p.Id, "");
        if (review.Contains(p.Id) || message.Contains("복구")) return "복구 확인";
        if (pendingHostKeys.Contains(p.Id)) return "지문 확인";
        if (rejectedCredentials.Contains(p.Id) || message == "인증 대기") return "인증 입력";
        return ConnectionAction(message);
    }

    internal static string ConnectionAction(string message)
    {
        if (message.Contains("지문")) return "지문 확인";
        if (message.Contains("실패")) return "다시 연결";
        return "연결";
    }

    static bool CanAttemptLogin(Profile p) => p.Secret.Length > 0 || (p.Protocol == "SFTP" && p.Key.Length > 0);

    // A process which starts and exits repeatedly must still exhaust the retry budget.
    internal static (int Attempt, long? OnlineSince) ObserveRetry(
        (int Attempt, long? OnlineSince) state, bool healthy, long now)
    {
        if (!healthy) return (state.Attempt, null);
        long since = state.OnlineSince ?? now;
        return now - since >= Delays[^1] * 1000L ? default : (state.Attempt, since);
    }

    internal static long RetryDeadline(int attempt, long now) => now + Delays[attempt] * 1000L;

    // Use the monitor's elapsed clock for both an exited process and a live
    // mount awaiting a root check. A rejected Stop leaves both budgets intact.
    internal readonly struct RetrySchedule(
        Dictionary<Guid, (int Attempt, long? OnlineSince)> counts,
        Dictionary<Guid, long> deadlines,
        Dictionary<Guid, (long At, int Attempt)> checks)
    {
        internal string Reconnect(Guid id, long now)
        {
            int attempt = counts.GetValueOrDefault(id).Attempt;
            if (attempt >= Delays.Length) return "재연결 실패 · 수동 연결 필요";
            deadlines[id] = RetryDeadline(attempt, now);
            counts[id] = (attempt + 1, null);
            return $"{Delays[attempt]}초 후 재연결 ({attempt + 1}/{Delays.Length})";
        }

        internal string Recheck(Guid id, int attempt, long now, bool running, string? warning)
        {
            if (!running || warning != null || attempt >= Delays.Length)
            {
                checks.Remove(id);
                return warning ?? "서버 응답 미확인 · 캐시 유지 · 새로 고침으로 다시 확인하세요.";
            }
            checks[id] = (RetryDeadline(attempt, now), attempt + 1);
            return $"서버 응답 미확인 · 캐시 유지 · {Delays[attempt]}초 후 재확인 ({attempt + 1}/{Delays.Length})";
        }

        internal bool BeforeManualToggle(Guid id, bool starting)
        {
            if (!starting) return false;
            counts.Remove(id);
            return deadlines.Remove(id);
        }

        internal void Released(Guid id, bool requested)
        {
            checks.Remove(id);
            if (requested)
            {
                counts.Remove(id);
                deadlines.Remove(id);
            }
        }
    }

    RetrySchedule Retries => new(retryCount, retryAt, recheck);

    void Retry(Profile p)
    {
        if (!CanAttemptLogin(p) || rejectedCredentials.Contains(p.Id)) { Notice(p, "인증 대기"); return; }
        Notice(p, Retries.Reconnect(p.Id, Environment.TickCount64));
    }

    void StartTray()
    {
        tray.Icon = Icon;
        tray.Text = Text;
        tray.ContextMenuStrip = new();
        tray.ContextMenuStrip.Items.Add("열기", null, (_, _) => Restore());
        tray.ContextMenuStrip.Items.Add("종료", null, async (_, _) => await Quit());
        tray.DoubleClick += (_, _) => Restore();
        tray.Visible = true;
        FormClosing += (_, e) =>
        {
            if ((!quitting || mounts.Count > 0) && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        };
        FormClosed += (_, _) =>
        {
            monitor.Dispose();
            tray.Dispose();
        };
        monitor.Tick += (_, _) =>
        {
            CheckExited();
            bool resumed = resumePending;
            resumePending = false;
            RefreshList(automatic: true, resumed: resumed);
        };
        monitor.Start();
        foreach (var p in profiles.ToArray())
        {
            if (p.Auto && CanAttemptLogin(p)) Toggle(p, p.Secret, true);
            else
            {
                if (p.Auto) Notice(p, "인증 대기");
                CheckLocalRecovery(p);
            }
        }
        Render();
    }

    async void CheckLocalRecovery(Profile p, bool reconnect = false, string? failure = null)
    {
        var plan = MountPlan.Default with { Root = store.Root };
        var root = plan.WriteRoot(p);
        if (!busy.Add(p.Id)) return;
        bool refresh = true;
        try
        {
            refresh = reconnect || PendingCache.HasProfileCache(root);
            if (!refresh) return;
            int count = await Task.Run(() => PendingCache.CountPending(root));
            if (count == 0 && !await Task.Run(() => new NewFileRequest(plan, p).HasPending()))
            {
                review.Remove(p.Id);
                if (failure != null) Notice(p, failure);
                else if (reconnect) Retry(p);
                return;
            }
            review.Add(p.Id);
            Notice(p, count == 0 ? "복구 확인 필요 · 전송 요청" : $"복구 확인 필요 · {count}개 전송 보류");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice(p, "복구 상태 미확인 · 캐시 유지");
        }
        finally
        {
            busy.Remove(p.Id);
            if (refresh) Render();
        }
    }

    internal void Restore()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    void ReleaseMount(Profile profile, Mount mount, bool requested)
    {
        var id = profile.Id;
        if (mount.CredentialRejected) rejectedCredentials.Add(id);
        if (mount.HostKeyReview && profile.Protocol == "SFTP") pendingHostKeys.Add(id);
        mounts.Remove(id);
        Retries.Released(id, requested);
        online.Remove(id);
        mount.Dispose();
        if (requested)
        {
            Notice(profile, review.Contains(id) ? "복구 확인 필요" :
                pendingHostKeys.Contains(id) ? "서버 지문 확인 필요" : "준비");
        }
    }

    async void ReleaseIdleDrive(Profile profile, Mount mount)
    {
        busy.Add(profile.Id);
        Notice(profile, "연결 끊김 · 미전송 파일 확인 중");
        Render();
        try
        {
            await mount.Stop();
            ReleaseMount(profile, mount, requested: false);
        }
        catch (Exception e) when (e is IOException or TimeoutException)
        {
            Notice(profile, "자동 해제 실패 · 연결 상태를 확인하세요.");
            return;
        }
        finally { busy.Remove(profile.Id); Render(); }
        CheckLocalRecovery(profile, reconnect: true, failure: mount.TrustFailure);
    }

    void CheckExited()
    {
        if (quitting) return;
        foreach (var p in profiles.Where(p => retryAt.TryGetValue(p.Id, out var at) && at <= Environment.TickCount64).ToArray())
        {
            if (busy.Contains(p.Id)) continue;
            retryAt.Remove(p.Id);
            Toggle(p, p.Secret, true);
        }
        foreach (var (id, mount) in mounts.ToArray())
        {
            if (busy.Contains(id)) continue;
            if (mount.Editing)
            {
                var edited = profiles.First(x => x.Id == id);
                if (!mount.Running)
                {
                    online.Remove(id);
                    recheck.Remove(id);
                    mount.PauseRemoteReads();
                    if (mount.TryReserveReconnect())
                    {
                        ReleaseIdleDrive(edited, mount);
                        continue;
                    }
                    string message = mount.HasLocalChanges
                        ? "서버 연결 끊김 · PC 편집본 유지 · 연결을 해제하세요."
                        : "서버 연결 끊김 · 열린 파일을 닫으면 다시 연결합니다.";
                    if (notices.GetValueOrDefault(id) != message)
                    {
                        Notice(edited, message);
                        Render();
                    }
                    continue;
                }
                mount.CheckRetention();
                var editStatus = mount.EditStatus;
                if (notices.GetValueOrDefault(id) is string current && current != editStatus &&
                    (current.StartsWith("PC 편집") || current.StartsWith("탐색기") ||
                        current is PcDrive.CacheWarning or PcDrive.DiskWarning ||
                        (current is PcDrive.CloseWriter or PcDrive.PendingOperation &&
                        !mount.WaitingForClose && online.Contains(id) && mount.TrustFailure == null)))
                {
                    Notice(edited, editStatus);
                    Render();
                }
            }
            if (mount.Running)
            {
                if (retryCount.TryGetValue(id, out var state))
                {
                    bool healthy = !resumePending && !mount.ResumePending && online.Contains(id) &&
                        !mount.NetworkFailure && mount.TrustFailure == null;
                    var next = ObserveRetry(state, healthy, Environment.TickCount64);
                    if (next.Attempt == 0) retryCount.Remove(id);
                    else retryCount[id] = next;
                }
                continue;
            }
            var failure = mount.TrustFailure;
            var profile = profiles.First(p => p.Id == id);
            bool requested = mount.StopRequested;
            ReleaseMount(profile, mount, requested);
            if (!requested) Notice(profile, "연결 끊김 · 미전송 파일 확인 중");
            CheckLocalRecovery(profile, reconnect: !requested, failure: requested ? null : failure);
            Render();
        }
    }

    async Task RefreshMount(Profile p, Mount mount, int attempt, bool automatic)
    {
        var id = p.Id;
        try
        {
            int observed = mount.FailureVersion;
            bool hostKeyMatched = false;
            if (mount.HostKeyReview && !automatic && p.Protocol == "SFTP")
            {
                try
                {
                    var keys = await ServerIdentity.CompareSavedKey(store.Root, p);
                    if (keys == null) mount.MarkHostKeyUnavailable();
                    else if (keys.Value.Saved != keys.Value.Current) mount.MarkHostKeyMismatch();
                    else hostKeyMatched = true;
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException
                    or System.ComponentModel.Win32Exception)
                {
                    // Keep the warning. A cached directory listing cannot verify a host key.
                }
            }
            if ((!mount.HostKeyReview || hostKeyMatched) && await mount.AccessibleAsync(p.Drive) &&
                await mount.RefreshStatus(observed, hostKeyMatched) is string status)
            {
                online.Add(id);
                recheck.Remove(id);
                if (status == "준비" && review.Contains(id))
                    status = RecoveryReadOnly;
                else if (!automatic && status == "준비")
                    status = p.Cache == "full" ? Refreshed + Cached : Refreshed;
                Notice(p, status);
                return;
            }
        }
        catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException or TimeoutException
            or System.Text.Json.JsonException or KeyNotFoundException) { }

        mount.PauseRemoteReads();
        online.Remove(id);
        if (retryCount.TryGetValue(id, out var retry)) retryCount[id] = (retry.Attempt, null);
        if (mount.CredentialRejected) rejectedCredentials.Add(id);
        // A running mount may report only a timeout while the SFTP endpoint has changed.
        if (p.Protocol == "SFTP" && mount.Running && mount.TrustFailure == null)
        {
            try
            {
                var keys = await ServerIdentity.CompareSavedKey(store.Root, p);
                if (keys == null || keys.Value.Saved != keys.Value.Current)
                {
                    recheck.Remove(id);
                    Notice(p, keys == null ? mount.MarkHostKeyUnavailable() : mount.MarkHostKeyMismatch());
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception) { }
        }
        Notice(p, Retries.Recheck(id, attempt, Environment.TickCount64, mount.Running, mount.TrustFailure));
    }

    async void RefreshList(bool automatic = false, bool resumed = false)
    {
        if (quitting) return;
        async Task RefreshOne(Profile profile, Mount mount, int attempt)
        {
            busy.Add(profile.Id);
            refreshing.Add(profile.Id);
            if (!automatic && (!notices.TryGetValue(profile.Id, out var previous) || Priority(previous) == 1 || previous is FullWarning or FolderWarning))
                Notice(profile, "폴더 목록 확인 중");
            try { await RefreshMount(profile, mount, attempt, automatic); }
            finally
            {
                refreshing.Remove(profile.Id);
                busy.Remove(profile.Id);
                Render();
            }
        }

        async Task RefreshAfterPoll(Guid id, Mount mount)
        {
            // Only this drive must wait for its directory poll to release busy.
            await mount.Polling;
            if (quitting || mounts.GetValueOrDefault(id) != mount || !mount.Running ||
                busy.Contains(id) || disconnectAfterRead.Contains(id)) return;
            mount.ResumePending = false;
            var refresh = mount.Polling = RefreshOne(profiles.First(x => x.Id == id), mount, 0);
            Render();
            await refresh;
        }

        async Task Poll(Guid id, Mount mount)
        {
            busy.Add(id);
            try
            {
                await mount.PollOpenDirectories();
                // Leave retries to the monitor so trust failures take priority.
                if (mount.TrustFailure != null) mount.PauseRemoteReads();
            }
            finally
            {
                busy.Remove(id);
                Render();
            }
        }
        int polling = 0;
        var pendingRefreshes = new List<Task>();
        if (!automatic) CheckExited();
        foreach (var (id, mount) in mounts.ToArray())
        {
            if (!mounts.TryGetValue(id, out var current) || current != mount) continue;
            if (mount.Editing && !mount.Running) continue;
            if (disconnectAfterRead.Contains(id)) continue;
            if (!automatic && !mount.Polling.IsCompleted)
            {
                if (!refreshing.Contains(id)) pendingRefreshes.Add(RefreshAfterPoll(id, mount));
                continue;
            }
            if (resumed && online.Contains(id)) mount.ResumePending = true;
            if (busy.Contains(id)) continue;

            // A manual refresh or a scheduled recheck also covers a deferred wake.
            bool wake = mount.ResumePending;
            mount.ResumePending = false;
            int attempt = 0;
            if (automatic)
            {
                if (mount.TrustFailure is string warning)
                {
                    mount.PauseRemoteReads();
                    if (mount.CredentialRejected) rejectedCredentials.Add(id);
                    recheck.Remove(id);
                    if (online.Remove(id) || notices.GetValueOrDefault(id) != warning)
                    {
                        Notice(profiles.First(x => x.Id == id), warning);
                        Render();
                    }
                    continue;
                }
                if (recheck.TryGetValue(id, out var pending))
                {
                    if (pending.At > Environment.TickCount64) continue;
                    attempt = pending.Attempt;
                }
                else if (!online.Contains(id) || (!wake && !mount.NetworkFailure))
                {
                    // Read through the normal directory cache. Do not invalidate
                    // unrelated folders or issue an rclone refresh on each tick.
                    if (online.Contains(id) && mount.WatchDue)
                    {
                        polling++;
                        pendingRefreshes.Add(mount.Polling = Poll(id, mount));
                    }
                    continue;
                }
            }
            pendingRefreshes.Add(mount.Polling = RefreshOne(profiles.First(x => x.Id == id), mount, attempt));
        }
        if (pendingRefreshes.Count == 0) return;
        if (pendingRefreshes.Count != polling) Render();
        await Task.WhenAll(pendingRefreshes);
    }

    internal static string? Prompt(Profile p, Form owner, string action = "연결")
    {
        using var dialog = new Window
        {
            Text = p.Name,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new(390, 141),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false
        };
        var label = Caption(p.Key == "" ? "비밀번호 · 이번에만 사용" : "키 암호 · 이번에만 사용 (없으면 빈칸)");
        label.SetBounds(16, 9, 358, 28);
        var input = Input();
        input.AccessibleName = label.Text;
        input.UseSystemPasswordChar = true;
        input.SetBounds(16, 45, 358, 28);
        var ok = Btn(action);
        ok.SetBounds(184, 90, 90, 34);
        ok.DialogResult = DialogResult.OK;
        if (p.Key == "")
        {
            ok.Enabled = false;
            input.TextChanged += (_, _) => ok.Enabled = input.TextLength > 0;
        }
        var cancel = Btn("취소");
        cancel.SetBounds(284, 90, 90, 34);
        cancel.DialogResult = DialogResult.Cancel;
        dialog.Controls.AddRange([label, input, ok, cancel]);
        dialog.CancelButton = cancel;
        dialog.AcceptButton = ok;
        return dialog.ShowDialog(owner) == DialogResult.OK ? input.Text : null;
    }

    async void Toggle(Profile p, string? supplied = null, bool automatic = false, bool explorerWrites = false)
    {
        if (preview) { status.Text = "미리보기 · 연결하지 않음"; return; }
        if (!automatic && mounts.TryGetValue(p.Id, out var polled) && !polled.Polling.IsCompleted)
        {
            // Do not race Stop against a directory read or turn a second click into a reconnect.
            if (!disconnectAfterRead.Add(p.Id)) return;
            Render();
            try { await polled.Polling; }
            finally { disconnectAfterRead.Remove(p.Id); }
            if (mounts.GetValueOrDefault(p.Id) != polled) return;
        }
        if (quitting || busy.Contains(p.Id)) return;
        bool starting = !mounts.ContainsKey(p.Id);
        if (!automatic && Retries.BeforeManualToggle(p.Id, starting))
        {
            Notice(p, "준비");
            Render();
            return;
        }
        bool checkKey = starting && p.Protocol == "SFTP" &&
            (pendingHostKeys.Contains(p.Id) || ActionText(p) == "지문 확인");
        explorerWrites = starting && p.AllowExplorerWrites(explorerWrites, automatic, checkKey, false);
        if (checkKey && automatic)
        {
            Notice(p, "서버 지문 확인 필요");
            Render();
            return;
        }
        bool comparingKey = false;
        bool askAgain = rejectedCredentials.Contains(p.Id);
        if (starting && automatic && askAgain)
        {
            Notice(p, "인증 대기");
            Render();
            return;
        }
        busy.Add(p.Id);
        Notice(p, starting ? "연결 중" : "해제 중");
        Render();
        try
        {
            if (mounts.TryGetValue(p.Id, out var active))
            {
                Render();
                bool wasEditing = active.Editing;
                await active.Stop();
                bool checkActions = wasEditing && active.EditStatus.StartsWith("탐색기 반영 확인 필요");
                ReleaseMount(p, active, requested: true);
                if (wasEditing)
                {
                    var stoppedPlan = MountPlan.Default with { Root = store.Root };
                    if (await Task.Run(() => PendingCache.HasPending(stoppedPlan.WriteRoot(p)) ||
                        (checkActions && new NewFileRequest(stoppedPlan, p).HasPending())))
                    {
                        review.Add(p.Id);
                        Notice(p, checkActions ? "복구 확인 필요 · 설정 우클릭으로 파일 작업 기록도 확인하세요." : "복구 확인 필요 · PC 저장본 유지");
                    }
                    else if (checkActions) Notice(p, "탐색기 반영 미확인 · 설정 우클릭으로 파일 작업 기록을 확인하세요.");
                }
                return;
            }
            var plan = MountPlan.Default with { Root = store.Root };
            var writeRoot = plan.WriteRoot(p);
            bool recoveryHold = false;
            List<RecoveryItem>? resume = null;
            bool requestedReview = review.Contains(p.Id);
            RecoveryItem? retryItem = null;
            while (true)
            {
                var pending = automatic ? null : await Task.Run(() => PendingCache.ForReview(writeRoot, plan.CachePath(p)));
                bool hasPending = pending != null ? pending.Count != 0 : await Task.Run(() => PendingCache.HasPending(writeRoot));
                if (!hasPending && !await Task.Run(() => new NewFileRequest(plan, p).HasPending()))
                {
                    review.Remove(p.Id);
                    recoveryHold = false;
                    break;
                }
                review.Add(p.Id);
                recoveryHold = true;
                Notice(p, "복구 확인 필요 · 전송 보류");
                // A recovery decision must never carry consent into a resumed session.
                explorerWrites = false;
                var policy = store.PendingAction(pending != null && Visible && WindowState != FormWindowState.Minimized,
                    requestedReview);
                if (pending == null || policy == RecoveryPolicy.Hold) return;
                if (policy == RecoveryPolicy.Copy && pending.Count > 0)
                {
                    int failed = await Task.Run(() => PendingCache.PreserveCopies(pending, store.RecoveryRoot, p.Id));
                    if (failed == 0)
                    {
                        Notice(p, pending.All(x => x.Complete) ? "로컬 사본 저장 · 복구 확인 필요" : "부분 캐시 보류 · 복구 확인 필요");
                        if (!requestedReview) return;
                    }
                    else Notice(p, $"사본 저장 실패 {failed}개 · 복구 확인 필요");
                }
                if (!Visible || WindowState == FormWindowState.Minimized) return;
                using var recovery = new RecoveryDialog(askAgain ? p with { Secret = "", Obscured = "" } : p, store.RecoveryRoot, pending, plan with { KnownHosts = ServerIdentity.TrustFile(plan.Root, p) }, askAgain ? null : supplied,
                    keyReview: pendingHostKeys.Contains(p.Id), retryItem: retryItem);
                var decision = recovery.ShowDialog(this);
                if (recovery.HostKeyFailure is { } failure)
                {
                    pendingHostKeys.Add(p.Id);
                    checkKey = true;
                    Notice(p, failure.Message);
                }
                if (recovery.AuthenticationRejected)
                {
                    rejectedCredentials.Add(p.Id);
                    askAgain = true;
                }
                if (decision == DialogResult.Continue && !p.LocalReadOnly && !automatic && !checkKey &&
                    PcDrive.CanResume(plan, p, pending))
                {
                    resume = pending;
                    break;
                }
                if (decision == DialogResult.OK) break;
                if (decision != DialogResult.Retry) return;
                retryItem = recovery.SelectedRecovery;
            }
            // Local recovery remains available even if the saved endpoint needs repair.
            MountPlan.ValidateEndpoint(p);
            if (p.Protocol == "SFTP" && p.Key.Length > 0 && p.Secret == "" && !askAgain &&
                (automatic || supplied == null))
            {
                if (await Task.Run(() => Editor.NoKeyPassword(p.Key))) supplied = "";
                else if (automatic) { Notice(p, "인증 대기"); return; }
            }
            if (ProfileStore.Occupied(p, profiles)) throw new IOException("드라이브 문자가 이미 사용 중입니다.");
            if (!File.Exists(plan.Exe)) throw new IOException("Next 폴더에 rclone.exe를 준비하세요.");
            if (p.Protocol == "SFTP")
            {
                plan = plan with { KnownHosts = ServerIdentity.TrustFile(plan.Root, p) };
                if (!File.Exists(plan.KnownHosts))
                {
                    if (automatic) { Notice(p, "서버 지문 확인 필요"); return; }
                    Notice(p, "지문 확인 중");
                    var key = await ServerIdentity.Read(p);
                    var message = $"서버  {p.Host}  ·  포트 {p.Port}\n{key.Algorithm}\n{key.Fingerprint}\n\n관리자가 알려준 지문과 일치할 때만 등록하세요.\n이 서버를 신뢰하고 연결하시겠습니까?";
                    if (MessageBox.Show(this, message, "SFTP 서버 지문 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2) != DialogResult.Yes) { Notice(p, "지문 등록 취소"); return; }
                    key.Save(plan.Root, p);
                }
                else if (checkKey)
                {
                    comparingKey = true;
                    Notice(p, "등록된 서버 지문과 비교 중");
                    var keys = await ServerIdentity.CompareSavedKey(plan.Root, p);
                    if (keys == null) { Notice(p, "등록된 지문 미확인 · 연결 중지"); return; }
                    var (saved, current) = keys.Value;
                    if (saved != current)
                    {
                        Notice(p, "서버 지문 불일치 · 연결 중지 · 관리자에게 확인하세요.");
                        if (Visible && WindowState != FormWindowState.Minimized)
                        {
                            using var dialog = FingerprintMismatch(p, saved, current);
                            dialog.ShowDialog(this);
                        }
                        return;
                    }
                }
                pendingHostKeys.Remove(p.Id);
                comparingKey = false;
            }
            string? secret = askAgain ? "" : supplied ?? p.Secret;
            if (askAgain || (secret == "" && (p.Key == "" || supplied == null))) secret = Prompt(p, this);
            if (secret == null) { Notice(p, "인증 대기"); return; }
            if (secret == "" && p.Key == "") throw new IOException("비밀번호를 입력하세요.");
            Render();
            Notice(p, "연결 중");
            var connection = p;
            bool editPc = !p.LocalReadOnly && (!recoveryHold || resume != null);
            if (editPc)
            {
                p = Performance.UpgradeOverlayPreset(p);
                connection = p with { Name = "", ReadOnly = true };
            }
            else if (recoveryHold) connection = MountPlan.RecoveryView(p);
            bool streamReads = Performance.StreamReadOnly(p, recoveryHold);
            var cmd = await plan.Prepare(connection, secret);
            MountPlan.KeepReadSession(cmd, connection, recoveryHold);
            var session = new Mount();
            try
            {
                if (editPc) await session.StartPc(plan, p, cmd, secret, resume,
                    explorerWrites: p.AllowExplorerWrites(explorerWrites, automatic, checkKey, recoveryHold || resume != null));
                else if (streamReads) await session.StartPc(plan, p with { DirTime = 5 }, cmd, secret, streamReads: true);
                else await session.Start(cmd, p.Drive);
            }
            catch
            {
                if (session.CredentialRejected) rejectedCredentials.Add(p.Id);
                if (session.HostKeyReview && p.Protocol == "SFTP") pendingHostKeys.Add(p.Id);
                session.Dispose();
                throw;
            }
            mounts.Add(p.Id, session);
            online.Add(p.Id);
            if (retryCount.TryGetValue(p.Id, out var retry))
                retryCount[p.Id] = ObserveRetry(retry, true, Environment.TickCount64);
            if (!recoveryHold) review.Remove(p.Id);
            Notice(p, recoveryHold ? RecoveryReadOnly : "준비");
            if (session.Editing) Notice(p, session.EditStatus);
        }
        catch (Exception e) when (e is IOException or TimeoutException or HttpRequestException
            or TaskCanceledException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            if (comparingKey)
            {
                Notice(p, "지문 확인 실패 · 서버 주소, 포트, 네트워크와 키 종류를 확인하세요.");
                return;
            }
            if (starting && e is NetworkUnavailable or TimeoutException)
            {
                Retry(p);
                return;
            }
            string reason = e is IOException ? e.Message : "rclone 실행 상태와 서버 응답을 확인하세요.";
            if (reason == Mount.CredentialFailure)
            {
                rejectedCredentials.Add(p.Id);
                Notice(p, "인증 실패 · 계정과 암호 또는 키 파일을 확인하세요.");
            }
            else Notice(p, "처리 실패 · " + reason);
            if (e is UploadHold held)
            {
                Notice(p, held.Message);
                using var warning = UploadWarning(p.Drive, held);
                warning.ShowDialog(this);
            }
            else if (!automatic) MessageBox.Show(this, reason, Text);
        }
        finally { busy.Remove(p.Id); Render(); }
    }

    static Window FingerprintMismatch(Profile p, ServerIdentity saved, ServerIdentity current)
    {
        var dialog = new Window
        {
            Text = "DK-Drive · SFTP 지문 확인", StartPosition = FormStartPosition.CenterParent,
            ClientSize = new(574, 286), FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false
        };
        var title = Caption("서버 지문이 달라 연결을 중지했습니다.");
        title.ForeColor = Color.SandyBrown;
        title.SetBounds(18, 10, 538, 27);
        var server = Input();
        server.AccessibleName = "서버 주소와 포트";
        server.ReadOnly = true;
        server.Text = $"{p.Host}  ·  포트 {p.Port}";
        server.SetBounds(18, 41, 538, 27);
        dialog.Controls.AddRange([title, server]);
        var fingerprintFont = new Font("Consolas", 11);
        dialog.Disposed += (_, _) => fingerprintFont.Dispose();
        void Row(string label, ServerIdentity key, int y)
        {
            var name = Caption($"{label}  ·  {key.Algorithm}");
            name.SetBounds(18, y, 538, 25);
            var value = Input();
            value.ReadOnly = true;
            value.AccessibleName = name.Text;
            value.Font = fingerprintFont;
            value.Text = key.Fingerprint;
            value.SetBounds(18, y + 26, 538, 27);
            dialog.Controls.AddRange([name, value]);
        }
        Row("등록된 지문", saved, 75);
        Row("현재 서버 지문", current, 136);
        var hint = Caption("관리자에게 현재 지문을 확인하세요. 등록된 지문은 유지됩니다.");
        hint.SetBounds(18, 197, 538, 28);
        var close = Btn("닫기");
        close.SetBounds(456, 236, 100, 34);
        close.DialogResult = DialogResult.Cancel;
        dialog.Controls.AddRange([hint, close]);
        dialog.AcceptButton = dialog.CancelButton = close;
        dialog.ActiveControl = close;
        return dialog;
    }

    internal static Window UploadWarning(string drive, UploadHold hold)
    {
        var dialog = new Window
        {
            Text = "DK-Drive · 미전송 파일 확인",
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new(610, 266),
            MinimumSize = new(626, 305),
            MinimizeBox = false
        };
        var title = Caption($"{drive}  {hold.Message}");
        title.ForeColor = Color.SandyBrown;
        title.SetBounds(16, 10, 578, 32);
        var hint = Caption("서버에 저장되지 않은 변경이 있을 수 있습니다. 연결과 로컬 캐시를 유지합니다.");
        hint.SetBounds(16, 42, 578, 30);
        var files = new ListBox
        {
            BackColor = Gray(48), ForeColor = Color.White, BorderStyle = BorderStyle.None,
            AccessibleName = "업로드 대기열", HorizontalScrollbar = true, IntegralHeight = false,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };
        files.SetBounds(16, 85, 578, 104);
        if (hold.Files.Length > 0) files.Items.AddRange(hold.Files);
        else files.Items.Add("파일별 상태를 확인할 수 없습니다. 새로 고침 후 다시 확인하세요.");
        var keep = Btn("연결 유지");
        keep.DialogResult = DialogResult.Cancel;
        keep.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        keep.SetBounds(470, 213, 124, 36);
        dialog.AcceptButton = dialog.CancelButton = keep;
        dialog.Controls.AddRange([title, hint, files, keep]);
        return dialog;
    }

    internal async Task Quit()
    {
        await Task.WhenAll(mounts.Values.Select(m => m.Polling));
        if (quitting || !Enabled) return;
        if (busy.Count > 0)
        {
            Restore();
            status.Text = "처리 중입니다. 잠시 후 종료하세요.";
            return;
        }
        quitting = true;
        monitor.Stop();
        Profile? stopping = null;
        try
        {
            foreach (var (id, mount) in mounts)
            {
                stopping = profiles.First(p => p.Id == id);
                mount.ReserveQuit();
            }
            foreach (var (id, mount) in mounts.ToArray())
            {
                stopping = profiles.First(p => p.Id == id);
                await mount.Stop();
                ReleaseMount(stopping, mount, requested: true);
            }
            Close();
        }
        catch (Exception e) when (e is IOException or HttpRequestException or TimeoutException or TaskCanceledException)
        {
            foreach (var mount in mounts.Values) mount.CancelQuit();
            quitting = false;
            monitor.Start();
            Restore();
            string message = e is IOException ? e.Message : "해제 상태 미확인 · 캐시 유지";
            if (stopping != null) Notice(stopping, message);
            else status.Text = message;
            Render();
            if (e is UploadHold held && stopping != null)
            {
                using var warning = UploadWarning(stopping.Drive, held);
                warning.ShowDialog(this);
            }
        }
    }

#if DK_DEVELOPMENT
    internal const string StartupValue = "DK-Drive-Next-Development";
#else
    internal const string StartupValue = "DK-Drive-Next";
#endif

    void Settings()
    {
        const string key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string name = StartupValue;
        using var dialog = new Window
        {
            Text = "설정",
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new(524, 254),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false
        };
        using var run = Registry.CurrentUser.OpenSubKey(key);
        bool wasRegistered = !preview && run?.GetValue(name) != null;
        var login = new CheckBox
        {
            Text = "Windows 로그인 시 DK-Drive 실행",
            AutoSize = true,
            Location = new(18, 17),
            Checked = wasRegistered,
            AutoCheck = !preview,
            TabStop = !preview,
            ForeColor = preview ? Gray(198) : ForeColor
        };
        var label = Caption("충돌 시 동작");
        label.SetBounds(18, 56, 120, 32);
        var policy = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            BackColor = Gray(55),
            ForeColor = Color.White,
            AccessibleName = "충돌 시 동작"
        };
        policy.Items.AddRange(["매번 선택하기", "로컬 복구본 보존 후 보류", "로컬에 별도 사본 저장"]);
        policy.SetBounds(151, 58, 350, 34);
        var info = Caption("");
        policy.SelectedIndexChanged += (_, _) => info.Text = (RecoveryPolicy)policy.SelectedIndex switch
        {
            RecoveryPolicy.Hold => "PC 저장본을 유지합니다. ‘복구 확인’에서 직접 처리하세요.",
            RecoveryPolicy.Copy => "직접 확인할 때 완전한 파일만 PC에 한 부 더 저장합니다.",
            _ => "직접 연결할 때 미전송 파일이 있으면 처리 방법을 묻습니다."
        };
        try { policy.SelectedIndex = preview ? 0 : (int)store.Policy; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            policy.Enabled = false;
            info.ForeColor = Color.SandyBrown;
            info.Text = "충돌 설정을 읽지 못했습니다. 파일 잠금과 권한을 확인하세요.";
        }
        info.SetBounds(18, 96, 488, 36);
        var note = Caption(preview ? "미리보기에서는 설정을 저장하지 않습니다." : "자동 연결 시에는 서버에 전송하지 않습니다.\n창을 닫으면 트레이에 남습니다.");
        note.SetBounds(18, 132, 488, 52);
        if (!preview) note.Text = "드라이브 설정의 파일 작업에서 쓰기 방식을 선택합니다.\n자동 연결·복구 재개 시 서버에 자동 전송하지 않습니다.";
        var recover = Btn("PC 저장본 복구");
        recover.SetBounds(18, 197, 258, 34);
        recover.Visible = !preview;
        CancellationTokenSource? reviewScan = null;
        dialog.FormClosed += (_, _) => reviewScan?.Cancel();
        recover.Click += async (_, _) =>
        {
            if (reviewScan != null)
            {
                recover.Enabled = false;
                recover.Text = "확인 취소 중…";
                reviewScan.Cancel();
                return;
            }
            using var scan = new CancellationTokenSource();
            reviewScan = scan;
            var registered = profiles.ToArray();
            RecoveryItem? retryItem = null;
            var plan = MountPlan.Default with { Root = store.Root };
            try
            {
                while (true)
                {
                    recover.Text = "PC 저장본 확인 중 · 취소";
                    bool incomplete = false;
                    var items = await Task.Run(() => plan.PreviousFiles(registered, scan.Token,
                        () => incomplete = true, includeCurrentWork: true), scan.Token);
                    scan.Token.ThrowIfCancellationRequested();
                    if (dialog.IsDisposed || !dialog.Visible) return;
                    if (items.Count == 0)
                    {
                        MessageBox.Show(dialog, incomplete
                            ? "복구 폴더를 확인하지 못했습니다. 경로와 접근 권한을 확인한 뒤 다시 시도하세요."
                            : "PC에 남은 작업 사본이나 이전 드라이브의 미전송 파일 및 복구본이 없습니다.", Text);
                        return;
                    }
                    using var recovery = new RecoveryDialog(null, store.RecoveryRoot, items, MountPlan.Default, null,
                        incompleteArchive: incomplete, retryItem: retryItem);
                    if (recovery.ShowDialog(dialog) != DialogResult.Retry) return;
                    retryItem = recovery.SelectedRecovery;
                }
            }
            catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!scan.IsCancellationRequested && !dialog.IsDisposed && dialog.Visible)
                    MessageBox.Show(dialog, "이전 파일을 확인하지 못했습니다. PC 저장본은 유지됩니다.", Text);
            }
            finally
            {
                reviewScan = null;
                if (!recover.IsDisposed)
                {
                    recover.Text = "PC 저장본 복구";
                    recover.Enabled = true;
                }
            }
        };
        var save = Btn("저장");
        save.SetBounds(309, 197, 92, 34);
        save.DialogResult = DialogResult.OK;
        var cancel = Btn("취소");
        cancel.SetBounds(413, 197, 92, 34);
        cancel.DialogResult = DialogResult.Cancel;
        dialog.Controls.AddRange([login, label, policy, info, note, recover, save, cancel]);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog(this) != DialogResult.OK || preview) return;
        try
        {
            if (policy.Enabled) store.Policy = (RecoveryPolicy)policy.SelectedIndex;
            if (login.Checked == wasRegistered) return;
            using var writable = Registry.CurrentUser.CreateSubKey(key);
            if (login.Checked) writable.SetValue(name, "\"" + Application.ExecutablePath + "\"");
            else writable.DeleteValue(name, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { MessageBox.Show(this, "설정을 저장하지 못했습니다. 저장 위치와 시작 프로그램 등록 권한을 확인하세요.", Text); }
    }
}
