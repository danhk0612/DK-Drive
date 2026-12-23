namespace DKDrive;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
#if !DK_DEVELOPMENT
        // Older preview shortcuts must never open real profiles or auto-connect.
        if (args.Contains("--preview", StringComparer.OrdinalIgnoreCase)) return;
        if (!BetaRuntime.Ready()) return;
#endif
#if DK_DEVELOPMENT
        bool preview = args.Contains("--preview");
        const string prefix = @"Local\DK-Drive-Next-Development-";
#else
        const bool preview = false;
        const string prefix = @"Local\DK-Drive-Next-";
#endif
        using var mutex = new Mutex(true, prefix + (preview ? "preview" : "app"), out bool first);
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + "Show-" + (preview ? "preview" : "app"));
        if (!first) { activate.Set(); return; }
        try
        {
            using var window = new MainWindow(preview);
            using var timer = new System.Windows.Forms.Timer { Interval = 350 };
            timer.Tick += (_, _) => { if (activate.WaitOne(0)) window.Restore(); };
            timer.Start();
            Application.Run(window);
        }
        catch (Exception e) when (e is IOException or System.Security.Cryptography.CryptographicException
            or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            MessageBox.Show("프로필을 열 수 없습니다. 기존 파일을 보존합니다.", "DK-Drive");
        }
    }
}

sealed partial class MainWindow : Window
{
#if DK_DEVELOPMENT
    internal const string AppTitle = "DK-Drive · 개발판";
#else
    internal static string AppTitle => $"DK-Drive v{typeof(MainWindow).Assembly.GetName().Version!.ToString(3)}";
#endif

    readonly Panel rows = new() { AutoScroll = true, Dock = DockStyle.Fill };
    readonly Panel header = new() { Dock = DockStyle.Top, Height = 33, BackColor = Gray(48) };
    readonly Label empty = Caption("");
    readonly Label count = Caption("");
    readonly Label status = Caption("준비");
    readonly TextBox search = Input("검색…");
    readonly List<Profile> profiles;
    readonly bool preview;
    readonly ProfileStore store;
    readonly HashSet<Guid> online = [];
    object? restoreOnActivation;
    (object Key, Control? Fallback)? waitingForButton;
    readonly Font small = new("Segoe UI", 9.75f);
    readonly Font symbols = new("Segoe Fluent Icons", 12);

