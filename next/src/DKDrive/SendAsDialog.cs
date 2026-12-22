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
        Text = $"DK-Drive · 새 파일 전송 · {profile.Drive} {profile.Name}";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new(600, 276);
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
        status.SetBounds(16, 154, 568, 54);
        status.AccessibleName = "전송 결과";
        var send = Btn("새 파일로 전송");
        send.SetBounds(272, 222, 162, 36);
        var close = Btn("닫기");
        close.SetBounds(448, 222, 136, 36);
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
            if (Attempted) return;
            var leaf = name.Text;
            if (leaf.Contains('/') || leaf.Contains('\\') || !SftpCreate.ValidName(leaf) ||
                (item.Receipt?.Baseline != null &&
                    leaf.Equals(Path.GetFileName(item.Name), StringComparison.OrdinalIgnoreCase)))
            {
                status.Text = "경로를 제외하고 원본과 구분되는 새 파일 이름을 입력하세요.";
                name.Select();
                return;
            }
            string destination = Path.Combine(Path.GetDirectoryName(item.Name) ?? "", leaf);
            if (MessageBox.Show(this, $"서버에 새 파일을 만들까요?\n\n{destination}", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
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
            name.ReadOnly = true;
            send.Enabled = false;
            close.Text = "취소";
            status.Text = "PC 저장본과 서버를 확인하고 전송합니다.";
            using var cancel = new CancellationTokenSource();
            busy = cancel;
            const string unknown = "전송 결과 미확인 · 다시 보내기 전에 ‘전송 상태’와 서버 폴더를 확인하세요.";
            try
            {
                bool confirmed = await Task.Run(() =>
                    SftpSend.Submit(plan, profile, secret, item, destination, cancel.Token), cancel.Token);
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
