namespace DKDrive;

sealed class RequestDialog : Window
{
    internal RequestDialog(NewFileRequest store, List<NewFileRequest.Result> requests,
        Func<Form, string?> getSecret, Action rejected, Action<MountPlan.ReadHostKeyFailure> keyFailed, bool keyBlocked)
    {
        Text = "DK-Drive · 신규 전송 요청";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new(600, 260);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;

        var hint = Caption("결과를 조회하면 서버 파일을 읽습니다. 다시 전송하거나 삭제하지 않습니다.");
        hint.SetBounds(16, 10, 568, 29);
        var list = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
            BackColor = Gray(55), ForeColor = ForeColor, AccessibleName = "신규 전송 요청"
        };
        list.SetBounds(16, 47, 568, 32);
        var path = Input();
        path.ReadOnly = true;
        path.AccessibleName = "요청 파일 경로";
        path.SetBounds(16, 88, 568, 32);
        var status = Caption("");
        status.AccessibleName = "전송 상태";
        status.SetBounds(16, 125, 568, 32);
        var note = Caption("확인 종료 시 서버를 다시 조회하고 일치하는 요청만 보관합니다.");
        note.SetBounds(16, 160, 568, 30);
        var query = Btn("결과 조회");
        var save = Btn("PC 사본 저장");
        var finish = Btn("확인 종료");
        var close = Btn("닫기");
        query.SetBounds(16, 205, 126, 36);
        save.SetBounds(152, 205, 140, 36);
        finish.SetBounds(302, 205, 126, 36);
        close.SetBounds(458, 205, 126, 36);
        Controls.AddRange([hint, list, path, status, note, query, save, finish, close]);
        CancelButton = close;

        CancellationTokenSource? busy = null;
        NewFileRequest.Result? selected = null;
        void UpdateActions()
        {
            list.Enabled = busy == null && requests.Count > 0;
            save.Enabled = list.Enabled && selected is { Name: not null, Id: not null };
            query.Enabled = save.Enabled && !keyBlocked;
            finish.Enabled = query.Enabled && selected?.Status == SftpCreate.Confirmation.Confirmed;
            close.Text = busy == null ? "닫기" : "취소";
        }
        void SelectRequest()
        {
            selected = list.SelectedIndex >= 0 ? requests[list.SelectedIndex] : null;
            path.Text = selected?.Name ?? "";
            path.Select(0, 0);
            status.Text = selected == null ? "남은 전송 요청이 없습니다."
                : selected.Id == null ? "요청 기록을 확인할 수 없습니다. 파일 잠금과 권한을 확인하세요."
                : keyBlocked ? "서버 지문 확인 후 다시 조회하세요."
                : "전송 결과 미확인 · 결과 조회로 서버 상태를 확인하세요.";
            UpdateActions();
        }
        void Populate(int index)
        {
            list.Items.Clear();
            foreach (var request in requests)
                list.Items.Add($"{list.Items.Count + 1}.  {request.Name ?? "기록 미확인"}");
            list.SelectedIndex = Math.Min(index, requests.Count - 1);
            SelectRequest();
        }
        Populate(0);
        list.SelectedIndexChanged += (_, _) => SelectRequest();
        query.Click += async (_, _) => await Run(false, false);
        finish.Click += async (_, _) => await Run(true, false);
        save.Click += async (_, _) => await Run(false, true);
        close.Click += (_, _) => Close();
        FormClosing += (_, e) =>
        {
            if (busy == null) return;
            e.Cancel = true;
            busy.Cancel();
            status.Text = "취소 중입니다.";
        };

        async Task Run(bool archive, bool export)
        {
            if (busy != null || selected is not { Name: not null, Id: not null } item) return;
            string? destination = null;
            string? secret = null;
            if (export)
            {
                using var picker = new SaveFileDialog
                {
                    Title = "신규 전송 요청의 PC 사본 저장", FileName = Path.GetFileName(item.Name),
                    OverwritePrompt = false, CheckWriteAccess = false, RestoreDirectory = true
                };
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                destination = picker.FileName;
            }
            else
            {
                secret = getSecret(this);
                if (secret == null) return;
            }
            using var cancel = new CancellationTokenSource();
            busy = cancel;
            UpdateActions();
            status.Text = export ? "요청 당시 내용과 대조하고 있습니다." : "서버 파일을 확인하고 있습니다.";
            try
            {
                if (destination != null)
                {
                    await Task.Run(() => store.RecoverLocal(item, destination, cancel.Token), cancel.Token);
                    status.Text = "요청 당시의 PC 사본을 새 파일로 저장했습니다.";
                }
                else if (archive)
                {
                    if (await Task.Run(() => store.Finish(item, secret!, cancel.Token), cancel.Token))
                    {
                        int index = list.SelectedIndex;
                        requests.RemoveAt(index);
                        Populate(index);
                        status.Text = "확인한 요청을 보관했습니다. PC 저장본은 유지됩니다.";
                    }
                    else
                    {
                        SelectRequest();
                        status.Text = "일치 여부를 확인할 수 없어 종료하지 않았습니다. 다시 조회하세요.";
                    }
                }
                else
                {
                    selected = await Task.Run(() => store.Query(item, secret!, cancel.Token), cancel.Token);
                    status.Text = selected.Id == null ? "요청 기록이 바뀌었습니다. 복구 창에서 다시 확인하세요." : selected.Status switch
                    {
                        SftpCreate.Confirmation.Confirmed => "조회 시점에 서버 파일과 요청 내용이 일치합니다.",
                        SftpCreate.Confirmation.NameConflict => "이름 충돌 · 서버에서 대소문자와 끝의 점·공백을 확인하세요.",
                        SftpCreate.Confirmation.TemporaryOnly => "임시 파일만 있습니다. PC 사본을 저장하고 새 이름으로 전송하세요.",
                        SftpCreate.Confirmation.TemporaryAndTarget => "대상과 임시 파일이 모두 있습니다. 덮어쓰지 않고 보류합니다.",
                        SftpCreate.Confirmation.Changed => "서버 파일이 요청과 다릅니다. 두 파일을 유지합니다.",
                        _ => "전송 결과 미확인 · 요청과 PC 저장본을 유지합니다."
                    };
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                SelectRequest();
                status.Text = "작업을 취소했습니다. 다시 확인하세요.";
            }
            catch (MountPlan.ReadHostKeyFailure error)
            {
                keyBlocked = true;
                keyFailed(error);
                SelectRequest();
            }
            catch (MountPlan.ReadCredentialRejected error)
            {
                rejected();
                SelectRequest();
                status.Text = error.Message;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException
                or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
            {
                SelectRequest();
                status.Text = export ? "저장하지 못했습니다. PC 원본과 저장할 경로를 확인하세요."
                    : "처리 결과를 확인할 수 없습니다. 창을 닫고 다시 확인하세요.";
            }
            finally
            {
                busy = null;
                UpdateActions();
            }
        }
    }
}