    public MainWindow(bool preview, ProfileStore? storage = null)
    {
        store = storage ?? new(ProfileStore.Home);
        this.preview = preview;
        profiles = preview ? Profile.Examples() : store.Load();
        if (preview) online.UnionWith(profiles.Where(p => p.Drive is "Z:" or "Y:" or "W:").Select(p => p.Id));
        Text = AppTitle;
        ClientSize = new(805, 433);
        MinimumSize = new(640, 300);
        var bar = new Panel { Dock = DockStyle.Top, Height = 52, TabIndex = 0 };
        Button Command(int x, int width, string glyph, string label, EventHandler action)
        {
            var b = Btn(label, action, true);
            b.SetBounds(x, 6, width, 40);
            b.Padding = new(23, 0, 0, 0);
            b.Paint += (_, e) => TextRenderer.DrawText(e.Graphics, glyph, symbols,
                new Rectangle(Px(6), 0, Px(20), b.Height), ForeColor, TextFormatFlags.VerticalCenter);
            bar.Controls.Add(b);
            return b;
        }
        Command(7, 136, "\uE710", "드라이브 추가", (_, _) => Edit(null));
        var refresh = Command(151, 106, "\uE72C", "새로 고침", (_, _) => RefreshList());
        refresh.AccessibleDescription = "연결 상태와 폴더 목록을 확인합니다. 전체 캐시의 파일 내용은 유지됩니다.\n" +
            "여러 기기에서 수정한다면 쓰기 캐시와 폴더 정보 유지 0초를 권장합니다.\n파일이 변경되면 새로 고침 후 파일을 다시 여세요.";
        Tips.SetToolTip(refresh, refresh.AccessibleDescription);
        Command(266, 76, "\uE713", "설정", (_, _) => Settings());
        search.AccessibleName = "검색";
        search.BorderStyle = BorderStyle.None;
        search.BackColor = BackColor;
        search.TextChanged += (_, _) =>
        {
            // Only a new search starts at the first match. Status updates keep the current row in view.
            rows.AutoScrollPosition = Point.Empty;
            Render();
        };
        bar.Controls.Add(search);
        bar.Resize += (_, _) => PositionSearch();
        search.Enter += (_, _) => PositionSearch();
        search.Leave += (_, _) => PositionSearch();
        void PositionSearch()
        {
            int width = Px(search.Focused || search.TextLength > 0 ? 196 : 52);
            search.SetBounds(bar.Width - width - Px(12), (bar.Height - search.Height) / 2, width, search.Height);
            bar.Invalidate();
        }
        bar.Paint += (_, e) =>
        {
            TextRenderer.DrawText(e.Graphics, "\uE721", symbols, new Rectangle(search.Left - Px(25), 0, Px(22), bar.Height),
                Gray(165), TextFormatFlags.VerticalCenter);
            e.Graphics.DrawLine(Pens.DimGray, 0, bar.Height - 1, bar.Width, bar.Height - 1);
        };
        var area = new Panel { Dock = DockStyle.Fill, Padding = new(14, 17, 14, 15), TabIndex = 1 };
        empty.Dock = DockStyle.Fill;
        empty.TextAlign = ContentAlignment.MiddleCenter;
        empty.ForeColor = Gray(210);
        area.Controls.Add(rows);
        area.Controls.Add(header);
        area.Controls.Add(empty);
        empty.BringToFront();
        var footer = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 38,
            Padding = new(13, 0, 13, 0),
            BackColor = Gray(32),
            ForeColor = Gray(188),
            Font = small
        };
        status.TextAlign = ContentAlignment.MiddleRight;
        status.Dock = DockStyle.Fill;
        count.Dock = DockStyle.Left;
        count.Width = 205;
        footer.Controls.Add(status);
        footer.Controls.Add(count);
        footer.Paint += (_, e) => e.Graphics.DrawLine(Pens.DimGray, 0, 0, footer.Width, 0);
        Controls.AddRange([area, bar, footer]);
        rows.Resize += (_, _) => Arrange();
        DpiChanged += (_, _) => BeginInvoke(Render);
        Activated += (_, _) =>
        {
            if (restoreOnActivation == null) return;
            var key = restoreOnActivation;
            restoreOnActivation = null;
            RestoreRowFocus(key);
        };
        Shown += (_, _) =>
        {
            PositionSearch();
            Render();
            if (!preview) StartTray();
            if (preview) rows.Controls.Find("X:", true).FirstOrDefault()?.Focus();
        };
    }

    void Arrange()
    {
        int w = rows.ClientSize.Width;
        int spare = rows.ClientSize.Height - rows.AutoScrollMinSize.Height;
        int y = rows.AutoScrollPosition.Y + Math.Clamp(spare, 0, Px(3));
        foreach (Control row in rows.Controls)
        {
            row.SetBounds(0, y, w, Px(51));
            y += Px(55);
        }
        int compact = Math.Clamp(Px(777) - w, 0, Px(175));
        int name = Px(175) - compact / 4;
        int protocol = name + (w - Px(425)) * 39 / 100 + compact / 7;
        int host = protocol + Px(101) - compact / 6;
        foreach (Control line in rows.Controls.Cast<Control>().Append(header))
        {
            int h = line.Height;
            var cells = line.Controls;
            if (cells.Count < 5) continue;
            int drive = line == header ? name - Px(85) : Px(90);
            cells[0].SetBounds(drive, 0, name - drive - Px(5), h);
            cells[1].SetBounds(name, 0, protocol - name - Px(6), h);
            cells[2].SetBounds(protocol, (h - Px(23)) / 2, Px(cells[2].Text == "SFTP" ? 42 : 66), Px(23));
            int width = Px(cells[4].Text switch { "연결" => 55, "재시도 취소" => 110, _ => 90 });
            cells[3].SetBounds(host, 0, Math.Max(1, w - host - Px(59) - Math.Max(width, Px(90))), h);
            if (line == header) cells[4].SetBounds(w - Px(41), 0, Px(41), h);
            else
            {
                cells[4].SetBounds(w - Px(54) - width, (h - Px(32)) / 2, width, Px(32));
                cells[5].SetBounds(w - Px(46), (h - Px(34)) / 2, Px(34), Px(34));
                cells[6].SetBounds(0, 0, Px(82), h);
            }
        }
    }

    void RestoreRowFocus(object key)
    {
        var target = rows.Controls.Cast<Control>().SelectMany(r => r.Controls.Cast<Control>())
            .FirstOrDefault(c => Equals(c.Tag, key));
        if (target?.CanSelect == true) ActiveControl = target;
        else if (target is { Enabled: false }) waitingForButton = (key, ActiveControl);
    }

    sealed record RowState(Profile Profile, bool Online, bool Busy, string Label, string? Notice, int Dpi);

    internal static bool BlockAction(bool busy, bool online, bool reading, bool disconnectQueued) =>
        disconnectQueued || (busy && !(online && reading));

    void Render()
    {
        if (header.Controls.Count == 0)
        {
            header.ForeColor = Gray(187);
            header.Font = small;
            foreach (string title in new[] { "드라이브", "이름", "프로토콜", "서버 주소", "동작" })
                header.Controls.Add(Caption(title));
        }
        int offset = -rows.AutoScrollPosition.Y;
        // The active row can change its caption while this window is in the background.
        // Don't interrupt a user who moved to another control while the action was disabled.
        var focused = waitingForButton is { } pending && pending.Fallback == ActiveControl
            ? pending.Key : ActiveControl is Button button && rows.Contains(button) ? button.Tag : null;
        waitingForButton = null;
        if (focused != null && !ContainsFocus)
        {
            restoreOnActivation = focused;
            ActiveControl = null;
            focused = null;
        }
        rows.SuspendLayout();
        // A status change on one drive should not recreate unrelated buttons and their handles.
        var previous = rows.Controls.Cast<Control>().ToDictionary(row => ((RowState)row.Tag!).Profile.Id);
        void RemoveRow(Control old)
        {
            foreach (Control cell in old.Controls) Tips.SetToolTip(cell, null);
            old.Dispose();
        }
        int index = 0;
        foreach (var p in profiles.Where(p => p.Matches(search.Text)))
        {
            bool on = online.Contains(p.Id);
            bool unconfirmed = !on && mounts.ContainsKey(p.Id);
            var label = on || unconfirmed ? "연결 끊기" : ActionText(p);
            bool writeConnection = p.WritesOnConnect && label is "연결" or "다시 연결";
            if (writeConnection) label = "쓰기 연결";
            bool queued = disconnectAfterRead.Contains(p.Id);
            bool blocked = BlockAction(busy.Contains(p.Id), on,
                mounts.TryGetValue(p.Id, out var active) && !active.Polling.IsCompleted, queued);
            var display = new RowState(p, on, blocked, label, queued ? "해제 중" : notices.GetValueOrDefault(p.Id), DeviceDpi);
            if (previous.Remove(p.Id, out var old))
            {
                if (display.Equals(old.Tag))
                {
                    old.TabIndex = index++;
                    continue;
                }
                RemoveRow(old);
            }
            var row = new Panel
            {
                BackColor = Gray(45), TabIndex = index++, Tag = display,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom
            };
            var badge = Caption(p.Protocol);
            badge.Font = small;
            badge.BackColor = Gray(57);
            badge.TextAlign = ContentAlignment.MiddleCenter;
            var action = Btn(label, (_, _) => Toggle(p, explorerWrites: writeConnection));
            if (display.Busy)
            {
                action.Text = display.Notice switch
                {
                    "해제 중" => "해제 중",
                    "연결 중" => "연결 중",
                    _ => "확인 중"
                };
                action.Enabled = false;
            }
            if (display.Notice != null) Tips.SetToolTip(action, display.Notice);
            action.Name = p.Drive;
            action.Tag = (p.Id, "action");
            action.AccessibleName = p.Drive + " " + action.Text;
            var gear = Btn("\uE713", (_, _) => Edit(p), true);
            gear.Font = symbols;
            gear.Tag = (p.Id, "settings");
            gear.AccessibleName = p.Drive + " 설정";
            if (!preview && mounts.ContainsKey(p.Id))
            {
                gear.Enabled = false;
                gear.AccessibleDescription = "연결을 해제한 후 설정을 변경하세요.";
            }
            if (!display.Busy && mounts.TryGetValue(p.Id, out var session) && session.CanCancelWrites)
            {
                const string hint = "우클릭 또는 Shift+F10으로 이번 연결의 서버 반영을 중지합니다.";
                var stop = new ContextMenuStrip();
                stop.Items.Add("자동 전송 중지 및 대기 작업 취소…", null, (_, _) =>
                    BeginInvoke(() => StopExplorerWrites(p, session)));
                action.ContextMenuStrip = stop;
                action.Disposed += (_, _) => stop.Dispose();
                action.AccessibleDescription = hint;
                Tips.SetToolTip(action, display.Notice + "\n" + hint);
            }
            if (!display.Busy && CanManageServer(p))
            {
                var menu = new ContextMenuStrip();
                if (!p.ReadOnly && !KeyPending(p))
                {
                    if (p.WritesOnConnect)
                        menu.Items.Add("이번 연결만 PC 편집", null, (_, _) =>
                            BeginInvoke(() => { if (CanManageServer(p) && !KeyPending(p)) Toggle(p); }));
                    else
                        menu.Items.Add("탐색기 서버 반영으로 연결…", null, (_, _) =>
                            BeginInvoke(() => ConnectExplorer(p)));
                    menu.Items.Add("서버에 새 폴더 만들기", null, (_, _) =>
                        BeginInvoke(() => ManageServer(p, folder: true)));
                }
                menu.Items.Add(p.ReadOnly || KeyPending(p) ? "파일 작업 기록 및 사본 저장…" : "파일 이름 변경·이동·삭제 및 복원…", null, (_, _) =>
                    BeginInvoke(() => ManageServer(p, folder: false)));
                menu.Opening += (_, e) => e.Cancel = busy.Contains(p.Id) || !CanManageServer(p);
                gear.ContextMenuStrip = menu;
                gear.Disposed += (_, _) => menu.Dispose();
                gear.AccessibleDescription = "서버 파일 관리 및 작업 기록 · 우클릭 또는 Shift+F10";
                Tips.SetToolTip(gear, gear.AccessibleDescription);
            }
            var state = new Panel
            {
                AccessibleName = p.Drive + (on ? " 연결됨" : unconfirmed ? " 서버 연결 미확인" : " 연결 안 됨"),
                AccessibleRole = AccessibleRole.StaticText
            };
            if (unconfirmed)
            {
                state.AccessibleDescription = display.Notice ?? "새로 고침으로 서버 연결을 확인하세요.";
                Tips.SetToolTip(state, state.AccessibleDescription);
            }
            state.Paint += (_, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.ScaleTransform(DeviceDpi / 96f, DeviceDpi / 96f);
                using var dot = new SolidBrush(on ? Color.FromArgb(57, 193, 97) : unconfirmed ? Color.SandyBrown : Gray(153));
                g.FillEllipse(dot, 17, 19, 13, 13);
                g.TranslateTransform(49, 13);
                g.ScaleTransform(.78f, .78f);
                DrawDrive(g, on);
            };
            row.Controls.AddRange([Caption(p.Drive), Caption(p.Name), badge, Caption(p.Host), action, gear, state]);
            if (on && !preview)
            {
                foreach (Control c in row.Controls.Cast<Control>().Where(c => c is not Button).Append(row))
                    c.DoubleClick += (_, _) =>
                    {
                        if (online.Contains(p.Id)) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                            "explorer.exe")
                        { ArgumentList = { p.Drive + @"\" }, UseShellExecute = false });
                    };
            }
            Tips.SetToolTip(row.Controls[1], p.Name);
            Tips.SetToolTip(row.Controls[3], p.Host);
            rows.Controls.Add(row);
        }
        foreach (var old in previous.Values) RemoveRow(old);
        foreach (var row in rows.Controls.Cast<Control>().OrderBy(row => row.TabIndex))
            if (rows.Controls[row.TabIndex] != row) rows.Controls.SetChildIndex(row, row.TabIndex);
        // Only the gaps between rows need space. Drop the top inset when the last row just fits.
        int rowCount = rows.Controls.Count;
        rows.AutoScrollMinSize = new(0, rowCount == 0 ? 0 : (rowCount - 1) * Px(55) + Px(51));
        empty.Text = profiles.Count == 0 ? "‘드라이브 추가’를 눌러 첫 드라이브를 연결하세요." : "일치하는 드라이브가 없습니다. 검색어를 확인하세요.";
        empty.Visible = rows.Controls.Count == 0;
        rows.Visible = !empty.Visible;
        rows.ResumeLayout();
        rows.AutoScrollPosition = new Point(0, offset);
        if (focused != null) RestoreRowFocus(focused);
        Arrange();
        count.Text = $"전체 {profiles.Count}개 · 연결됨 {online.Count}개";
    }

    bool KeyPending(Profile p) => pendingHostKeys.Contains(p.Id) || ActionText(p) == "지문 확인";

    bool CanManageServer(Profile p) =>
        !preview && !quitting && !IsDisposed && p.Protocol == "SFTP" &&
        profiles.Contains(p) && !online.Contains(p.Id) && !mounts.ContainsKey(p.Id) &&
        !retryAt.ContainsKey(p.Id);

    void StopExplorerWrites(Profile p, Mount session)
    {
        bool Current() => !quitting && mounts.GetValueOrDefault(p.Id) == session &&
            !BlockAction(busy.Contains(p.Id), online.Contains(p.Id), !session.Polling.IsCompleted,
                disconnectAfterRead.Contains(p.Id)) && session.CanCancelWrites;
        if (!Current()) return;
        string message = $"{p.Drive}  이번 연결에서 자동 전송을 중지할까요?\n\n" +
            "대기 중인 서버 작업을 취소하고 이후 편집은 PC에만 저장합니다. " +
            "이미 실행 중인 작업은 서버에 반영될 수 있습니다. 연결 해제 후 복구 확인과 파일 작업 기록을 확인하세요.";
        if (MessageBox.Show(this, message, "DK-Drive · 자동 전송 중지", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes || !Current()) return;
        session.CancelWrites();
        Notice(p, session.EditStatus);
        Render();
    }

    void ConnectExplorer(Profile p)
    {
        bool Available() => Enabled && Visible && !busy.Contains(p.Id) && !p.ReadOnly &&
            CanManageServer(p) && !KeyPending(p);
        if (!Available()) return;
        string message = $"{p.Drive}  {p.Host}  {p.Folder}\n\n" +
            "이번 연결에서 이 드라이브를 사용하는 모든 프로그램의 파일 작업을 서버에 반영할까요?\n\n" +
            "파일을 닫으면 백그라운드에서 새 파일을 전송하거나 조건이 맞는 기존 파일을 교체합니다. " +
            "서버 파일의 이름 변경과 이동도 반영하며, 삭제한 파일은 같은 폴더에 다른 이름으로 보관합니다.\n\n" +
            "다른 사람이 동시에 수정하지 않는 폴더에서 사용하세요. PC 저장 후에도 전송 상태를 확인하세요. " +
            "충돌이나 실패가 있으면 연결을 해제하고 복구 확인 또는 파일 작업 기록을 확인하세요.\n\n" +
            "‘연결 끊기’ 버튼 우클릭으로 자동 전송을 중지할 수 있습니다. 다시 연결할 때는 이 옵션이 해제됩니다.";
        if (MessageBox.Show(this, message, "DK-Drive · 탐색기 서버 반영", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes && Available())
            Toggle(p, explorerWrites: true);
    }

    void ManageServer(Profile p, bool folder)
    {
        if (!Enabled || !Visible || (folder && (p.ReadOnly || KeyPending(p))) || !CanManageServer(p) || !busy.Add(p.Id)) return;
        try
        {
            var plan = MountPlan.Default with { Root = store.Root, KnownHosts = ServerIdentity.TrustFile(store.Root, p) };
            string? GetSecret(Form owner) => rejectedCredentials.Contains(p.Id) || p.Secret.Length == 0
                ? Prompt(p, owner, folder ? "만들기" : "파일 관리") : p.Secret;
            MountPlan.ReadHostKeyFailure? failure;
            bool rejected;
            if (folder)
            {
                using var dialog = new CreateFolderDialog(plan, p, GetSecret);
                dialog.ShowDialog(this);
                failure = dialog.HostKeyFailure;
                rejected = dialog.AuthenticationRejected;
            }
            else
            {
                using var dialog = new FileActionDialog(plan, p, GetSecret, KeyPending(p));
                dialog.ShowDialog(this);
                failure = dialog.HostKeyFailure;
                rejected = dialog.AuthenticationRejected;
            }
            if (failure != null)
            {
                pendingHostKeys.Add(p.Id);
                Notice(p, failure.Message);
            }
            else if (rejected)
            {
                rejectedCredentials.Add(p.Id);
                Notice(p, "인증 대기");
            }
        }
        finally
        {
            busy.Remove(p.Id);
            if (!IsDisposed && !quitting) Render();
        }
    }

    async void Edit(Profile? p)
    {
        if (quitting) return;
        if (p != null && (busy.Contains(p.Id) || mounts.ContainsKey(p.Id)))
        {
            MessageBox.Show(this, "연결을 해제한 후 설정을 변경하세요.", Text);
            return;
        }
        var editPlan = preview || p == null ? null : MountPlan.Default with { Root = store.Root };
        using var dialog = new Editor(p, profiles, editPlan: editPlan);
        // ShowDialog pumps the monitor timer. Keep the original deadline until
        // the profile change commits, without starting a connection mid-edit.
        bool deferred = p != null && retryAt.ContainsKey(p.Id) && busy.Add(p.Id);
        try
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
        }
        finally
        {
            if (deferred)
            {
                busy.Remove(p!.Id);
                Render();
            }
        }
        var saved = dialog.Result;
        if (!preview && !dialog.Remove && saved.Secret != "" && saved.Obscured == "")
        {
            busy.Add(saved.Id);
            Enabled = false;
            try { saved = await MountPlan.Default.Remember(saved); }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
            {
                MessageBox.Show(this, "인증 정보 처리에 실패했습니다. Next 폴더의 rclone.exe를 확인하세요.", Text);
                return;
            }
            finally { Enabled = true; busy.Remove(saved.Id); }
        }
        var next = profiles.ToList();
        if (p == null) next.Add(saved);
        else if (dialog.Remove) next.Remove(p);
        else next[next.IndexOf(p)] = saved;
        try { if (!preview) store.Save(next); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            MessageBox.Show(this, "프로필을 저장할 수 없습니다. 저장 위치와 권한을 확인하세요.", Text);
            return;
        }
        profiles.Clear();
        profiles.AddRange(next);
        if (p != null)
        {
            notices.Remove(p.Id);
            retryAt.Remove(p.Id);
            retryCount.Remove(p.Id);
            review.Remove(p.Id);
            if (dialog.Remove || !p.SameLogin(saved)) rejectedCredentials.Remove(p.Id);
            if (dialog.Remove || saved.Protocol != "SFTP" ||
                !ServerIdentity.Address(p).Equals(ServerIdentity.Address(saved), StringComparison.OrdinalIgnoreCase))
                pendingHostKeys.Remove(p.Id);
            if (pendingHostKeys.Contains(p.Id)) Notice(saved, "서버 지문 확인 필요");
            else if (rejectedCredentials.Contains(p.Id)) Notice(saved, "인증 대기");
            else ShowNotices();
        }
        if (dialog.Remove) online.Remove(dialog.Result.Id);
        Render();
        if (dialog.Connect) Toggle(saved, dialog.Secret, explorerWrites: saved.WritesOnConnect);
        else if (!preview && !dialog.Remove) CheckLocalRecovery(saved);
    }
}
