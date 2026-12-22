using System.Diagnostics;

namespace DKDrive;

sealed class RecoveryDialog : Window
{
    internal bool AuthenticationRejected { get; private set; }
    internal MountPlan.ReadHostKeyFailure? HostKeyFailure { get; private set; }

    // Display only. Opening, copying and focusing always use the original path.
    internal static string LocationText(string path, Func<string, bool> fits)
    {
        if (path.Length == 0 || fits(path)) return path;
        string leaf = Path.GetFileName(path);
        string prefix = Path.Combine(Path.GetPathRoot(path) ?? "", "…");
        string shortPath = Path.Combine(prefix, leaf);
        if (fits(shortPath))
        {
            var parent = Path.GetDirectoryName(Path.GetDirectoryName(path) ?? "");
            while (!string.IsNullOrEmpty(parent))
            {
                string candidate = Path.Combine(parent, "…", leaf);
                if (fits(candidate)) return candidate;
                parent = Path.GetDirectoryName(parent);
            }
            return shortPath;
        }

        // A long share or leaf can use the whole field. Preserve the suffix and extension.
        if (fits(leaf)) return leaf;
        var offsets = System.Globalization.StringInfo.ParseCombiningCharacters(leaf);
        string best = fits("…") ? "…" : "";
        int low = 1, high = offsets.Length - 1;
        while (low <= high)
        {
            int keep = (low + high) / 2;
            int head = keep / 3;
            string candidate = leaf[..offsets[head]] + "…" + leaf[offsets[^(keep - head)]..];
            if (fits(candidate)) { best = candidate; low = keep + 1; }
            else high = keep - 1;
        }
        return best;
    }

    internal static string ComparisonText(MountPlan.Comparison result) => result switch
    {
        MountPlan.Comparison.Same => "비교 시점에 내용이 같습니다. PC 저장본은 유지합니다.",
        MountPlan.Comparison.LocalChanged => "PC 사본만 변경됨 · 서버와 내용이 다릅니다.",
        MountPlan.Comparison.ServerChanged => "서버 파일만 변경됨 · PC 사본과 내용이 다릅니다.",
        MountPlan.Comparison.BothChanged => "충돌 · 저장한 기준에서 PC와 서버가 서로 다르게 바뀌었습니다.",
        MountPlan.Comparison.Different => "내용이 다릅니다. 서버와 PC 파일을 각각 유지합니다.",
        _ => "서버 파일을 확인할 수 없습니다. 전송을 보류합니다."
    };

    sealed class RecoveryList : ComboBox
    {
        public void RefreshLabels() => RefreshItems();
    }

    internal RecoveryItem? SelectedRecovery { get; private set; }

