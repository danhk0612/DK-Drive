#if WINFSP_DEV
namespace DKDrive;

sealed class SendAsDialog : Window
{
    internal bool Attempted { get; private set; }
    internal bool AuthenticationRejected { get; private set; }
    internal MountPlan.ReadHostKeyFailure? HostKeyFailure { get; private set; }

    internal SendAsDialog(MountPlan plan, Profile profile, RecoveryItem item, Func<Form, string?> getSecret,
        Func<bool> current)
    {
        bool canReplace = !profile.ReadOnly && item.Receipt?.EditBase is { } original &&
            item.InspectedHash != null && original.Digest != Convert.ToHexString(item.InspectedHash);
        Text = $"DK-Drive · 파일 전송 · {profile.Drive} {profile.Name}";
        StartPosition = FormStartPosition.CenterParent;
        int extra = canReplace ? 44 : 0;
        ClientSize = new(600, 276 + extra);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        var from = Caption("선택한 PC 저장본 · 같은 서버 폴더에만 전송합니다.");
        from.SetBounds(16, 10, 568, 28);
        var source = Input();
        source.SetBounds(16, 43, 568, 32);
        source.ReadOnly = true;
        source.Text = item.Name;
        source.AccessibleName = "선택한 PC 저장본";
        var label = Caption("서버에 만들 파일 이름 · 기존 파일은 덮어쓰지 않습니다.");
        label.SetBounds(16, 82, 568, 28);
        var name = Input("새 파일 이름");
        name.SetBounds(16, 116, 568, 32);
        name.AccessibleName = "서버에 만들 파일 이름";
        if (item.Receipt is { Baseline: null }) name.Text = Path.GetFileName(item.Name);
        var status = Caption("전송 후에도 PC 저장본과 전송 요청이 남습니다.");
        status.SetBounds(16, 154 + extra, 568, 54);
        status.AccessibleName = "전송 결과";
        var send = Btn("새 파일로 전송");
        send.SetBounds(272, 222 + extra, 162, 36);
        var close = Btn("닫기");
        close.SetBounds(448, 222 + extra, 136, 36);
        var replace = new CheckBox { Text = "편집 전 원본을 확인하고 서버 파일 교체", Visible = canReplace };
        replace.SetBounds(16, 156, 568, 34);
        replace.CheckedChanged += (_, _) =>
        {
            bool replacing = replace.Checked;
            name.Enabled = !replacing;
            label.Text = replacing ? "교체 대상은 위에 표시된 원래 서버 경로입니다."
                : "서버에 만들 파일 이름 · 기존 파일은 덮어쓰지 않습니다.";
            send.Text = replacing ? "원본 교체…" : "새 파일로 전송";
            status.Text = replacing
                ? "서버 원본은 백업으로 남습니다. 교체 중 중단되면 원래 경로가 비어 있을 수 있습니다."
                : "전송 후에도 PC 저장본과 전송 요청이 남습니다.";
        };
        Controls.Add(replace);
        Controls.AddRange([from, source, label, name, status, send, close]);
        ActiveControl = name;
        CancelButton = close;
        CancellationTokenSource? busy = null;
        close.Click += (_, _) => Close();
        FormClosing += (_, e) =>
        {
            if (busy == null) return;
            e.Cancel = true;
            busy.Cancel();
            status.Text = "취소 요청 중입니다. 이미 보낸 파일이 서버에 남을 수 있습니다.";
        };
        send.Click += async (_, _) =>
        {
            if (Attempted || profile.ReadOnly) return;
            bool replacing = canReplace && replace.Checked;
            var leaf = name.Text;
            if (!replacing && (leaf.Contains('/') || leaf.Contains('\\') || !SftpCreate.ValidName(leaf) ||
                (item.Receipt?.Baseline != null &&
                    leaf.Equals(Path.GetFileName(item.Name), StringComparison.OrdinalIgnoreCase))))
            {
                status.Text = "경로를 제외하고 원본과 구분되는 새 파일 이름을 입력하세요.";
                name.Select();
                return;
            }
            string destination = replacing ? item.Name : Path.Combine(Path.GetDirectoryName(item.Name) ?? "", leaf);
            string question = replacing
                ? "서버 원본을 백업으로 옮기고 PC 편집본으로 교체할까요?\n\n" +
                  "교체 중에는 원래 경로가 비며, 중단되면 복원이 필요할 수 있습니다. " +
                  "열려 있던 파일의 늦은 저장은 백업에 남을 수 있습니다.\n\n" +
                  "권한은 POSIX 소유자·그룹·모드만 확인합니다. NAS별 접근 권한(ACL)은 보장되지 않습니다. " +
                  "교체가 허용된 신뢰할 수 있는 개인 공유 폴더에서만 진행하세요."
                : "서버에 새 파일을 만들까요?";
            if (MessageBox.Show(this, $"{question}\n\n{destination}", Text,
                MessageBoxButtons.YesNo, replacing ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            string? secret = getSecret(this);
            if (secret == null || (secret.Length == 0 && profile.Key.Length == 0)) return;
            if (!current())
            {
                status.Text = "선택이 만료됐습니다. 창을 닫고 PC 저장본을 다시 확인하세요.";
                send.Enabled = false;
                return;
            }
            Attempted = true;
            replace.Enabled = false;
            name.ReadOnly = true;
            send.Enabled = false;
            close.Text = "취소";
            status.Text = "PC 저장본과 서버를 확인하고 전송합니다.";
            using var cancel = new CancellationTokenSource();
            busy = cancel;
            const string unknown = "전송 결과 미확인 · 다시 보내기 전에 ‘전송 상태’와 서버 폴더를 확인하세요.";
            try
            {
                bool confirmed = await Task.Run(() => replacing
                    ? SftpSend.Replace(plan, profile, secret, item, cancel.Token)
                    : SftpSend.Submit(plan, profile, secret, item, destination, cancel.Token), cancel.Token);
                status.Text = confirmed
                    ? "서버 파일과 요청 내용이 일치합니다. ‘전송 상태’에서 조회 후 확인 종료하세요."
                    : unknown;
            }
            catch (SftpCreate.Rejected error) { status.Text = error.Message; }
            catch (MountPlan.ReadHostKeyFailure error)
            {
                HostKeyFailure = error;
                status.Text = "서버 지문을 확인하세요. 전송 결과를 확인하지 못했습니다.";
            }
            catch (MountPlan.ReadCredentialRejected error)
            {
                AuthenticationRejected = true;
                status.Text = error.Message;
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException
                or FormatException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException
                or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or TimeoutException
                or ArgumentException or NotSupportedException)
            {
                status.Text = unknown;
            }
            finally
            {
                busy = null;
                close.Text = "닫기";
                close.Select();
            }
        };
    }
}
#endif
