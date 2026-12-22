namespace DKDrive;

sealed class RequestDialog : Window
{
    internal RequestDialog(NewFileRequest store, List<NewFileRequest.Result> requests,
        Func<Form, string?> getSecret, Action rejected, Action<MountPlan.ReadHostKeyFailure> keyFailed, bool keyBlocked,
        bool allowRestore = false)
    {
        Text = requests.Any(r => r.Replacement) ? "DK-Drive · 전송 요청" : "DK-Drive · 신규 전송 요청";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new(600, 260);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;

        var hint = Caption("결과를 조회하면 서버 파일을 읽습니다. 다시 전송하거나 삭제하지 않습니다.");
        hint.SetBounds(16, 10, 568, 29);
        var list = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
            BackColor = Gray(55), ForeColor = ForeColor, AccessibleName = requests.Any(r => r.Replacement) ? "전송 요청" : "신규 전송 요청"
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
        var backup = Input();
        backup.AccessibleName = "서버 백업 상대 경로";
        backup.ReadOnly = true;
        backup.SetBounds(16, 203, 394, 32);
        int extra = requests.Any(r => r.Replacement) ? 48 : 0;
        if (extra != 0)
        {
            ClientSize = new(600, 260 + extra);
            foreach (var button in new[] { query, save, finish, close }) button.Top += extra;
            Controls.Add(backup);
        }
#if WINFSP_DEV
        var recover = Btn("백업 복원…");
        recover.SetBounds(420, 201, 164, 36);
        if (extra != 0) Controls.Add(recover);
#endif
        CancelButton = close;

        CancellationTokenSource? busy = null;
        NewFileRequest.Result? selected = null;
        void UpdateActions()
        {
            list.Enabled = busy == null && requests.Count > 0;
            save.Enabled = list.Enabled && selected is { Name: not null, Id: not null };
            query.Enabled = save.Enabled && !keyBlocked;
            bool originalPresent = selected?.Status == SftpCreate.Confirmation.OriginalPresent;
            finish.Text = originalPresent ? "미반영 종료" : "확인 종료";
            finish.Enabled = query.Enabled && (originalPresent || selected?.Status == SftpCreate.Confirmation.Confirmed);
#if WINFSP_DEV
            bool changed = selected?.Status == SftpCreate.Confirmation.BackupChanged;
            recover.Visible = selected?.Replacement == true;
            recover.Text = changed ? "변경본 PC 저장…" : "백업 복원…";
            recover.Enabled = query.Enabled && selected?.Replacement == true &&
                (changed || (allowRestore && selected.Status == SftpCreate.Confirmation.RestoreAvailable));
#endif
            close.Text = busy == null ? "닫기" : "취소";
        }
        void SelectRequest()
        {
            selected = list.SelectedIndex >= 0 ? requests[list.SelectedIndex] : null;
            path.Text = selected?.Name ?? "";
            path.Select(0, 0);
            backup.Visible = selected?.Replacement == true;
            backup.Text = selected is { Replacement: true, Name: not null, Id: not null }
                ? Path.Combine(Path.GetDirectoryName(selected.Name) ?? "", $".dk-{selected.Id:N}.original") : "";
            backup.SelectionStart = backup.Text.Length;
            note.Text = selected?.Replacement == true
                ? "아래는 서버 백업 경로입니다. 확인 종료 후에도 백업은 남습니다."
                : "확인 종료 시 서버를 다시 조회하고 일치하는 요청만 보관합니다.";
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
                list.Items.Add($"{list.Items.Count + 1}.  {(request.Replacement ? "[교체] " : "")}{request.Name ?? "기록 미확인"}");
            list.SelectedIndex = Math.Min(index, requests.Count - 1);
            SelectRequest();
        }
        Populate(0);
        list.SelectedIndexChanged += (_, _) => SelectRequest();
        query.Click += async (_, _) => await Run(false, false);
        finish.Click += async (_, _) => await Run(true, false);
        save.Click += async (_, _) => await Run(false, true);
#if WINFSP_DEV
        recover.Click += async (_, _) => await Run(false, false, true);
#endif
        close.Click += (_, _) => Close();
        FormClosing += (_, e) =>
        {
            if (busy == null) return;
            e.Cancel = true;
            busy.Cancel();
            status.Text = "취소 중입니다.";
        };

        async Task Run(bool archive, bool export, bool recovery = false)
        {
            if (busy != null || selected is not { Name: not null, Id: not null } item) return;
            string? destination = null;
            string? secret = null;
            bool saveBackup = recovery && item.Status == SftpCreate.Confirmation.BackupChanged;
            if (recovery)
            {
                if (!item.Replacement || keyBlocked || (!saveBackup &&
                    (!allowRestore || item.Status != SftpCreate.Confirmation.RestoreAvailable))) return;
                string message = saveBackup
                    ? "백업 내용이 달라졌습니다. 늦은 저장인지 확인할 수 없습니다. PC에 별도 파일로 저장할까요?"
                    : "서버를 다시 확인하고 원래 경로가 비어 있으면 백업을 그 위치로 옮길까요?\n" +
                      "복원하면 백업 이름은 사라지고 PC 편집본은 유지됩니다.";
                string paths = saveBackup ? backup.Text : $"{backup.Text}\n→ {item.Name}";
                if (MessageBox.Show(this, $"{message}\n\n{paths}", Text, MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            }
            if (export || saveBackup)
            {
                using var picker = new SaveFileDialog
                {
                    Title = saveBackup ? "변경된 서버 백업을 PC에 별도 저장" : "전송 요청의 PC 사본 저장",
                    FileName = Path.GetFileName(item.Name),
                    OverwritePrompt = false, CheckWriteAccess = false, RestoreDirectory = true
                };
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                destination = picker.FileName;
            }
            if (!export)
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
#if WINFSP_DEV
                if (saveBackup)
                {
                    await Task.Run(() => store.ExportChangedBackup(item, secret!, destination!, cancel.Token), cancel.Token);
                    status.Text = "변경된 서버 백업을 PC에 저장했습니다. 두 파일을 비교하세요.";
                }
                else
#endif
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
                        status.Text = item.Status == SftpCreate.Confirmation.OriginalPresent
                            ? "미반영 요청을 보관했습니다. 서버 임시 파일과 PC 편집본은 유지됩니다."
                            : "확인한 요청을 보관했습니다. PC 저장본은 유지됩니다.";
                    }
                    else
                    {
                        SelectRequest();
                        status.Text = "일치 여부를 확인할 수 없어 종료하지 않았습니다. 다시 조회하세요.";
                    }
                }
                else
                {
                    selected = await Task.Run(() =>
#if WINFSP_DEV
                        recovery ? store.Restore(item, secret!, cancel.Token) :
#endif
                        store.Query(item, secret!, cancel.Token), cancel.Token);
                    status.Text = selected.Id == null ? "요청 기록이 바뀌었습니다. 복구 창에서 다시 확인하세요." : selected.Status switch
                    {
                        SftpCreate.Confirmation.Confirmed => "조회 시점에 서버 파일과 요청 내용이 일치합니다.",
                        SftpCreate.Confirmation.BackupChanged => "백업이 변경됐습니다. 늦은 저장일 수 있어 복원을 보류합니다.",
                        SftpCreate.Confirmation.RestoreAvailable => "대상이 없고 백업이 일치합니다. 자동 복원하지 않습니다.",
                        SftpCreate.Confirmation.Restored => "원본을 복원했습니다. 다시 조회한 뒤 미반영 종료할 수 있습니다.",
                        SftpCreate.Confirmation.OriginalPresent => "원본과 업로드 임시본이 남아 있습니다. 교체는 미반영 상태입니다.",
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
                status.Text = recovery && !saveBackup ? "복원 결과 미확인 · 서버를 다시 조회하세요."
                    : "작업을 취소했습니다. 다시 확인하세요.";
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
                or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException
                or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or TimeoutException
                or ArgumentException or NotSupportedException)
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