    // List positions, group numbers and shortened labels can all change on a rescan.
    // Only restore the selection. Always verify the newly scanned object.
    internal static int RetryIndex(List<RecoveryItem> items, RecoveryItem previous)
    {
        int found = -1;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.PathOnDisk != previous.PathOnDisk || item.Name != previous.Name ||
                item.RemovedProfileId != previous.RemovedProfileId || item.PreviousEdit != previous.PreviousEdit ||
                item.Complete != previous.Complete || item.WorkBase != previous.WorkBase ||
                item.CacheBase != previous.CacheBase || item.RecoveryBase != previous.RecoveryBase) continue;
            if (found >= 0) return -1;
            found = i;
        }
        return found;
    }

    public RecoveryDialog(Profile? profile, string recoveryRoot, List<RecoveryItem> items, MountPlan plan, string? supplied,
        bool? workOnline = null, string? selectedWork = null, Func<bool>? rejected = null, bool keyReview = false,
        bool incompleteArchive = false, RecoveryItem? retryItem = null)
    {
        Text = profile == null ? "DK-Drive · PC 저장본 복구" : $"DK-Drive · 복구 확인 · {profile.Drive} {profile.Name}";
        bool working = workOnline != null;
        if (working) Text = $"DK-Drive · PC 작업 사본 · {profile!.Drive} {profile.Name}";
        StartPosition = FormStartPosition.CenterParent;
        bool allowComparison = profile?.CanCompareFiles == true;
        bool emptyWork = working && items.Count == 0;
        ClientSize = new(640, emptyWork ? 207 : allowComparison ? 365 : 322);
        MinimumSize = Size;
        int previous = items.Count(x => x.PreviousEdit);
        var title = Caption($"파일 {items.Count - previous}개 전송 보류");
        if (profile == null)
        {
            int copies = items.Count(item => item.PreviousWorkGroup != null);
            int saved = items.Count(item => item.RecoveryBase != null || item.PreviousEdit);
            title.Text = $"미전송 파일 {items.Count - copies - saved}개 · PC 작업 사본 {copies}개";
            if (saved > 0) title.Text += $" · 복구본 {saved}개";
        }
        else if (working) title.Text = $"PC 작업 사본 {items.Count}개";
        else
        {
            title.ForeColor = Color.SandyBrown;
            if (previous > 0) title.Text += $" · 이전 저장본 {previous}개";
        }
        title.SetBounds(18, 9, 604, 31);
        var hint = Caption(profile == null ? "PC에 남아 있는 파일을 선택하고 다른 이름으로 저장하세요." : "서버 파일은 변경하지 않습니다. PC에 있는 파일을 선택해 사본을 저장하세요.");
        if (working) hint.Text = "‘위치 열기’로 PC 파일을 편집한 뒤 서버 파일과 내용이 같은지 비교하세요.";
        string defaultHint = hint.Text;
        hint.SetBounds(18, 40, 604, 28);
        var list = new RecoveryList
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            DisplayMember = nameof(RecoveryItem.DisplayName),
            BackColor = Gray(55),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            AccessibleName = working ? "PC 작업 사본" : "복구 파일",
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top
        };
        list.SetBounds(18, 77, 604, 32);
        // Keep the original object bound. Different folders can collapse to the same visible suffix.
        var numbers = new Dictionary<RecoveryItem, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < items.Count; i++) numbers[items[i]] = i + 1;
        // Retain one layout for repeated long archive names, independent of the list size.
        (string Name, int Space, Font Font, string Label)? lastArchive = null;
        list.FormattingEnabled = true;
        list.Format += (_, e) =>
        {
            if (e.ListItem is not RecoveryItem item || !numbers.TryGetValue(item, out int number)) return;
            int width = list.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - Px(10);
            bool Fits(string value) => TextRenderer.MeasureText(value, list.Font, Size.Empty,
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width <= width;
            string full = item.DisplayName;
            if (item.RecoveryBase != null && item.PendingGroup != null)
            {
                // The archive label already includes a unique copy number.
                string group = full[..^item.Name.Length];
                int space = width - TextRenderer.MeasureText(group, list.Font, Size.Empty,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
                if (lastArchive is not { } last || last.Name != item.Name || last.Space != space ||
                    !ReferenceEquals(last.Font, list.Font))
                    lastArchive = (item.Name, space, list.Font, LocationText(item.Name, v => Fits(group + v)));
                e.Value = group + lastArchive.Value.Label;
                return;
            }
            if (Fits(full)) return;
            string prefix = $"{number}. " + full[..^item.Name.Length];
#if WINFSP_DEV
            if (item.HistoryStamp != null) prefix = full[..^item.Name.Length];
#endif
            string leaf = Path.GetFileName(item.Name);
            string? folder = Path.GetFileName(Path.GetDirectoryName(item.Name));
            string tail = string.IsNullOrEmpty(folder) ? "" : Path.Combine("…", folder, leaf);
            e.Value = tail != "" && Fits(prefix + tail) ? prefix + tail
                : prefix + LocationText(item.Name, path => Fits(prefix + path));
        };
        var detail = Caption("");
        detail.SetBounds(18, 115, 604, 28);
        var state = Caption("");
        state.SetBounds(18, 149, 604, 30);
        var location = Input();
        location.AccessibleName = "파일 위치";
        location.ReadOnly = true;
        location.SetBounds(18, 186, 476, 32);
        string fullPath = "";
        string? locationRoot = null;
        void CompactLocation()
        {
            int width = location.ClientSize.Width - Px(8);
            location.Text = LocationText(fullPath, text => TextRenderer.MeasureText(text, location.Font,
                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width <= width);
            location.Select(0, 0);
        }
        location.Enter += (_, _) => { location.Text = fullPath; location.SelectAll(); };
        location.Leave += (_, _) => CompactLocation();
        location.Resize += (_, _) => { if (!location.Focused) CompactLocation(); };
        var open = Btn("위치 열기", (_, _) =>
        {
            try
            {
                if (locationRoot != null) RecoveryItem.CheckWorkPath(locationRoot, fullPath);
                string? folder = Path.GetDirectoryName(fullPath);
                if (folder != null && Directory.Exists(folder))
                {
                    Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
            MessageBox.Show(this, "폴더를 열 수 없습니다. ‘다시 확인’을 눌러 경로를 확인하세요.", Text);
        });
        open.SetBounds(504, 183, 118, 34);
        open.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        var compare = Btn("서버와 비교");
        compare.SetBounds(504, 224, 118, 34);
        compare.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        var result = Caption("");
        result.SetBounds(18, 224, 476, 34);
        result.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        result.AccessibleName = "서버 비교 결과";
        var note = Caption(profile == null ? "서버와 비교하거나 전송하지 않습니다. PC 저장본은 유지됩니다." : "읽기 전용으로 연결해도 미전송 파일은 PC에 남습니다.");
        if (working) note.Text = "편집한 파일은 이 PC에만 저장됩니다. 서버에 자동으로 전송하지 않습니다.";
        note.ForeColor = Gray(211);
        if (profile == null && incompleteArchive)
        {
            note.Text = "일부 복구 폴더를 읽지 못했습니다. 경로와 권한을 살핀 뒤 ‘다시 확인’을 누르세요.";
            note.ForeColor = Color.SandyBrown;
        }
        note.SetBounds(18, allowComparison ? 267 : 224, 604, 28);
        foreach (Control control in new Control[] { hint, detail, state, location, note })
            control.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;

        var serverCopy = Btn("서버 사본 저장");
        serverCopy.SetBounds(478, 263, 144, 34);
        serverCopy.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        serverCopy.Visible = false;
        MountPlan.ServerVersion? serverVersion = null;
#if WINFSP_DEV
        bool canResume = !working && !keyReview && profile != null && PcDrive.CanResume(plan, profile, items);
        if (canResume)
        {
            note.Text = "편집을 계속하면 모든 PC 저장본이 서버 파일 대신 표시됩니다.";
            note.Width = 450;
        }
#endif
        string defaultNote = note.Text;
        void OfferServerCopy(MountPlan.ServerVersion? version)
        {
            serverVersion = version;
            serverCopy.Visible = version != null;
            note.Width = (version == null ? open.Right : serverCopy.Left - Px(10)) - note.Left;
#if WINFSP_DEV
            if (canResume) note.Width = serverCopy.Left - Px(10) - note.Left;
#endif
            note.Text = version == null ? defaultNote : "‘다른 이름으로 저장’은 PC 작업 사본을 복사합니다.";
        }

        var footer = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Bottom,
            Height = 61,
            Padding = new(8, 10, 8, 0),
            BackColor = Gray(32)
        };
        var later = Btn(working ? "닫기" : "나중에 처리");
        later.DialogResult = DialogResult.Cancel;
        CancelButton = later;
        var check = Btn("다시 확인");
        check.DialogResult = DialogResult.Retry;
        var proceed = Btn("읽기 전용 연결");
        proceed.DialogResult = DialogResult.OK;
        proceed.AccessibleDescription = "이 연결에서는 전체 캐시를 사용하지 않고 서버에서 다시 읽습니다. 미전송 파일은 PC에 남습니다.";
        Tips.SetToolTip(proceed, proceed.AccessibleDescription);
        proceed.Visible = profile != null;
#if WINFSP_DEV
        Button? resume = null;
        if (canResume)
        {
            resume = Btn("PC 편집 계속");
            resume.DialogResult = DialogResult.Continue;
            resume.SetBounds(478, 263, 144, 34);
            resume.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            proceed.EnabledChanged += (_, _) => resume.Enabled = proceed.Enabled && canResume;
            Controls.Add(resume);
        }
#endif
        var copy = Btn("다른 이름으로 저장");
        CancellationTokenSource? lookup = null;
        void CancelLookup()
        {
            lookup?.Cancel();
            lookup = null;
        }
        FormClosed += (_, _) => CancelLookup();
        Disposed += (_, _) => CancelLookup();
        CancellationTokenSource? comparing = null;
        FileSystemWatcher? watcher = null;
        int edits = 0;
        void ShowDetail(RecoveryItem item)
        {
            var info = new FileInfo(item.PathOnDisk);
            detail.Text = info.Exists ? $"{item.Reason}    {info.Length:N0} 바이트    {info.LastWriteTime:g}"
                : "파일 위치를 확인하고 ‘다시 확인’을 눌러 주세요.";
            Tips.SetToolTip(detail, detail.Text);
        }
        void Edited(RecoveryItem item)
        {
            OfferServerCopy(null);
            result.ForeColor = Color.SandyBrown;
            result.Text = watcher == null ? "변경 감지가 중단되었습니다. ‘다시 확인’을 눌러 주세요."
                : File.Exists(item.PathOnDisk) ? "PC 작업 사본이 변경되었습니다. 서버와 다시 비교하세요."
                : "파일이 이동되거나 삭제되었습니다. ‘다시 확인’을 눌러 주세요.";
            Tips.SetToolTip(result, result.Text);
            ShowLocation(item.PathOnDisk, "PC 작업 사본 위치");
            KeyBlocked();
        }
        void WatchSelection()
        {
            watcher?.Dispose();
            watcher = null;
            if (list.SelectedItem is not RecoveryItem item) return;
            var ui = SynchronizationContext.Current!;
            try
            {
                var file = new FileSystemWatcher(Path.GetDirectoryName(item.PathOnDisk)!, Path.GetFileName(item.PathOnDisk));
                watcher = file;
                void Changed(object sender, EventArgs args) => ui.Post(_ =>
                {
                    if (IsDisposed || watcher != file) return;
                    edits++;
                    if (args is ErrorEventArgs)
                    {
                        file.Dispose();
                        watcher = null;
                    }
                    if (comparing == null && footer.Enabled && !copy.Enabled) return;
                    ShowDetail(item);
                    if (comparing == null) Edited(item);
                }, null);
                file.Changed += Changed;
                file.Created += Changed;
                file.Deleted += Changed;
                file.Renamed += Changed;
                file.Error += Changed;
                file.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                watcher?.Dispose();
                watcher = null;
            }
        }
        if (working)
        {
            Shown += (_, _) => WatchSelection();
            list.SelectedIndexChanged += (_, _) => { if (Visible) WatchSelection(); };
            Disposed += (_, _) => watcher?.Dispose();
        }
        const string changedCopy = "저장 당시와 내용이 다릅니다. ‘위치 열기’로 파일을 확인하세요.";
        void RequireRefresh(RecoveryItem item, RecoveryChanged error)
        {
            CancelLookup();
            OfferServerCopy(null);
#if WINFSP_DEV
            if (resume != null)
            {
                resume.Visible = canResume = false;
                note.Text = defaultNote = "PC 저장본이 바뀌었습니다. 다시 확인하세요.";
            }
#endif
            copy.Enabled = compare.Enabled = false;
            detail.Text = "현재 파일의 크기와 내용을 다시 확인해야 합니다.";
            Tips.SetToolTip(detail, null);
            result.Text = "";
            Tips.SetToolTip(result, null);
            state.ForeColor = Color.SandyBrown;
            ShowLocation(item.PathOnDisk, item.RecoveryBase == null ? error.Message : changedCopy);
            KeyBlocked();
            check.Select();
        }
        bool KeyBlocked()
        {
            if (!keyReview && HostKeyFailure == null) return false;
            compare.Enabled = false;
            if (emptyWork) title.Text = "PC에 저장된 작업 사본이 없습니다.";
            if (working) proceed.Enabled = false;
            else proceed.Text = "지문 확인 후 연결";
#if WINFSP_DEV
            if (resume != null)
            {
                resume.Visible = canResume = false;
                defaultNote = "읽기 전용으로 연결해도 미전송 파일은 PC에 남습니다.";
            }
#endif
            hint.Text = emptyWork ? "창을 닫고 서버 지문을 확인한 뒤 다시 시도하세요." : working
                ? "지문 확인 전에는 PC에 저장한 사본만 사용할 수 있습니다."
                : "PC에 사본을 저장하거나 지문을 확인한 뒤 읽기 전용으로 연결하세요.";
            OfferServerCopy(null);
            result.ForeColor = Color.SandyBrown;
            result.Text = HostKeyFailure?.Message ?? "서버 지문 확인 필요 · 서버 읽기를 보류했습니다.";
            Tips.SetToolTip(result, result.Text);
            return true;
        }
        string? RequestSecret(Profile p, string action, Form? owner = null)
        {
            // A running mount can report a rejection while this dialog or a file picker is open.
            if (AuthenticationRejected || rejected?.Invoke() == true) return MainWindow.Prompt(p, owner ?? this, action);
            string value = supplied ?? p.Secret;
            return value == "" && (p.Key == "" || supplied == null) ? MainWindow.Prompt(p, owner ?? this, action) : value;
        }
#if WINFSP_DEV
        bool reviewExpired = false;
        bool monitorLost = false;
        CancellationTokenSource? exporting = null;
#endif
        compare.Click += async (_, _) =>
        {
            if (comparing != null) { comparing.Cancel(); return; }
            OfferServerCopy(null);
            Tips.SetToolTip(result, null);
            if (profile == null || list.SelectedItem is not RecoveryItem { Complete: true } item) return;
            result.ForeColor = Color.SandyBrown;
            state.ForeColor = ForeColor;
            if (working) ShowLocation(item.PathOnDisk, "PC 작업 사본 위치");
            if (KeyBlocked()) return;
            if (profile.Protocol == "SFTP" && !File.Exists(plan.KnownHosts))
            {
                result.Text = "등록된 서버 지문이 없습니다. 읽기 전용 연결로 확인하세요.";
                return;
            }
            string? secret = RequestSecret(profile, "비교");
            if (secret == null || (secret == "" && profile.Key == "")) { result.Text = "비교를 취소했습니다. PC 저장본을 유지합니다."; return; }
            using var cancel = new CancellationTokenSource();
            comparing = cancel;
            CancelButton = compare;
            compare.DialogResult = DialogResult.None;
            list.Enabled = footer.Enabled = false;
            compare.Text = "비교 취소";
            result.Text = "서버 파일을 읽어 SHA-256을 비교하고 있습니다.";
            try
            {
                int before = edits;
                var (comparison, version) = await plan.CompareVersions(profile, secret, item, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                if (working)
                {
                    ShowDetail(item);
                    if (edits != before) { Edited(item); return; }
                    OfferServerCopy(version);
                }
                result.Text = ComparisonText(comparison);
                if (working && watcher == null && comparison != MountPlan.Comparison.Unknown)
                    hint.Text = "변경 감지 불가 · 파일을 수정한 뒤 다시 비교하세요.";
                else if (comparison == MountPlan.Comparison.Same) result.ForeColor = Color.LightGreen;
            }
            catch (RecoveryChanged error) { RequireRefresh(item, error); }
            catch (MountPlan.ReadHostKeyFailure error)
            {
                HostKeyFailure = error;
                KeyBlocked();
            }
            catch (MountPlan.ReadCredentialRejected error)
            {
                AuthenticationRejected = true;
                result.Text = error.Message;
            }
            catch (OperationCanceledException) { result.Text = "비교를 취소했습니다. PC 저장본을 유지합니다."; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { result.Text = "비교 실패 · 서버 연결과 파일 접근 권한을 확인하세요."; }
            finally
            {
                comparing = null;
                CancelButton = later;
                list.Enabled = footer.Enabled = true;
                compare.Text = "서버와 비교";
                Tips.SetToolTip(result, result.Text);
                if (!copy.Enabled) check.Select();
                else if (KeyBlocked()) copy.Select();
                else if (working) compare.Select();
#if WINFSP_DEV
                if (reviewExpired) ExpireReview();
#endif
            }
        };
        const string savedHint = "‘위치 열기’는 저장 폴더를 엽니다. 비교 대상은 목록의 PC 작업 사본입니다.";
        void ShowLocation(string path, string message, string? root = null)
        {
            if (hint.Text == savedHint) hint.Text = defaultHint;
            locationRoot = list.SelectedItem is RecoveryItem item && path == item.PathOnDisk ? item.SourceRoot : root;
            state.Text = message;
            Tips.SetToolTip(state, message);
            fullPath = path;
            if (location.Focused) { location.Text = path; location.SelectAll(); }
            else CompactLocation();
            Tips.SetToolTip(location, path);
        }
        void ShowExport(string path, string message, string? root = null)
        {
            ShowLocation(path, message, root);
            if (working && hint.Text == defaultHint) hint.Text = savedHint;
        }
#if WINFSP_DEV
        void ExpireReview()
        {
            // Resume applies to the entire reviewed set, including unselected files.
            reviewExpired = true;
            canResume = false;
            resume!.Visible = false;
            CancelLookup();
            comparing?.Cancel();
            result.Text = "";
            Tips.SetToolTip(result, null);
            note.ForeColor = Color.SandyBrown;
            hint.Text = "PC 저장본을 다시 확인하세요. 전송 요청은 ‘전송 상태’에서 확인할 수 있습니다.";
            note.Text = defaultNote = monitorLost ? "변경 감지가 중단됐습니다. ‘다시 확인’을 누르세요."
                : "PC 저장본이 변경됐습니다. ‘다시 확인’을 눌러 목록을 갱신하세요.";
            note.Width = open.Right - note.Left;
            if (exporting != null || comparing != null) return;
            list.Enabled = copy.Enabled = compare.Enabled = false;
            detail.Text = "이전 비교 결과는 더 이상 유효하지 않습니다.";
            Tips.SetToolTip(detail, null);
            check.Select();
        }
        if (resume != null)
        {
            Shown += (_, _) =>
            {
                var ui = SynchronizationContext.Current!;
                try
                {
                    var folder = plan.CachePath(profile!);
                    RecoveryItem.CheckWorkPath(plan.Root, folder);
                    watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true };
                    int posted = 0;
                    void Changed(object sender, EventArgs args)
                    {
                        if (Interlocked.Exchange(ref posted, 1) != 0) return;
                        ui.Post(_ =>
                        {
                            if (IsDisposed || watcher != sender) return;
                            monitorLost = args is ErrorEventArgs;
                            ExpireReview();
                        }, null);
                    }
                    watcher.Changed += Changed;
                    watcher.Created += Changed;
                    watcher.Deleted += Changed;
                    watcher.Renamed += Changed;
                    watcher.Error += Changed;
                    watcher.EnableRaisingEvents = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                    or System.ComponentModel.Win32Exception)
                {
                    monitorLost = true;
                    ExpireReview();
                }
            };
            Disposed += (_, _) => { watcher?.Dispose(); watcher = null; };
        }
#else
        CancellationTokenSource? exporting = null;
#endif
        void StopExport()
        {
            exporting?.Cancel();
            state.Text = "저장 취소 중 · 임시 파일을 정리하고 있습니다.";
            Tips.SetToolTip(state, state.Text);
        }
#if WINFSP_DEV
        bool historyView = profile == null && items.Count > 0 && items.All(x => x.HistoryStamp != null);
        RecoveryItem? inspected = null;
        bool Unconfirmed(RecoveryItem item) => !working && profile != null && item.UnconfirmedStage(plan, profile);
        Button? historyButton = null;
        if (historyView)
        {
            Text = "DK-Drive · 이전 사본";
            title.Text = $"이전 사본 {items.Count}개 · 파일 수정 시각순";
            hint.Text = defaultHint = "같은 경로에 있던 다른 파일일 수 있습니다. 새 이름으로 저장해 내용을 확인하세요.";
            note.Text = defaultNote = "현재 편집본과 서버 원본은 변경하지 않습니다.";
            later.Text = "닫기";
            list.AccessibleName = "이전 사본 선택";
        }
        if (!working && profile != null && items.Any(x => x.HasStagePath(plan, profile)))
        {
            var history = historyButton = Btn("이전 사본");
            history.SetBounds(504, 5, 118, 34);
            history.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            title.Width = 476;
            Controls.Add(history);
            bool searching = false;
            void EnableHistory() => history.Enabled = !searching && list.Enabled &&
                list.SelectedItem is RecoveryItem selected && selected.HasStagePath(plan, profile);
            list.EnabledChanged += (_, _) => EnableHistory();
            list.SelectedIndexChanged += (_, _) => EnableHistory();
            EnableHistory();
            history.Click += async (_, _) =>
            {
                if (list.SelectedItem is not RecoveryItem selected) return;
                CancelLookup();
                using var scan = new CancellationTokenSource();
                lookup = scan;
                var token = scan.Token;
                searching = true;
                EnableHistory();
                ShowLocation(selected.PathOnDisk, "이전 사본을 찾고 있습니다.");
                try
                {
                    RecoveryItem? retryVersion = null;
                    while (!token.IsCancellationRequested)
                    {
                        var versions = await Task.Run(() => selected.History(plan, profile, token), token);
                        if (lookup != scan || IsDisposed || !list.Enabled) return;
                        if (versions.Count == 0)
                        {
                            ShowLocation(selected.PathOnDisk, "이 파일의 이전 사본이 없습니다.");
                            return;
                        }
                        ShowLocation(selected.PathOnDisk, "현재 PC 저장본 위치");
                        using var dialog = new RecoveryDialog(null, recoveryRoot, versions, plan, null, retryItem: retryVersion);
                        if (dialog.ShowDialog(this) != DialogResult.Retry) break;
                        retryVersion = dialog.SelectedRecovery;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (lookup == scan && !IsDisposed)
                        ShowLocation(selected.PathOnDisk, "이전 사본을 읽지 못했습니다. 경로와 권한을 확인하세요.");
                }
                finally
                {
                    if (lookup == scan) lookup = null;
                    searching = false;
                    if (!IsDisposed) EnableHistory();
                }
            };
        }
#endif
        copy.Click += async (_, _) => await Export(false);
        serverCopy.Click += async (_, _) => await Export(true);
        async Task Export(bool server)
        {
            if (exporting != null) { StopExport(); return; }
            if (list.SelectedItem is not RecoveryItem item) return;
#if WINFSP_DEV
            bool unconfirmed = Unconfirmed(item);
            if (historyView || unconfirmed)
            {
                if (server || inspected == null || inspected.PathOnDisk != item.PathOnDisk) return;
                item = inspected;
            }
            if (!unconfirmed && !item.Complete) return;
#else
            if (!item.Complete) return;
#endif
            var version = serverVersion;
            int before = edits;
            bool Current() => !server || (working && profile != null && version != null && serverVersion == version &&
                edits == before && ReferenceEquals(list.SelectedItem, item));
            if (!Current()) return;
            string name = Path.GetFileName(item.Name);
#if WINFSP_DEV
            string suffix = historyView ? " (이전 사본)" : unconfirmed ? " (미확인)" : item.PreviousEdit ? " (이전 저장본)" : "";
            if (suffix.Length != 0) name = Path.GetFileNameWithoutExtension(name) + suffix + Path.GetExtension(name);
#endif
            using var picker = new SaveFileDialog
            {
                FileName = server ? Path.GetFileNameWithoutExtension(name) + " (서버)" + Path.GetExtension(name) : name,
                Title = server ? "비교한 서버 사본을 PC에 저장" : working ? "작업 사본을 다른 이름으로 저장" : "새 파일로 복구",
                OverwritePrompt = false, CheckWriteAccess = false, RestoreDirectory = true
            };
#if WINFSP_DEV
            if (unconfirmed) picker.Title = "미확인 PC 사본 저장 · 내용이 일부 누락될 수 있습니다";
#endif
            if (picker.ShowDialog(this) != DialogResult.OK || !Current()) return;
#if WINFSP_DEV
            if (reviewExpired) return;
#endif
            bool checkingDestination = server;
            CancelLookup();
            bool canCompare = compare.Enabled;
            using var cancel = new CancellationTokenSource();
            exporting = cancel;
            string destination = picker.FileName;
            serverCopy.Enabled = false;
            copy.Text = "저장 취소";
            CancelButton = copy;
            copy.DialogResult = DialogResult.None;
            compare.Enabled = later.Enabled = proceed.Enabled = check.Enabled = list.Enabled = open.Enabled = false;
            copy.Select();
            state.ForeColor = ForeColor;
            state.Text = server ? "PC 저장 위치를 확인하고 있습니다." : "사본 저장 및 내용 대조 중";
            Tips.SetToolTip(state, state.Text);
            try
            {
                if (server)
                {
                    // Let the user correct a local path before asking for credentials.
                    // SaveServerVersion repeats this check after the prompt.
                    destination = await Task.Run(() => plan.CheckExportDestination(profile!, destination), cancel.Token);
                    cancel.Token.ThrowIfCancellationRequested();
                    if (!Current()) return;
                    checkingDestination = false;
                    string? secret = RequestSecret(profile!, "저장");
                    if (!Current()) return;
                    if (secret == null || (secret == "" && profile!.Key == "")) throw new OperationCanceledException();
                    cancel.Token.ThrowIfCancellationRequested();
                    ShowLocation(item.PathOnDisk, "서버 사본을 내려받아 비교한 내용과 대조하고 있습니다.");
                    await Task.Run(() => plan.SaveServerVersion(profile!, secret, item, version!, destination, cancel.Token));
                    ShowExport(destination, "서버 사본 저장 완료 · 저장한 파일 위치", Path.GetPathRoot(destination));
                    return;
                }
#if WINFSP_DEV
                if (unconfirmed)
                {
                    await Task.Run(() => item.ExportStage(plan, profile!, destination, cancel.Token));
                    ShowExport(destination, "미확인 사본 저장 완료 · 파일을 열어 내용을 확인하세요.", Path.GetPathRoot(destination));
                    return;
                }
#endif
                await Task.Run(() => plan.ExportLocalCopy(item, destination, cancel.Token));
                ShowExport(destination, working ? "PC 사본 저장 완료 · 저장한 파일 위치" : "저장한 사본 · 내용 일치 확인");
            }
            catch (OperationCanceledException)
            {
                ShowLocation(item.PathOnDisk, "저장을 취소했습니다. 원본은 그대로 유지합니다.");
            }
            catch (RecoveryChanged error) { RequireRefresh(item, error); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                if (ex is MountPlan.ReadCredentialRejected) AuthenticationRejected = true;
                if (ex is MountPlan.ReadHostKeyFailure failure)
                {
                    HostKeyFailure = failure;
                    ShowLocation(item.PathOnDisk, "서버 사본 저장 중지 · PC 작업 사본은 유지됩니다.");
                    KeyBlocked();
                }
                else if (checkingDestination)
                {
                    if (!Current()) return;
                    state.ForeColor = Color.SandyBrown;
                    ShowLocation(item.PathOnDisk, ex is IOException ? ex.Message : "저장 위치를 확인할 수 없습니다. 다른 폴더를 선택하세요.");
                }
                else if (server)
                {
                    OfferServerCopy(null);
                    state.ForeColor = Color.SandyBrown;
                    result.ForeColor = Color.SandyBrown;
                    result.Text = "서버와 다시 비교한 뒤 새 위치를 선택하세요.";
                    Tips.SetToolTip(result, result.Text);
                    ShowLocation(item.PathOnDisk, ex is IOException ? ex.Message : "저장 실패 · 연결과 폴더 권한을 확인하세요.");
                }
#if WINFSP_DEV
                else if (unconfirmed)
                    ShowLocation(item.PathOnDisk, "저장 실패 · DK-Drive 폴더 밖의 PC 경로에 새 이름으로 저장하세요.");
#endif
                else ShowLocation(item.PathOnDisk, "저장 실패 · 기존 파일과 겹치지 않는 새 위치를 선택하세요.");
            }
            finally
            {
                exporting = null;
                serverCopy.Enabled = true;
                CancelButton = later;
                copy.Text = "다른 이름으로 저장";
                later.Enabled = proceed.Enabled = check.Enabled = list.Enabled = open.Enabled = true;
                compare.Enabled = canCompare && copy.Enabled;
                KeyBlocked();
                if (!copy.Enabled) check.Select();
                else if (checkingDestination && Current()) serverCopy.Select();
#if WINFSP_DEV
                if (reviewExpired) ExpireReview();
#endif
            }
        }
        if (working)
        {
            proceed.Visible = false;
            if (emptyWork)
            {
                title.Text = "PC에 저장된 작업 사본이 없습니다.";
                hint.Text = "드라이브에서 파일을 열려면 탐색기를 사용하세요.";
                list.Visible = detail.Visible = state.Visible = location.Visible = open.Visible = copy.Visible = false;
                list.Enabled = copy.Enabled = open.Enabled = compare.Enabled = false;
                note.Top = 69;
                compare.Top = result.Top = 104;
                Shown += (_, _) => ActiveControl = later;
            }
            Shown += (_, _) =>
            {
                int index = items.FindIndex(item => item.Name == selectedWork);
                if (index >= 0) list.SelectedIndex = index;
                if (!emptyWork) list.Select();
            };
        }
        foreach (var b in new[] { later, proceed, check, copy })
        {
            b.TabIndex = 3 - footer.Controls.Count;
            b.Size = new(b == copy ? 166 : b == proceed ? 135 : 116, 35);
            b.Margin = new(3);
            footer.Controls.Add(b);
        }
        list.SelectedIndexChanged += async (_, _) =>
        {
            CancelLookup();
            OfferServerCopy(null);
            if (list.SelectedItem is not RecoveryItem item) return;
            SelectedRecovery = item;
            state.ForeColor = ForeColor;
            hint.Text = item.PreviousEdit ? "저장이 중단되기 전의 사본입니다. ‘다른 이름으로 저장’으로 복구하세요."
                : item.RecoveryBase != null ? "복구본 번호는 시간순이 아닙니다. 파일 크기와 수정 시각을 확인하세요."
                : item.NameNumber != null ? "같아 보이지만 다른 이름입니다. 파일 크기와 수정 시각을 확인하세요."
                : item.Variant == null ? defaultHint
                : item.Complete ? "후보 번호는 최신순이 아닙니다. 다른 이름으로 저장해 내용을 비교하세요."
                : "전체 내용을 확인할 수 없는 후보입니다. 다른 후보를 선택해 확인하세요.";
            Tips.SetToolTip(list, item.DisplayName);
            copy.Enabled = item.Complete && item.RecoveryBase == null;
            compare.Enabled = profile != null && plan.ComparisonPath(profile, item) != null;
            result.ForeColor = Gray(211);
            result.Text = item.PreviousEdit ? "마지막 변경은 빠져 있을 수 있습니다. 서버 전송은 보류됩니다."
                : !item.Complete ? "부분 캐시는 서버와 비교할 수 없습니다."
                : compare.Enabled ? "선택한 서버 파일만 읽습니다. 원본은 변경하지 않습니다."
                : item.Receipt is { Baseline: null } ? "비교할 원본을 확인할 수 없습니다. PC 사본은 저장할 수 있습니다."
                : profile == null ? "복구할 PC 저장본을 선택하세요." : "현재 연결과 경로가 달라 PC 저장본만 확인할 수 있습니다.";
            Tips.SetToolTip(result, null);
            KeyBlocked();
            Tips.SetToolTip(detail, item.Reason);
            detail.Text = item.Reason;
            ShowLocation(item.PathOnDisk, item.Complete ? "PC 저장본 · 사본 확인 중" : "부분 캐시는 내보낼 수 없습니다. 캐시 폴더를 확인하세요.");
            if (item.EmptyFolder)
            {
                hint.Text = "빈 폴더가 PC에 남아 있습니다. ‘위치 열기’로 상위 폴더를 확인하세요.";
                ShowLocation(item.PathOnDisk, "빈 폴더 · 서버 미전송");
                result.Text = "서버에 생성됐는지 확인할 때까지 전송을 보류합니다.";
            }
#if WINFSP_DEV
            inspected = null;
            bool unconfirmed = Unconfirmed(item);
            if (historyView || unconfirmed)
            {
                if (unconfirmed)
                {
                    historyButton!.Enabled = false;
                    hint.Text = "일부 내용이 빠졌을 수 있습니다. ‘다른 이름으로 저장’ 후 내용을 확인하세요.";
                    result.Text = "서버 비교와 전송은 보류됩니다. PC 원본은 그대로 남습니다.";
                    state.ForeColor = Color.SandyBrown;
                }
                copy.Enabled = false;
                ShowLocation(item.PathOnDisk, "선택한 사본을 읽고 있습니다.");
                using var reading = new CancellationTokenSource();
                lookup = reading;
                var cancellation = reading.Token;
                try
                {
                    var candidate = await Task.Run(() => unconfirmed
                        ? item.InspectStage(plan, profile!, cancellation) : item.InspectHistory(cancellation), cancellation);
                    if (lookup != reading || IsDisposed || reviewExpired || !ReferenceEquals(list.SelectedItem, item)) return;
                    inspected = candidate;
                    detail.Text = Path.GetFileName(item.Name);
                    Tips.SetToolTip(detail, item.Name);
                    ShowLocation(item.PathOnDisk, unconfirmed ? "저장 완료 여부 미확인 · PC에 별도 사본만 저장할 수 있습니다."
                        : "선택한 사본을 새 파일로 저장할 수 있습니다.");
                    copy.Enabled = true;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (lookup == reading && !IsDisposed)
                        ShowLocation(item.PathOnDisk, "사본을 읽지 못했습니다. ‘다시 확인’을 누르세요.");
                }
                finally
                {
                    if (lookup == reading)
                    {
                        lookup = null;
                        if (unconfirmed && !IsDisposed && !reviewExpired) historyButton!.Enabled = list.Enabled;
                    }
                }
                return;
            }
#endif
            if (!item.Complete) return;
            using var current = new CancellationTokenSource();
            lookup = current;
            try
            {
                ShowDetail(item);
                if (item.RecoveryBase != null)
                {
                    ShowLocation(item.PathOnDisk, "저장 당시의 내용과 비교하고 있습니다.");
                    var verify = current.Token;
                    await Task.Run(async () =>
                    {
                        verify.ThrowIfCancellationRequested();
                        using var source = item.OpenSource();
                        await item.CheckedHash(source, verify);
                    }, verify);
                    if (current != lookup || IsDisposed) return;
                    copy.Enabled = true;
                    ShowLocation(item.PathOnDisk, "저장 당시와 내용이 같습니다. 다른 이름으로 저장할 수 있습니다.");
                    return;
                }
                if (working || item.PreviousWorkGroup != null) { ShowLocation(item.PathOnDisk, "PC 작업 사본 위치"); return; }
                var token = current.Token;
                var path = await Task.Run(() => item.FindCopy(recoveryRoot, item.RemovedProfileId ?? profile!.Id, token), token);
                if (current != lookup || IsDisposed) return;
                if (path != null) ShowLocation(path, "자동 저장한 사본 · 내용 일치 확인", recoveryRoot);
                else ShowLocation(item.PathOnDisk, "PC 저장본 위치");
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { }
            catch (RecoveryChanged error)
            {
                if (current != lookup || IsDisposed || comparing != null) return;
                if (item.RecoveryBase == null) RequireRefresh(item, error);
                else
                {
                    state.ForeColor = Color.SandyBrown;
                    ShowLocation(item.PathOnDisk, changedCopy);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (current != lookup || IsDisposed) return;
                state.ForeColor = Color.SandyBrown;
                ShowLocation(item.PathOnDisk, item.RecoveryBase == null ? "사본 확인 실패 · 기존 캐시를 유지했습니다."
                    : "복구본을 읽지 못했습니다. 잠금과 권한을 확인한 뒤 ‘다시 확인’을 누르세요.");
            }
            finally
            {
                if (current == lookup) lookup = null;
            }
        };
        Controls.AddRange([title, hint, list, detail, state, location, open]);
        result.Visible = allowComparison;
        compare.Visible = allowComparison && !emptyWork;
        Controls.AddRange([result, compare, note, serverCopy, footer]);
        if (!working && profile is { Protocol: "SFTP" })
        {
#if WINFSP_DEV
            bool CanSend(RecoveryItem item) => !profile.ReadOnly && allowComparison &&
                item is { Complete: true, Receipt: not null, InspectedHash.Length: 32, Variant: null,
                    RemovedProfileId: null, RecoveryBase: null, WorkBase: null, HistoryStamp: null } &&
                item.HasStagePath(plan, profile);
            if (!keyReview && items.Any(CanSend))
            {
                ClientSize = new(ClientSize.Width, ClientSize.Height + 44);
                MinimumSize = Size;
                var send = Btn("파일 전송…");
                send.SetBounds(478, 305, 144, 34);
                send.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                var info = Caption("기본 동작은 같은 서버 폴더에 새 파일로 저장합니다.");
                info.SetBounds(18, 305, 450, 34);
                info.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                Controls.AddRange([info, send]);
                hint.Text = defaultHint = "PC 사본을 저장하거나 서버로 전송하세요. 기존 원본 교체는 별도로 확인합니다.";
                bool Ready() => list.Enabled && copy.Enabled && !reviewExpired && HostKeyFailure == null &&
                    list.SelectedItem is RecoveryItem selected && CanSend(selected);
                void RefreshSend() => send.Enabled = Ready();
                list.SelectedIndexChanged += (_, _) => RefreshSend();
                list.EnabledChanged += (_, _) => RefreshSend();
                copy.EnabledChanged += (_, _) => RefreshSend();
                compare.EnabledChanged += (_, _) => RefreshSend();
                RefreshSend();
                send.Click += (_, _) =>
                {
                    if (!Ready() || list.SelectedItem is not RecoveryItem item) return;
                    if (!File.Exists(plan.KnownHosts))
                    {
                        result.Text = "등록된 서버 지문이 없습니다. 읽기 전용 연결로 확인하세요.";
                        return;
                    }
                    using var dialog = new SendAsDialog(plan, profile, item,
                        owner => RequestSecret(profile, "전송", owner),
                        () => !reviewExpired && HostKeyFailure == null && ReferenceEquals(list.SelectedItem, item));
                    dialog.ShowDialog(this);
                    if (!dialog.Attempted) return;
                    AuthenticationRejected |= dialog.AuthenticationRejected;
                    HostKeyFailure ??= dialog.HostKeyFailure;
                    // Reload both the protected receipt and the request list. Never replay a send.
                    DialogResult = DialogResult.Retry;
                };
            }
#endif
            var requests = new NewFileRequest(plan, profile);
            bool empty = items.Count == 0;
            if (empty)
            {
                title.Text = "PC 저장본 없음";
                hint.Text = "남아 있는 전송 요청을 확인하고 있습니다.";
                list.Visible = detail.Visible = state.Visible = location.Visible = open.Visible = copy.Visible = false;
                compare.Visible = result.Visible = false;
                note.Top = 69;
                MinimumSize = Size.Empty;
                ClientSize = new(640, 178);
                MinimumSize = Size;
            }
            Shown += async (_, _) =>
            {
                List<NewFileRequest.Result> pending;
                try { pending = await Task.Run(() => requests.Pending()); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (!IsDisposed) hint.Text = "전송 요청을 읽지 못했습니다. 폴더 권한을 확인하고 다시 확인하세요.";
                    return;
                }
                if (IsDisposed || !Visible) return;
                if (pending.Count == 0)
                {
                    if (empty) hint.Text = "남아 있는 전송 요청이 없습니다.";
                    return;
                }
                if (empty && !keyReview) hint.Text = "‘전송 상태’에서 남아 있는 요청을 확인하세요.";
                var show = Btn("전송 상태");
                show.SetBounds(title.Right - Px(118), Px(5), Px(118), Px(34));
                show.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                show.Enabled = list.Enabled;
                title.Width -= Px(128);
                Controls.Add(show);
                list.EnabledChanged += (_, _) => show.Enabled = list.Enabled;
                show.Click += (_, _) =>
                {
                    using var dialog = new RequestDialog(requests, pending,
                        owner => RequestSecret(profile, "조회", owner),
                        () => AuthenticationRejected = true,
                        error => HostKeyFailure = error, keyReview || HostKeyFailure != null, !profile.ReadOnly);
                    dialog.ShowDialog(this);
                    if (pending.Count == 0)
                    {
                        show.Visible = false;
                        title.Width += Px(128);
                        if (empty) hint.Text = "남아 있는 전송 요청이 없습니다.";
                        check.Select();
                    }
                    KeyBlocked();
                };
            };
        }
        list.DataSource = items;
        // Native combo rows retain the text formatted before the initial DPI layout.
        Load += (_, _) => { if (DeviceDpi != 96) list.RefreshLabels(); };
        if (!working && retryItem != null)
        {
            Shown += (_, _) =>
            {
                int index = RetryIndex(items, retryItem);
                if (index >= 0) list.SelectedIndex = index;
                else hint.Text = "이전 선택을 찾지 못했습니다. 저장할 파일을 다시 확인하세요.";
                list.Select();
            };
        }
        KeyBlocked();
        FormClosing += (_, e) =>
        {
            if (exporting != null) { StopExport(); e.Cancel = true; }
            else if (!footer.Enabled) { comparing?.Cancel(); e.Cancel = true; }
        };
    }
}
