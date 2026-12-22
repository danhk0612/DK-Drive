#if WINFSP_DEV
namespace DKDrive;

sealed class CreateFolderDialog : Window
{
    internal bool AuthenticationRejected { get; private set; }
    internal MountPlan.ReadHostKeyFailure? HostKeyFailure { get; private set; }

    internal CreateFolderDialog(MountPlan plan, Profile profile, Func<Form, string?> getSecret)
    {
        Text = $"DK-Drive · 서버에 새 폴더 만들기 · {profile.Drive} {profile.Name}";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new(560, 223);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        var label = Caption("드라이브 안의 새 폴더 경로 · 상위 폴더가 있어야 합니다.");
        label.SetBounds(16, 12, 528, 28);
        var path = Input(@"예시   문서\새 폴더");
        path.AccessibleName = "새 폴더 상대 경로";
        path.SetBounds(16, 48, 528, 32);
        var status = Caption("서버에 직접 만듭니다. PC 저장본은 변경하지 않습니다.");
        status.SetBounds(16, 88, 528, 66);
        status.AccessibleName = "폴더 생성 결과";
        var create = Btn("폴더 만들기");
        create.SetBounds(256, 169, 136, 36);
        var close = Btn("닫기");
        close.SetBounds(408, 169, 136, 36);
        Controls.AddRange([label, path, status, create, close]);
        ActiveControl = path;
        CancelButton = close;
        close.Click += (_, _) => Close();
        CancellationTokenSource? active = null;
        FormClosing += (_, e) =>
        {
            if (active == null) return;
            e.Cancel = true;
            active.Cancel();
            status.Text = "취소 요청 중입니다. 이미 보낸 요청은 서버에 반영될 수 있습니다.";
        };
        create.Click += async (_, _) =>
        {
            if (!create.Enabled || profile.ReadOnly || profile.Protocol != "SFTP") return;
            string relative;
            try { relative = SftpCreate.RelativePath(profile, path.Text); }
            catch (IOException error)
            {
                status.Text = error.Message;
                path.Select();
                return;
            }
            if (MessageBox.Show(this, $"이 드라이브의 서버에 새 폴더를 만들까요?\n\n{profile.Drive}  {profile.Host}\n{relative}",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            var secret = getSecret(this);
            if (secret == null || (secret.Length == 0 && profile.Key.Length == 0)) return;

            path.ReadOnly = true;
            create.Enabled = false;
            status.Text = "서버에 폴더를 만들고 다시 연결해 확인합니다.";
            close.Text = "취소";
            using var cancel = new CancellationTokenSource();
            active = cancel;
            try
            {
                await Task.Run(() => SftpCreate.Create(plan, profile, secret, relative, true, cancel.Token,
                    allowIndependentFolder: true), cancel.Token);
                status.Text = "서버에서 요청한 이름의 폴더를 확인했습니다.";
            }
            catch (SftpCreate.Rejected error) { status.Text = error.Message; }
            catch (MountPlan.ReadCredentialRejected error)
            {
                AuthenticationRejected = true;
                status.Text = error.Message;
            }
            catch (MountPlan.ReadHostKeyFailure error)
            {
                HostKeyFailure = error;
                status.Text = error.Message;
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException
                or FormatException or System.Security.Cryptography.CryptographicException or ArgumentException
                or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or TimeoutException or NotSupportedException)
            {
                if (error.InnerException is MountPlan.ReadHostKeyFailure failure) HostKeyFailure = failure;
                if (error.InnerException is Renci.SshNet.Common.SshAuthenticationException) AuthenticationRejected = true;
                status.Text = "생성 결과 미확인 · 서버 지문과 폴더를 확인한 뒤 다시 시도하세요.";
            }
            finally
            {
                active = null;
                close.Text = "닫기";
                close.Select();
            }
        };
    }
}
#endif
