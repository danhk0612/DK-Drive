namespace DKDrive;

sealed class Editor : Window
{
    public Profile Result { get; private set; }
    public bool Remove { get; private set; }
    public bool Connect { get; private set; }
    public string Secret => password.Text;
    public bool Remember => remember.Checked;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<string, string, bool> ConfirmPreset { get; init; }
    readonly TextBox password = Input();
    readonly CheckBox remember = Check("저장", false);
    readonly Panel body = new() { Dock = DockStyle.Fill, AutoScroll = false, Padding = new(18, 10, 18, 6) };

    static CheckBox Check(string text, bool value) => new() { Text = text, Checked = value, AutoSize = true };
    static ComboBox Choices(string value, params string[] items)
    {
        var c = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            BackColor = Gray(56),
            ForeColor = Color.White
        };
        c.Items.AddRange(items);
        c.SelectedItem = value;
        if (c.SelectedIndex < 0 && items.Length > 0) c.SelectedIndex = 0;
        return c;
    }

    static void OnChoice(ComboBox box, Action apply)
    {
        // Arrow keys in an open list only preview the selection. In particular,
        // don't clear passwords or prompt to replace custom settings while browsing.
        int current = box.SelectedIndex;
        bool browsing = false, committed = false;
        void Changed()
        {
            if (browsing || current == box.SelectedIndex) return;
            current = box.SelectedIndex;
            apply();
        }
        box.DropDown += (_, _) => { browsing = true; committed = false; };
        box.SelectionChangeCommitted += (_, _) => committed = true;
        box.DropDownClosed += (_, _) =>
        {
            if (!committed) box.SelectedIndex = current;
            browsing = false;
            Changed();
        };
        box.SelectedIndexChanged += (_, _) => Changed();
    }

    internal static bool NoKeyPassword(string path)
    {
        try
        {
            using var file = File.OpenText(path);
            // Only inspect the envelope. rclone still parses the key and verifies the host.
            Span<char> prefix = stackalloc char[256];
            int count = file.ReadBlock(prefix);
            using var header = new StringReader(new string(prefix[..count]));
            return KeyIssue(header, out var plain) == null && plain;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static string? KeyIssue(TextReader file, out bool unencrypted)
    {
        unencrypted = false;
        string first = file.ReadLine() ?? "";
        if (first.StartsWith("PuTTY-User-Key-File", StringComparison.Ordinal))
            return "PPK 대신 호환되는 PEM 키를 선택하세요.";
        if (first == "-----BEGIN ENCRYPTED PRIVATE KEY-----")
            return "암호화된 PKCS#8 대신 기존 PEM 형식의 키를 선택하세요.";
        if (first is "-----BEGIN RSA PRIVATE KEY-----" or "-----BEGIN EC PRIVATE KEY-----" or "-----BEGIN PRIVATE KEY-----")
        {
            // Encrypted traditional PEM begins with Proc-Type, not a DER sequence.
            Span<byte> der = stackalloc byte[24];
            var line = file.ReadLine();
            unencrypted = line is { Length: >= 32 } &&
                Convert.TryFromBase64Chars(line.AsSpan(0, 32), der, out int length) && length == der.Length && der[0] == 0x30;
            return null;
        }
        if (first != "-----BEGIN OPENSSH PRIVATE KEY-----") return null;

        // OpenSSH PROTOCOL.key starts with a magic string and a length-prefixed cipher name.
        Span<char> encoded = stackalloc char[32];
        Span<byte> header = stackalloc byte[24];
        for (int i = 0; i < encoded.Length;)
        {
            int c = file.Read();
            if (c == -1) return "OpenSSH 개인키 파일을 확인하세요.";
            if (!char.IsWhiteSpace((char)c)) encoded[i++] = (char)c;
        }
        if (!Convert.TryFromBase64Chars(encoded, header, out int count) || count != header.Length ||
            !header.StartsWith("openssh-key-v1\0"u8)) return "OpenSSH 개인키 파일을 확인하세요.";
        if (!header[15..].StartsWith("\0\0\0\u0004none"u8))
            return "암호화된 OpenSSH 키 대신 호환되는 PEM 키를 선택하세요.";
        unencrypted = true;
        return null;
    }

    TableLayoutPanel Line(string label, params (Control field, int width)[] fields)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = fields.Length + 1,
            RowCount = 1,
            Height = 39,
            TabIndex = body.Controls.Count
        };
        row.ColumnStyles.Add(new(SizeType.Absolute, 114));
        var title = Caption(label);
        title.ForeColor = Gray(202);
        title.Dock = DockStyle.Fill;
        row.Controls.Add(title, 0, 0);
        int i = 1;
        foreach (var (field, width) in fields)
        {
            row.ColumnStyles.Add(width > 0 ? new(SizeType.Absolute, width) : new(SizeType.Percent, 100));
            if (field is Label) field.Dock = DockStyle.Fill;
            else field.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            field.Margin = new(0, 0, 8, 0);
            field.AccessibleName ??= field is CheckBox or Button ? field.Text : label;
            field.TabIndex = i;
            row.Controls.Add(field, i++, 0);
        }
        body.Controls.Add(row);
        row.BringToFront();
        return row;
    }

    public Editor(Profile? existing, List<Profile> profiles, Size? logicalWorkArea = null, MountPlan? editPlan = null)
    {
        var p = Result = existing ?? new();
        bool repair = p.Protocol is not ("SFTP" or "WebDAV");
        bool invalidPort = p.Port is < 1 or > 65535;
        if (repair || invalidPort)
        {
            // Keep Result intact until save. Never carry credentials to a guessed endpoint.
            p = p with { Secret = "", Obscured = "", Key = "", Auto = false, Https = repair || p.Https };
        }
        Text = existing == null ? "드라이브 추가" : "드라이브 편집";
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = MinimizeBox = false;
        MinimumSize = new(628, 365);
        ClientSize = new(662, 435);
        Font = new("Segoe UI", 10.5f);
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 60,
            FlowDirection = FlowDirection.RightToLeft,
            BackColor = Gray(32),
            Padding = new(12, 12, 12, 0),
            TabIndex = 1
        };
        Controls.AddRange([body, footer]);
        var protocol = Choices(p.Protocol, "SFTP", "WebDAV");
        if (repair) protocol.SelectedIndex = -1;
        var method = Choices(p.Key == "" ? "비밀번호" : "개인키 파일", "비밀번호", "개인키 파일");
        method.AccessibleName = "인증 방식";
        var scheme = Choices(p.Https ? "HTTPS" : "HTTP", "HTTPS", "HTTP");
        scheme.AccessibleName = "전송 방식";
        protocol.AccessibleName = "프로토콜";
        static Panel ChoiceCell(params ComboBox[] choices)
        {
            // Only one choice is visible. Measuring both during DPI scaling doubles the row height.
            var cell = new Panel { Height = choices[0].PreferredHeight };
            choices[0].SizeChanged += (_, _) => cell.Height = choices[0].Height;
            foreach (var choice in choices)
            {
                choice.Dock = DockStyle.Top;
                choice.Margin = Padding.Empty;
                cell.Controls.Add(choice);
            }
            return cell;
        }
        Line("프로토콜", (ChoiceCell(protocol), 160), (ChoiceCell(method, scheme), 0));
        var available = Enumerable.Range('A', 26).Reverse().Select(c => (char)c + ":")
            .Except(Environment.GetLogicalDrives().Select(d => d[..2]), StringComparer.OrdinalIgnoreCase)
            .Except(profiles.Where(x => x.Id != p.Id).Select(x => x.Drive), StringComparer.OrdinalIgnoreCase).ToList();
        var letter = ProfileStore.ValidDrive(p.Drive) ? p.Drive.ToUpperInvariant() : "";
        if (existing != null && letter != "" && !available.Contains(letter)) available.Insert(0, letter);
        var drive = Choices(letter, available.ToArray());
        if (existing != null && letter == "") drive.SelectedIndex = -1;
        var name = Input("이름");
        name.Text = p.Name;
        name.AccessibleName = "이름";
        drive.AccessibleName = "드라이브";
        Line("드라이브", (ChoiceCell(drive), 86), (name, 0));
        var usage = Choices("일반 NAS", "일반 NAS", "개발 작업", "외부망", "사용자 지정");
        var summary = Caption("");
        summary.ForeColor = Gray(210);
        Line("추천 설정", (usage, 163), (summary, 0));
        var auto = Check("프로그램 시작 시 자동 연결", p.Auto);
        const int readOnlyAccess = 0, writeAccess = 1;
        var access = Choices("읽기·쓰기", "읽기 전용", "읽기·쓰기");
        // An older PC-only or manual profile has no equivalent in the two choices.
        // Keep its stored flags until the user explicitly selects a replacement.
        bool legacy = existing != null && !invalidPort && !p.LocalReadOnly && !p.WritesOnConnect;
        if (existing != null)
            access.SelectedIndex = legacy ? -1 : !invalidPort && p.WritesOnConnect ? writeAccess : readOnlyAccess;
        bool KeepLegacy() => legacy && access.SelectedIndex < 0 && Sftp();
        bool Writes() => Sftp() && access.SelectedIndex == writeAccess;
        string legacyLabel = p.ReadOnly ? "기존 PC 편집 유지" : "기존 수동 전송 유지";
        access.AccessibleName = "SFTP 파일 작업";
        const string sendHint = "연결 해제 후 복구 확인에서 파일 전송 또는 조건부 교체를 선택합니다. 설정 버튼 우클릭 또는 Shift+F10으로 폴더 생성과 파일 이동·삭제·복원 메뉴를 엽니다.";
        var read = Caption("");
        void ShowStartupState()
        {
            bool waiting = auto.Checked && (!remember.Checked || password.TextLength == 0);
            if (Sftp())
            {
                bool checkKey = waiting && Key() && password.TextLength == 0;
                string details = access.SelectedIndex switch
                {
                    -1 when KeepLegacy() => p.ReadOnly ? "편집본은 PC에만 남습니다. 연결을 끊은 뒤 복구 확인에서 별도 저장하세요." : sendHint,
                    writeAccess => "직접 쓰기 연결을 선택하면 파일을 닫은 뒤 서버에 반영합니다. 자동 연결과 복구 재개 시에는 자동 전송하지 않습니다.",
                    _ => "파일을 열고 복사할 수 있습니다. 드라이브에서 직접 수정할 수 없습니다."
                };
                read.Text = checkKey ? "키 암호 필요 시 대기" :
                    waiting ? "시작 시 인증 대기" : Writes() ? "자동 연결은 PC 편집만" : KeepLegacy() ? legacyLabel : "읽기 전용";
                read.ForeColor = access.SelectedIndex == readOnlyAccess && !waiting ? Gray(211) : Color.SandyBrown;
                access.AccessibleDescription = details;
                Tips.SetToolTip(access, details);
                Tips.SetToolTip(read, (checkKey ? "암호 없는 개인키는 자동 연결합니다.\n" : "") +
                    details);
                return;
            }
            if (waiting && Key() && password.TextLength == 0)
            {
                read.ForeColor = Gray(211);
                read.Text = "읽기 전용 · 암호 필요 시 대기";
                Tips.SetToolTip(read, "암호 없는 개인키는 자동 연결합니다. 키 암호가 필요하면 입력을 기다립니다.");
                return;
            }
            read.ForeColor = waiting ? Color.SandyBrown : Gray(211);
            read.Text = waiting ? "읽기 전용 · 시작 시 인증 대기" : "읽기 전용";
            Tips.SetToolTip(read, waiting ? "인증 정보를 저장하지 않으면 시작 후 직접 연결해야 합니다." : null);
        }
        auto.CheckedChanged += (_, _) => ShowStartupState();
        remember.CheckedChanged += (_, _) => ShowStartupState();
        password.TextChanged += (_, _) => ShowStartupState();
        Line("", (auto, 251), (read, 0));
        var host = Input("서버 주소");
        host.Text = p.Host;
        var port = Input(invalidPort ? "필수" : "");
        port.Text = invalidPort ? "" : p.Port.ToString();
        port.AccessibleName = "포트";
        Line("주소", (host, 0), (Caption("포트"), 48), (port, 90));
        var folder = Input();
        folder.Text = p.Folder;
        Line("원격 경로", (folder, 0));
        var user = Input();
        user.Text = p.User;
        Line("계정", (user, 0));
        var key = Input();
        key.Text = p.Key;
        var browse = Btn("찾아보기", (_, _) =>
        {
            using var picker = new OpenFileDialog();
            if (picker.ShowDialog(this) == DialogResult.OK) key.Text = picker.FileName;
        });
        browse.Height = 31;
        var keyRow = Line("개인키 파일", (key, 0), (browse, 98));
        password.UseSystemPasswordChar = true;
        password.Text = p.Secret;
        remember.Checked = p.Secret.Length > 0;
        ShowStartupState();
        var passRow = Line("비밀번호", (password, 0), (remember, 76));
        // A newly typed secret belongs to the same endpoint as a saved one.
        foreach (var field in new Control[] { host, user, port, key })
            field.TextChanged += (_, _) => password.Clear();
        var hint = Caption("");
        hint.ForeColor = Gray(178);
        var hintRow = Line("파일 작업", (access, 192), (hint, 0));
        var expand = Btn("▸ 고급 옵션", null, true);
        expand.Height = 34;
        expand.TextAlign = ContentAlignment.MiddleLeft;
        expand.ForeColor = Blue;
        var timing = Caption("");
        timing.ForeColor = Gray(205);
        Line("", (expand, 146), (timing, 0));
        int basic = body.Controls.Count;
        var mode = Choices(p.Network ? "네트워크" : "로컬", "네트워크", "로컬");
        string basis = p.Usage is "개발 작업" or "외부망" ? p.Usage : "일반 NAS";
        var original = Performance.From(Performance.UpgradeOverlayPreset(p));
        Performance Recommended(string usageName) =>
            Performance.Recommended(protocol.Text, usageName, Writes() || KeepLegacy());
        var options = original.Repair(Performance.For(p.Protocol, basis));
        bool repairOptions = options != original;
        var cache = Choices(Performance.CacheName(options.Cache), "전체 캐시", "쓰기 캐시");
        cache.AccessibleName = "캐시 모드";
        Tips.SetToolTip(cache, "전체 캐시는 다른 기기에서 파일을 변경하면 이전 내용과 새 내용이 섞일 수 있습니다.\n쓰기 캐시는 서버 파일 변경 시 새로 고침 후 다시 여세요.\n두 모드 모두 읽기 전용 연결을 유지합니다.");
        var modeRow = Line("드라이브 형식", (mode, 0), (Caption("캐시 모드"), 92), (cache, 154));
        NumericUpDown Number(int n, int min = 0) => new()
        {
            Minimum = min,
            Maximum = Performance.Maximum,
            Value = n,
            BackColor = Gray(54),
            ForeColor = Color.White
        };
        var size = Number(options.SizeGB, 1);
        var age = Number(options.Hours, 1);
        var wait = Number(options.WriteBack);
        var dir = Number(options.DirTime);
        bool customDir = existing != null && options.DirTime != Recommended(basis).DirTime;
        bool customRequests = existing != null && options.SftpRequests != Recommended(basis).SftpRequests;
        var buffer = Number(options.BufferMB);
        var transfers = Number(options.Transfers);
        var limit = Number(options.Bandwidth);
        var timeout = Number(options.Timeout);
        TableLayoutPanel Pair(string a, NumericUpDown x, string b, NumericUpDown y)
        {
            y.AccessibleName = b;
            return Line(a, (x, 0), (Caption(b), 164), (y, 119));
        }
        var sizeRow = Pair("캐시 (GiB)", size, "보존 시간 (시간)", age);
        var folderRow = Pair("서버 반영 (초)", wait, "폴더 정보 유지 (초)", dir);
        // Preserve the value for profile round trips and preset confirmation.
        // Neither local editing nor a read-only connection schedules uploads.
        wait.Visible = false;
        var scope = folderRow.Controls[0];
        scope.ForeColor = Gray(213);
        folderRow.SetColumnSpan(scope, 2);
        Pair("버퍼 (MiB)", buffer, "동시 전송 (개)", transfers);
        Pair("대역폭 (MiB/s)", limit, "연결 제한 (초)", timeout);
        var restore = Btn("추천값 복원");
        restore.Height = 31;
        var requests = Number(options.SftpRequests);
        requests.AccessibleName = "파일당 요청 (개)";
        var note = Caption("");
        note.Font = new Font("Segoe UI", 9.75f);
        note.ForeColor = Gray(185);
        var requestRow = Line("파일당 요청", (requests, 82), (note, 0), (restore, 128));
        var verifiedSize = Number(p.VerifiedGB is >= 1 and <= Performance.Maximum ? p.VerifiedGB : 10, 1);
        var verifiedDays = Number(p.VerifiedDays is >= 1 and <= Performance.Maximum ? p.VerifiedDays : 30, 1);
        var verifiedRow = Pair("중복본 (GiB)", verifiedSize, "중복본 보존 (일)", verifiedDays);
        const string verifiedTip = "탐색기 서버 반영으로 새로 전송을 완료한 PC 중복 사본에만 적용됩니다.\n" +
            "용량이나 보존 기간을 넘으면 내용이 같은 보호 사본을 확인한 뒤 자동 정리합니다.\n" +
            "기존 보관본과 미확인·복구용 사본은 유지합니다. 전체 디스크 사용량은 한도를 넘을 수 있습니다.";
        foreach (Control field in verifiedRow.Controls)
        {
            field.AccessibleDescription = verifiedTip;
            Tips.SetToolTip(field, verifiedTip);
        }
        var advanced = new Panel { Dock = DockStyle.Fill, AutoScroll = true, TabIndex = basic, Name = "Advanced" };
        var details = body.Controls.Cast<Control>().Where(r => r.TabIndex >= basic).ToArray();
        foreach (var line in details)
        {
            advanced.Controls.Add(line);
            line.Enter += (_, _) => advanced.ScrollControlIntoView(line);
        }
        body.Controls.Add(advanced);
        advanced.BringToFront();
        bool expanded = false, custom = repair || p.Port != (p.Protocol == "SFTP" ? 22 : p.Https ? 443 : 80);
        var values = new[] { size, age, wait, dir, buffer, transfers, limit, timeout, requests };
        bool applying = false;

        ConfirmPreset = (title, message) => MessageBox.Show(this, message, title, MessageBoxButtons.OKCancel,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.OK;
        string previousProtocol = p.Protocol;
        Performance Current() => new(mode.SelectedIndex == 0, cache.SelectedIndex == 0 ? "full" : "writes",
            (int)size.Value, (int)age.Value, (int)wait.Value, (int)dir.Value, (int)buffer.Value,
            (int)transfers.Value, (int)limit.Value, (int)timeout.Value, (int)requests.Value);
        void Describe()
        {
            applying = true;
            if (repair)
            {
                summary.Text = "프로토콜을 선택한 뒤 인증 정보를 다시 입력하세요.";
                summary.ForeColor = Color.SandyBrown;
                restore.Visible = false;
                applying = false;
                return;
            }
            bool pc = Writes() || KeepLegacy();
            const string readOnly = "읽기 전용 연결에만 적용됩니다.";
            string mark = pc ? "※ " : "";
            modeRow.Controls[0].Text = mark + "드라이브 형식";
            // PC edits keep their own copies. Recovery reads bypass the file cache.
            // Retain the stored fields for protocol switches and preset confirmation.
            cache.Visible = age.Visible = !pc;
            modeRow.SetColumnSpan(modeRow.Controls[2], pc ? 2 : 1);
            sizeRow.SetColumnSpan(sizeRow.Controls[2], pc ? 2 : 1);
            modeRow.Controls[2].Text = pc ? "복구 시 서버에서 다시 읽기" : "캐시 모드";
            sizeRow.Controls[2].Text = pc ? "미전송 파일은 PC에 보존" : "보존 시간 (시간)";
            scope.Text = !pc ? "서버 전송 안 함" : Writes() ? "쓰기 연결에서 자동 전송" : "기본 연결은 자동 전송 안 함";
            mode.AccessibleDescription = pc ? readOnly : null;
            Tips.SetToolTip(mode, mode.AccessibleDescription);
            cache.AccessibleDescription =
                "전체 캐시는 서버 변경 시 이전 내용과 새 내용이 섞일 수 있습니다.\n쓰기 캐시는 서버 파일 변경 시 새로 고침 후 다시 여세요.\n두 모드 모두 읽기 전용입니다.";
            Tips.SetToolTip(cache, cache.AccessibleDescription);
            var recommended = Recommended(basis);
            var defaults = recommended.Display();
            for (int i = 0; i < values.Length; i++)
            {
                string tip = $"{basis} 추천값 · {defaults[i + 2]}";
                if (pc && values[i] == size) tip += "\nPC 편집 시 읽기 사본, 임시 사본과 이전 버전의 합계입니다.\n미전송 편집본은 제외합니다.";
                if (values[i] == requests) tip += "\n한 파일에 동시에 보내는 SFTP 요청 수입니다. 0은 rclone 기본값입니다.";
                if (pc && values[i] == dir) tip += "\n열린 폴더의 변경을 확인하는 간격입니다.\n새로 고침 후 다시 열면 서버 파일을 다시 읽습니다. PC 편집본은 유지됩니다.";
                else
                if (values[i] == dir) tip += "\n오래 유지하면 같은 폴더를 다시 열 때 빠릅니다." +
                    "\n다른 기기의 변경이 늦게 보이면 새로 고침을 누르세요." +
                    "\n파일 내용은 갱신하지 않습니다.";
                values[i].AccessibleDescription = tip;
                Tips.SetToolTip(values[i], tip);
            }
            bool manual = Current() != recommended;
            usage.SelectedItem = manual ? "사용자 지정" : basis;
            bool full = cache.SelectedIndex == 0;
            bool stale = full || dir.Value > 0;
            stale &= !pc && (manual || !Sftp() || basis != "일반 NAS");
            summary.ForeColor = stale ? Color.SandyBrown : Gray(210);
            summary.Text = full ? "변경 전후 내용이 섞일 수 있습니다."
                : stale ? "변경 시 새로 고침 후 다시 여세요."
                : manual ? "고급 옵션에서 변경한 값을 사용합니다."
                : basis switch
                {
                    "외부망" => $"느린 연결용 · 연결 제한 {recommended.Timeout}초",
                    "개발 작업" => $"소스 파일용 · 버퍼 {recommended.BufferMB} MiB",
                    _ => Sftp() ? $"탐색 우선 · 파일당 요청 {recommended.SftpRequests}개"
                        : $"일반 파일용 · 버퍼 {recommended.BufferMB} MiB"
                };
            if (pc)
                summary.Text = manual ? "고급 옵션에서 변경한 값을 사용합니다." : basis switch
                {
                    "개발 작업" => "폴더 변경을 더 자주 확인합니다.",
                    "외부망" => "연결을 더 오래 기다립니다.",
                    _ => "폴더 탐색과 반복 읽기에 적합합니다."
                };
            if (repairOptions)
            {
                summary.Text = "잘못된 고급 옵션을 저장 전에 확인하세요.";
                summary.ForeColor = Color.SandyBrown;
            }
            string help = summary.Text;
            if (!pc)
                help += full ? "\n여러 기기에서 수정한다면 쓰기 캐시와 폴더 정보 유지 0초를 권장합니다."
                    : "\n서버 파일 변경 시 새로 고침 후 다시 여세요.";
            usage.AccessibleDescription = help;
            Tips.SetToolTip(usage, help);
            Tips.SetToolTip(summary, help);
            restore.Visible = manual;
            applying = false;
        }
        bool Apply(string selected, bool ask)
        {
            var target = Recommended(selected);
            var changes = Current().Changes(target);
            if (wait.Value != target.WriteBack)
                changes += "\n\n서버 반영 대기 시간은 저장만 하며 현재 사용하지 않습니다.";
            if (ask && changes.Length > 0 && !ConfirmPreset(selected + " 설정 적용",
                $"다음 값을 바꾸시겠습니까?\n\n{changes}"))
                return false;
            applying = true;
            basis = selected;
            customDir = customRequests = false;
            mode.SelectedIndex = 0;
            cache.SelectedItem = Performance.CacheName(target.Cache);
            int[] numbers = [target.SizeGB,target.Hours,target.WriteBack,target.DirTime,target.BufferMB,
                target.Transfers,target.Bandwidth,target.Timeout,target.SftpRequests];
            for (int i = 0; i < values.Length; i++) values[i].Value = numbers[i];
            applying = false;
            Describe();
            return true;
        }
        void EnableProtocolFields(bool enabled)
        {
            usage.Enabled = expand.Enabled = method.Enabled = scheme.Enabled = enabled;
            remember.Enabled = password.Enabled = auto.Enabled = enabled;
        }
        if (repair) EnableProtocolFields(false);
        if (existing == null) Apply(basis, false);
        else Describe();
        foreach (var n in values)
        {
            n.Enter += (_, _) => n.Select(0, n.Text.Length);
            n.ValueChanged += (_, _) =>
            {
                if (applying) return;
                if (n == dir) customDir = true;
                if (n == requests) customRequests = true;
                Describe();
            };
        }
        OnChoice(mode, () => { if (!applying) Describe(); });
        OnChoice(cache, () => { if (!applying) Describe(); });
        OnChoice(usage, () =>
        {
            if (applying) return;
            if (usage.Text == "사용자 지정")
            {
                expanded = true;
                LayoutFields();
                Describe();
                size.Focus();
                return;
            }
            if (!Apply(usage.Text, Current() != Recommended(basis))) Describe();
        });
        restore.Click += (_, _) => Apply(basis, true);
        bool Sftp() => protocol.Text == "SFTP";
        bool Key() => Sftp() && method.SelectedIndex == 1;
        void LayoutFields()
        {
            bool s = Sftp(), k = Key(), insecure = !s && scheme.Text == "HTTP";
            ShowStartupState();
            modeRow.ColumnStyles[0].Width = Math.Max(Px(114),
                TextRenderer.MeasureText(modeRow.Controls[0].Text, modeRow.Font).Width + Px(2));
            timing.Text = expanded && (Writes() || KeepLegacy())
                ? existing == null ? "※ 읽기 전용 연결에만 적용" : "※ 읽기 전용 한정 · 다음 연결부터 적용"
                : existing == null ? "" : "변경 사항은 다음 연결부터 적용됩니다.";
            requestRow.Controls[0].Visible = requests.Visible = s;
            requestRow.ColumnStyles[0].Width = s ? Px(114) : 1;
            requestRow.ColumnStyles[1].Width = s ? Px(82) : 0;
            note.Text = s ? "0은 기본값 · 대역폭 0은 무제한" : "전송 수·시간은 0이면 기본값, 대역폭은 0이면 무제한입니다.";
            method.Visible = s;
            scheme.Visible = !s;
            keyRow.Visible = k;
            passRow.Controls[0].Text = password.AccessibleName = k ? "키 암호" : "비밀번호";
            remember.AccessibleName = k ? "키 암호 저장" : "비밀번호 저장";
            host.Hint = s ? "서버 주소" : "서버 주소 또는 https://호스트/경로";
            folder.Hint = s ? "빈칸은 홈, /로 시작하면 절대 경로" : "/서비스 경로";
            if (!custom) port.Text = s ? "22" : insecure ? "80" : "443";
            hintRow.Controls[0].Text = s ? "파일 작업" : "";
            access.Visible = s;
            hintRow.ColumnStyles[1].Width = s ? Px(192) : 0;
            hintRow.Visible = s || insecure;
            hint.ForeColor = insecure ? Color.SandyBrown : Gray(180);
            hint.Text = insecure ? "HTTP는 계정과 비밀번호를 평문으로 전송합니다." :
                KeepLegacy() ? legacyLabel + " · 선택 시 변경" :
                Writes() ? "쓰기 연결 시 서버에 반영합니다." : "처음 연결할 때 서버 지문을 확인합니다.";
            expand.AccessibleName = expanded ? "고급 옵션 접기" : "고급 옵션 펼치기";
            expand.Text = expanded ? "▾ 고급 옵션" : "▸ 고급 옵션";

            int lines = 9 + (k ? 1 : 0) + (s || insecure ? 1 : 0);
            var screen = Screen.FromControl(this).WorkingArea;
            int frame = Height - ClientSize.Height;
            int availableHeight = (logicalWorkArea is Size work ? Px(work.Height) : screen.Height) - frame - Px(12);
            int fixedHeight = body.Padding.Vertical + footer.Height;
            int detailRows = advanced.Controls.Count;
            verifiedRow.Visible = s;
            if (!s) detailRows--;
            int detailMinimum = expanded ? detailRows * Px(32) : 0;
            int rowHeight = Math.Clamp((availableHeight - fixedHeight - detailMinimum) / lines, Px(32), Px(39));
            expand.Height = Math.Min(Px(34), rowHeight);
            foreach (Control line in body.Controls) if (line != advanced) line.Height = rowHeight;
            int basics = fixedHeight + lines * rowHeight;
            int room = availableHeight - basics;
            int visibleRows = Math.Clamp(room / Px(32), 1, detailRows);
            int detailHeight = Math.Clamp(room / visibleRows, Px(32), Px(39));
            foreach (Control line in advanced.Controls) line.Height = detailHeight;
            int details = detailHeight * detailRows;
            advanced.Visible = expanded;
            advanced.AutoScrollMinSize = new Size(0, details);
            MinimumSize = new Size(Px(628), Px(345));
            Height = Math.Min(availableHeight, basics + (expanded ? details : 0)) + frame;
            body.AutoScroll = ClientSize.Height < basics + (expanded ? Px(32) : 0);
            MinimumSize = new Size(Px(628), Math.Min(Height, basics + frame + (expanded ? Px(75) : 0)));
            if (body.AutoScroll) advanced.MinimumSize = new Size(0, Px(86));
            else advanced.MinimumSize = Size.Empty;
            // Repaint the stretched flat combo after the scroll area settles.
            if (expanded && mode.IsHandleCreated)
            {
                mode.Update();
                mode.Invalidate();
            }
            Top = Math.Clamp(Top, screen.Top, Math.Max(screen.Top, screen.Bottom - Height));
        }
        void SplitAddress()
        {
            if (repair || Sftp() || DavAddress.Parse(host.Text) is not { } dav) return;
            host.Text = dav.Host;
            scheme.SelectedItem = dav.Https ? "HTTPS" : "HTTP";
            custom = dav.Port != (dav.Https ? 443 : 80);
            port.Text = dav.Port.ToString();
            folder.Text = dav.Folder;
        }
        host.Leave += (_, _) => SplitAddress();
        port.TextChanged += (_, _) => { if (port.Modified) custom = port.TextLength > 0; };
        if (existing != null)
            foreach (var field in new Control[] { host, user, port, key, folder })
                field.TextChanged += (_, _) => access.SelectedIndex = readOnlyAccess;
        OnChoice(protocol, () =>
        {
            if (applying) return;
            if (repair)
            {
                if (protocol.SelectedIndex < 0) return;
                repair = false;
                EnableProtocolFields(true);
                summary.ForeColor = Gray(210);
                Describe();
            }
            else if (!Apply(basis, Current() != Performance.Recommended(previousProtocol, basis, access.SelectedIndex == writeAccess || legacy && access.SelectedIndex < 0)))
            {
                applying = true;
                protocol.SelectedItem = previousProtocol;
                applying = false;
                Describe();
                return;
            }
            if (existing != null) access.SelectedIndex = readOnlyAccess;
            previousProtocol = protocol.Text;
            password.Clear();
            LayoutFields();
        });
        OnChoice(method, () =>
        {
            if (existing != null) access.SelectedIndex = readOnlyAccess;
            password.Clear();
            LayoutFields();
        });
        OnChoice(access, () =>
        {
            bool overlay = Writes() || KeepLegacy();
            if (!applying && Sftp())
            {
                var target = Performance.Recommended("SFTP", basis, overlay);
                applying = true;
                if (!customDir) dir.Value = target.DirTime;
                if (!customRequests) requests.Value = target.SftpRequests;
                applying = false;
            }
            Describe();
            LayoutFields();
        });
        OnChoice(scheme, () => { password.Clear(); LayoutFields(); });
        expand.Click += (_, _) => { expanded = !expanded; LayoutFields(); };
        Load += (_, _) => LayoutFields();
        Shown += (_, _) => LayoutFields();
        DpiChanged += (_, _) => BeginInvoke(LayoutFields);
        var errors = new ErrorProvider { ContainerControl = this, BlinkStyle = ErrorBlinkStyle.NeverBlink };
        Disposed += (_, _) => errors.Dispose();
        void Invalid(Control field, string message)
        {
            errors.Clear();
            errors.SetIconAlignment(field, ErrorIconAlignment.MiddleLeft);
            errors.SetError(field, message);
            summary.Text = message;
            summary.ForeColor = Color.FromArgb(255, 178, 137);
            field.Focus();
            void Reset(object? sender, EventArgs e)
            {
                field.TextChanged -= Reset;
                errors.Clear();
                summary.ForeColor = Gray(210);
                Describe();
            }
            field.TextChanged += Reset;
        }
        bool checking = false;
        async Task<bool> ConfirmChange(Profile? replacement)
        {
            if (existing == null) return true;
            bool deleting = replacement == null;
            int pending = 0, copies = 0;
            bool requests = false;
            bool actions = false;
            if (editPlan != null)
            {
                checking = true;
                var previous = Text;
                Text = "DK-Drive · PC에 남은 파일 확인 중";
                body.Enabled = false;
                foreach (Button button in footer.Controls)
                    if (button != CancelButton) button.Enabled = false;
                try
                {
                    (pending, copies) = await Task.Run(() => editPlan.ReviewChange(existing, replacement));
                    if (replacement == null || editPlan.CachePath(existing) != editPlan.CachePath(replacement))
                    {
                        requests = await Task.Run(() => new NewFileRequest(editPlan, existing).HasPending());
                        if (existing.Protocol == "SFTP")
                            actions = await Task.Run(() => new SftpFileActions(editPlan, existing).HasHistory());
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (Visible && !IsDisposed)
                        MessageBox.Show(this, "PC 저장본을 확인하지 못해 등록을 유지했습니다. 작업 폴더와 캐시의 접근 권한을 확인하세요.", previous);
                    return false;
                }
                finally
                {
                    checking = false;
                    if (!IsDisposed)
                    {
                        body.Enabled = true;
                        foreach (Button button in footer.Controls) button.Enabled = true;
                        Text = previous;
                    }
                }
                if (IsDisposed || !Visible || DialogResult != DialogResult.None) return false;
            }
            if (!deleting && pending == 0 && copies == 0 && !requests && !actions) return true;
            string message = deleting ? "이 PC에서 드라이브 등록을 삭제할까요?" : "드라이브의 접속 대상을 변경할까요?";
            if (pending + copies > 0)
                message += $"\n\n미전송 또는 확인 필요 {pending}개 · 현재 작업 사본 {copies}개";
            if (requests)
                message += "\n\n확인하지 않은 서버 전송 요청이 있습니다. 변경 후에는 이 등록에서 전송 결과를 조회할 수 없습니다. 취소한 뒤 ‘복구 확인 → 전송 상태’에서 먼저 조회하고 필요한 사본을 저장하세요.";
            if (actions)
                message += "\n\n서버 파일 관리 기록이 있습니다. 변경 후에는 이 등록에서 기록 조회와 복원이 불가능합니다. 먼저 설정 버튼 우클릭으로 필요한 파일을 복원하거나 PC에 저장하세요.";
            message += "\n서버 파일과 PC 저장본은 그대로 유지됩니다.";
            if (!deleting && pending > 0)
                message += "\n미전송 파일은 새 대상에 보내지 않습니다. 드라이브의 ‘복구 확인’에서 확인하세요.";
            if (deleting || copies > 0)
                message += "\n이전 파일은 설정의 ‘이전 드라이브 파일 복구’에서 확인하세요.";
            return MessageBox.Show(this, message, Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) == DialogResult.OK;
        }
        async void Save(bool connect)
        {
            if (checking) return;
            if (repair) { protocol.Focus(); return; }
            SplitAddress();
            if (Key() && File.Exists(key.Text))
            {
                try
                {
                    using var file = File.OpenText(key.Text);
                    if (KeyIssue(file, out bool unencrypted) is string issue)
                    {
                        Invalid(key, issue);
                        return;
                    }
                    if (unencrypted && password.TextLength > 0)
                    {
                        Invalid(password, "암호 없는 키입니다. 키 암호를 비우세요.");
                        return;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    MessageBox.Show(this, "개인키 파일을 읽을 수 없습니다.", Text);
                    return;
                }
            }
            if (drive.Text == "") { Invalid(drive, "빈 드라이브 문자를 선택하세요."); return; }
            if (name.Text.Trim() == "") { Invalid(name, "드라이브 이름을 입력하세요."); return; }
            if (Sftp() ? Uri.CheckHostName(host.Text.Trim()) == UriHostNameType.Unknown : !DavAddress.ValidHost(host.Text.Trim())) { Invalid(host, "주소 또는 URL 경로를 확인하세요."); return; }
            if (!int.TryParse(port.Text, out int n) || n is < 1 or > 65535) { Invalid(port, "포트는 1~65535 사이로 입력하세요."); return; }
            if (!Sftp() && !DavAddress.ValidFolder(folder.Text)) { Invalid(folder, DavAddress.FolderError); return; }
            if (user.Text.Trim() == "") { Invalid(user, "계정을 입력하세요."); return; }
            if (Key() && !File.Exists(key.Text)) { Invalid(key, "사용할 개인키 파일을 선택하세요."); return; }
            if (repairOptions && !ConfirmPreset("고급 옵션 확인",
                $"저장할 수 없는 값에 추천값을 제안했습니다. 다음 변경 사항을 저장할까요?\n\n{original.Changes(Current())}"))
                return;
            Result = p with
            {
                Drive = drive.Text,
                Name = name.Text.Trim(),
                Protocol = protocol.Text,
                Host = host.Text.Trim(),
                Port = n,
                Folder = Sftp() ? folder.Text.Trim() : folder.Text,
                User = user.Text.Trim(),
                Key = Key() ? key.Text : "",
                Https = scheme.Text == "HTTPS",
                ReadOnly = KeepLegacy() ? p.ReadOnly : !Writes(),
                PcEditing = KeepLegacy() ? p.PcEditing : Writes(),
                ExplorerWrites = KeepLegacy() ? p.ExplorerWrites : Writes(),
                VerifiedGB = Sftp() ? (int)verifiedSize.Value : p.VerifiedGB,
                VerifiedDays = Sftp() ? (int)verifiedDays.Value : p.VerifiedDays,
                Usage = basis,
                PresetVersion = 2,
                Auto = auto.Checked,
                Network = mode.SelectedIndex == 0,
                Cache = Current().Cache,
                SizeGB = (int)size.Value,
                Hours = (int)age.Value,
                WriteBack = (int)wait.Value,
                DirTime = (int)dir.Value,
                BufferMB = (int)buffer.Value,
                Transfers = (int)transfers.Value,
                Bandwidth = (int)limit.Value,
                Timeout = (int)timeout.Value,
                SftpRequests = Sftp() ? (int)requests.Value : 0
            };
            Result = Result with { Secret = Remember ? Secret : "", Obscured = Remember && p.Secret == Secret ? p.Obscured : "" };
            if (ProfileStore.Occupied(Result, profiles))
            {
                MessageBox.Show(this, "이미 사용 중인 드라이브 문자입니다.", Text);
                return;
            }
            if (Result.WritesOnConnect && (existing == null || !p.WritesOnConnect || !p.SameLogin(Result) || p.Folder != Result.Folder || p.Drive != Result.Drive))
            {
                string warning = $"{Result.Drive}  {Result.Host}  {Result.Folder}\n\n" +
                    "앞으로 ‘쓰기 연결’ 또는 ‘저장 후 연결’을 누르면 이 드라이브를 사용하는 모든 프로그램의 저장·이름 변경·이동을 서버에 반영합니다. 삭제한 파일은 서버에 다른 이름으로 보관합니다.\n\n" +
                    "동시에 여러 사람이 수정하는 폴더에서는 사용하지 마세요. 자동 연결과 복구 재개 시에는 자동 전송하지 않습니다.\n\n이 설정을 저장할까요?";
                if (!ConfirmPreset("SFTP 읽기·쓰기 확인", warning)) return;
            }
            if (!await ConfirmChange(Result)) return;
            Connect = connect;
            DialogResult = DialogResult.OK;
        }
        Button Footer(string label, int tab, EventHandler? handler = null)
        {
            var b = Btn(label, handler);
            b.Size = new(label.Length > 4 ? 128 : 84, 34);
            b.Margin = new(4, 0, 4, 0);
            b.TabIndex = tab;
            footer.Controls.Add(b);
            return b;
        }
        var cancel = Footer("취소", 2);
        cancel.DialogResult = DialogResult.Cancel;
        CancelButton = cancel;
        AcceptButton = Footer("저장", 1, (_, _) => Save(false));
        if (existing == null) AcceptButton = Footer("저장 후 연결", 0, (_, _) => Save(true));
        else Footer("등록 삭제", 3, async (_, _) =>
        {
            if (checking || !await ConfirmChange(null)) return;
            Remove = true;
            DialogResult = DialogResult.OK;
        });
        ((Button)AcceptButton).BackColor = Color.FromArgb(30, 94, 149);
    }
}
