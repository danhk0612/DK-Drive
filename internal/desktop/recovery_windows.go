//go:build windows

package desktop

import (
	"context"
	"errors"
	"fmt"
	"path"
	"strconv"
	"strings"
	"syscall"
	"time"
	"unsafe"

	localcache "github.com/danhk0612/DK-Drive/internal/cache"
	"github.com/danhk0612/DK-Drive/internal/config"
	"github.com/danhk0612/DK-Drive/internal/connection"
	remoterecovery "github.com/danhk0612/DK-Drive/internal/recovery"
	"github.com/danhk0612/DK-Drive/internal/vfs"
	"golang.org/x/sys/windows"
)

const (
	recoveryClassName = "DKDrive.Recovery.0_6"
	idRecoveryList    = 200 + iota
	idRecoveryRefresh
	idRecoveryFolder
	idRecoveryExport
	idRecoveryRetry
	idRecoveryDelete
	idRecoveryClose
	idRecoverySettingsSave
	wmRecoveryDone = 0x8004
)

var (
	activeRecovery          *recoveryDialog
	recoveryClassRegistered bool
	recoveryWndProcCallback = syscall.NewCallback(recoveryWndProc)
)

type recoveryDialog struct {
	hwnd, owner, font uintptr
	scale             float64
	ownerWindow       *window
	store             *localcache.Store
	items             []localcache.RecoveryItem
	usage             localcache.Usage
	selected          int
	busy              bool
	summary           uintptr
	list, detail      uintptr
	refreshButton     uintptr
	folderButton      uintptr
	exportButton      uintptr
	retryButton       uintptr
	deleteButton      uintptr
	closeButton       uintptr
	retentionLabel    uintptr
	retentionInput    uintptr
	fileLimitLabel    uintptr
	fileLimitInput    uintptr
	totalLimitLabel   uintptr
	totalLimitInput   uintptr
	settingsSave      uintptr
	retryResults      chan recoveryRetryResult
}

type recoveryRetryResult struct {
	itemIndex int
	target    string
	profile   config.SavedProfile
	secrets   config.Secrets
	state     remoterecovery.RemoteState
	entry     vfs.Entry
	uploaded  bool
	err       error
}

func showRecoveryDialog(owner *window) error {
	if activeRecovery != nil && call("IsWindow", activeRecovery.hwnd) != 0 {
		call("ShowWindow", activeRecovery.hwnd, 5)
		call("SetForegroundWindow", activeRecovery.hwnd)
		return nil
	}
	store, err := localcache.New("")
	if err != nil {
		return err
	}
	dialog := &recoveryDialog{owner: owner.hwnd, font: owner.font, scale: owner.scale, ownerWindow: owner, store: store, selected: -1, retryResults: make(chan recoveryRetryResult, 1)}
	items, err := store.Scan()
	if err != nil {
		return err
	}
	dialog.items = items
	dialog.usage, err = store.Usage(items)
	if err != nil {
		return err
	}
	var instance windows.Handle
	if err := windows.GetModuleHandleEx(0, nil, &instance); err != nil {
		return err
	}
	if !recoveryClassRegistered {
		class := windowClass{
			Size: uint32(unsafe.Sizeof(windowClass{})), Proc: recoveryWndProcCallback,
			Instance: uintptr(instance), Icon: owner.icon, SmallIcon: owner.smallIcon,
			Cursor: call("LoadCursorW", 0, 32512), Background: 16, Name: utf(recoveryClassName),
		}
		if call("RegisterClassExW", uintptr(unsafe.Pointer(&class))) == 0 {
			return errors.New("복구 창 클래스 등록 실패")
		}
		recoveryClassRegistered = true
	}
	title := utf("DK-Drive — 캐시 관리")
	className := utf(recoveryClassName)
	h, _, createErr := user32.NewProc("CreateWindowExW").Call(
		0x10000, uintptr(unsafe.Pointer(className)), uintptr(unsafe.Pointer(title)),
		wsOverlappedWindow, 0x80000000, 0x80000000,
		uintptr(dialog.px(920)), uintptr(dialog.px(680)), owner.hwnd, 0, uintptr(instance), 0,
	)
	if h == 0 {
		return fmt.Errorf("캐시 관리 창 생성 실패: %w", createErr)
	}
	dialog.hwnd = h
	activeRecovery = dialog
	if err := dialog.build(); err != nil {
		call("DestroyWindow", h)
		return err
	}
	dialog.refresh()
	call("ShowWindow", h, 5)
	call("SetForegroundWindow", h)
	return nil
}

func (dialog *recoveryDialog) px(value int) int32 {
	return int32(float64(value) * dialog.scale)
}

func (dialog *recoveryDialog) createControl(class, text string, style uintptr, x, y, width, height, id int) (uintptr, error) {
	classText, valueText := utf(class), utf(text)
	h, _, err := user32.NewProc("CreateWindowExW").Call(
		0, uintptr(unsafe.Pointer(classText)), uintptr(unsafe.Pointer(valueText)),
		0x40000000|0x10000000|style, uintptr(dialog.px(x)), uintptr(dialog.px(y)),
		uintptr(dialog.px(width)), uintptr(dialog.px(height)), dialog.hwnd, uintptr(id), 0, 0,
	)
	if h == 0 {
		return 0, fmt.Errorf("복구 UI 컨트롤 생성 실패: %w", err)
	}
	send(h, 0x30, dialog.font, 1)
	return h, nil
}

func (dialog *recoveryDialog) build() error {
	var err error
	add := func(class, text string, style uintptr, x, y, width, height, id int) uintptr {
		if err != nil {
			return 0
		}
		var h uintptr
		h, err = dialog.createControl(class, text, style, x, y, width, height, id)
		return h
	}
	dialog.summary = add("STATIC", "", 0, 16, 10, 870, 40, 0)
	dialog.list = add("SysListView32", "", 0x800000|0x0001|0x0004|0x0008, 16, 54, 870, 318, idRecoveryList)
	send(dialog.list, lvmSetExtendedListViewStyle, 0, 0x1|0x20|0x10000)
	columns := []struct {
		title string
		width int
	}{
		{"상태", 120}, {"프로필", 150}, {"프로토콜", 90},
		{"원격 경로", 270}, {"크기", 90}, {"보존 시각", 150},
	}
	for index, column := range columns {
		if !listViewAddColumn(dialog.list, index, int(dialog.px(column.width)), column.title) {
			return errors.New("보존 캐시 목록 열 생성 실패")
		}
	}
	dialog.detail = add("EDIT", "", 0x800000|0x800|4|0x40, 16, 386, 870, 130, 0)
	dialog.retentionLabel = add("STATIC", "보관 기간(일)", 0, 16, 532, 94, 24, 0)
	dialog.retentionInput = add("EDIT", strconv.Itoa(dialog.ownerWindow.settings.CacheRetentionDays), 0x800000|0x80|0x2000, 110, 530, 58, 24, 0)
	dialog.fileLimitLabel = add("STATIC", "파일당 최대(GB)", 0, 190, 532, 110, 24, 0)
	dialog.fileLimitInput = add("EDIT", strconv.FormatInt(dialog.ownerWindow.settings.CacheMaxFileBytes>>30, 10), 0x800000|0x80|0x2000, 300, 530, 70, 24, 0)
	dialog.totalLimitLabel = add("STATIC", "전체 최대(GB)", 0, 392, 532, 100, 24, 0)
	dialog.totalLimitInput = add("EDIT", strconv.FormatInt(dialog.ownerWindow.settings.CacheMaxTotalBytes>>30, 10), 0x800000|0x80|0x2000, 492, 530, 70, 24, 0)
	dialog.settingsSave = add("BUTTON", "설정 저장", 0, 580, 528, 110, 28, idRecoverySettingsSave)
	dialog.refreshButton = add("BUTTON", "새로 고침", 0, 16, 574, 90, 30, idRecoveryRefresh)
	dialog.folderButton = add("BUTTON", "폴더 열기", 0, 114, 574, 110, 30, idRecoveryFolder)
	dialog.exportButton = add("BUTTON", "선택 항목 내보내기…", 0, 232, 574, 150, 30, idRecoveryExport)
	dialog.retryButton = add("BUTTON", "원격 재시도", 0, 390, 574, 110, 30, idRecoveryRetry)
	dialog.deleteButton = add("BUTTON", "선택 항목 삭제", 0, 508, 574, 110, 30, idRecoveryDelete)
	dialog.closeButton = add("BUTTON", "닫기", bsDefault, 798, 574, 90, 30, idRecoveryClose)
	return err
}

func (dialog *recoveryDialog) refresh() {
	if !dialog.ownerWindow.anyConnected() {
		if _, err := dialog.store.PruneExpired(dialog.ownerWindow.settings.CacheRetentionDays, time.Now()); err != nil {
			alert(dialog.hwnd, err.Error())
			return
		}
	}
	items, err := dialog.store.Scan()
	if err != nil {
		alert(dialog.hwnd, err.Error())
		return
	}
	dialog.items = items
	usage, err := dialog.store.Usage(items)
	if err != nil {
		alert(dialog.hwnd, err.Error())
		return
	}
	dialog.usage = usage
	dialog.syncOwner()
	dialog.updateSummary()
	if dialog.selected >= len(items) {
		dialog.selected = -1
	}
	send(dialog.list, lvmDeleteAllItems, 0, 0)
	for index, item := range items {
		metadata := item.Metadata
		profile := metadata.ProfileName
		if profile == "" {
			profile = "(확인 불가)"
		}
		preservedAt := "-"
		if !metadata.PreservedAt.IsZero() {
			preservedAt = metadata.PreservedAt.Local().Format("2006-01-02 15:04:05")
		}
		listViewAddRow(dialog.list, index, []string{
			recoveryStateText(metadata.RecoveryState), profile, recoveryProtocolText(metadata.Protocol),
			metadata.RemotePath, formatByteSize(metadata.Size), preservedAt,
		})
	}
	if dialog.selected < 0 && len(items) > 0 {
		dialog.selected = 0
	}
	listViewSelect(dialog.list, dialog.selected)
	dialog.updateDetails()
}

func (dialog *recoveryDialog) syncOwner() {
	dialog.ownerWindow.recoveryItems = dialog.items
	dialog.ownerWindow.cacheUsage = dialog.usage
	dialog.ownerWindow.updateRecoveryButton()
}

func (dialog *recoveryDialog) updateSummary() {
	setText(dialog.summary, fmt.Sprintf(
		"보존 캐시는 자동 업로드하지 않으며 만료 항목만 자동 삭제합니다. 설정: %d일 · 파일당 %s · 전체 %s\r\n전체 캐시 %s · 복구 목록 %d개/%s · 메타데이터 없는 항목 %d개/%s",
		dialog.ownerWindow.settings.CacheRetentionDays,
		formatByteSize(dialog.ownerWindow.settings.CacheMaxFileBytes), formatByteSize(dialog.ownerWindow.settings.CacheMaxTotalBytes),
		formatByteSize(dialog.usage.TotalBytes), dialog.usage.RecoveryItems, formatByteSize(dialog.usage.RecoveryBytes),
		dialog.usage.UnclassifiedItems, formatByteSize(dialog.usage.UnclassifiedBytes),
	))
}

func (dialog *recoveryDialog) saveSettings() {
	days, daysErr := strconv.ParseInt(strings.TrimSpace(getText(dialog.retentionInput)), 10, 32)
	fileGB, fileErr := strconv.ParseInt(strings.TrimSpace(getText(dialog.fileLimitInput)), 10, 32)
	totalGB, totalErr := strconv.ParseInt(strings.TrimSpace(getText(dialog.totalLimitInput)), 10, 32)
	if daysErr != nil || fileErr != nil || totalErr != nil || days <= 0 || fileGB <= 0 || totalGB <= 0 {
		alert(dialog.hwnd, "보관 기간과 파일당·전체 최대 용량은 1 이상의 정수여야 합니다.")
		return
	}
	if fileGB > totalGB {
		alert(dialog.hwnd, "파일당 최대 용량은 전체 최대 용량보다 클 수 없습니다.")
		return
	}
	next := dialog.ownerWindow.settings
	next.CacheRetentionDays = int(days)
	next.CacheMaxFileBytes = fileGB << 30
	next.CacheMaxTotalBytes = totalGB << 30
	if err := config.SaveSettings(dialog.ownerWindow.filename, next); err != nil {
		alert(dialog.hwnd, err.Error())
		return
	}
	dialog.ownerWindow.settings = next
	dialog.refresh()
	message := "캐시 설정을 저장했습니다.\n\n용량 제한은 새로 연결하는 드라이브부터 적용됩니다."
	if dialog.ownerWindow.anyConnected() {
		message += "\n만료 캐시 정리는 모든 드라이브를 해제한 뒤 실행됩니다."
	}
	box(dialog.hwnd, message, 0x40)
}

func (dialog *recoveryDialog) updateDetails() {
	if dialog.selected < 0 || dialog.selected >= len(dialog.items) {
		setText(dialog.detail, "보존 캐시 항목이 없습니다.")
		call("EnableWindow", dialog.exportButton, 0)
		call("EnableWindow", dialog.retryButton, 0)
		call("EnableWindow", dialog.deleteButton, 0)
		return
	}
	item := dialog.items[dialog.selected]
	metadata := item.Metadata
	lines := []string{
		"상태: " + recoveryStateText(metadata.RecoveryState),
		"로컬 캐시: " + metadata.StagingPath,
		"메타데이터: " + emptyValue(item.MetadataPath),
		"보존 사유: " + recoveryReasonText(metadata.Reason),
	}
	if profile, ok := dialog.usage.Profiles[metadata.ProfileID]; ok {
		lines = append(lines, fmt.Sprintf("이 프로필 보존 캐시: %d개 / %s", profile.Items, formatByteSize(profile.Bytes)))
	}
	if metadata.LastError != "" {
		lines = append(lines, "마지막 오류: "+metadata.LastError)
	}
	if item.Problem != "" {
		lines = append(lines, "검사 결과: "+item.Problem)
	}
	setText(dialog.detail, strings.Join(lines, "\r\n"))
	call("EnableWindow", dialog.exportButton, enabledWord(recoveryExportable(item)))
	call("EnableWindow", dialog.retryButton, enabledWord(dialog.recoveryRetryable(item) && !dialog.busy))
	call("EnableWindow", dialog.deleteButton, enabledWord(recoveryDeletable(item)))
}

func (dialog *recoveryDialog) recoveryRetryable(item localcache.RecoveryItem) bool {
	return item.Metadata.RecoveryState == localcache.StatePreserved && item.Metadata.RemotePath != "" && len(dialog.ownerWindow.settings.Profiles) > 0
}

func (dialog *recoveryDialog) retryProfile(item localcache.RecoveryItem) (config.SavedProfile, error) {
	if selected := dialog.ownerWindow.selected; selected >= 0 && selected < len(dialog.ownerWindow.settings.Profiles) {
		return dialog.ownerWindow.settings.Profiles[selected], nil
	}
	for _, profile := range dialog.ownerWindow.settings.Profiles {
		if profile.ID == item.Metadata.ProfileID {
			return profile, nil
		}
	}
	return config.SavedProfile{}, errors.New("메인 창에서 원격 재시도에 사용할 연결 프로필을 선택하세요")
}

func (dialog *recoveryDialog) retrySelected() {
	if dialog.busy || dialog.selected < 0 || dialog.selected >= len(dialog.items) {
		return
	}
	item := dialog.items[dialog.selected]
	if !dialog.recoveryRetryable(item) {
		return
	}
	profile, err := dialog.retryProfile(item)
	if err != nil {
		alert(dialog.hwnd, err.Error())
		return
	}
	if profile.Profile.ReadOnly {
		alert(dialog.hwnd, "읽기 전용 프로필로는 보존 캐시를 원격 재시도할 수 없습니다")
		return
	}
	remotePath, err := remoterecovery.RelativePath(profile.Profile.RemotePath, item.Metadata.RemotePath)
	if err != nil {
		alert(dialog.hwnd, err.Error())
		return
	}
	secrets, err := dialog.ownerWindow.secrets(profile)
	if err != nil {
		alert(dialog.hwnd, err.Error())
		return
	}
	message := "보존 캐시를 원격 서버에 재시도할까요?\n\n프로필: " + profile.Profile.Name +
		"\n원격 경로: " + item.Metadata.RemotePath + "\n크기: " + formatByteSize(item.Metadata.Size) +
		"\n\n원격 파일이 있으면 크기와 수정 시각을 비교한 뒤 충돌 여부를 다시 묻습니다."
	if box(dialog.hwnd, message, 0x134) != 6 {
		return
	}
	dialog.beginRetry(dialog.selected, profile, secrets, remotePath, true)
}

func (dialog *recoveryDialog) beginRetry(index int, profile config.SavedProfile, secrets config.Secrets, target string, inspect bool) {
	if dialog.busy || index < 0 || index >= len(dialog.items) {
		return
	}
	dialog.busy = true
	dialog.updateDetails()
	call("EnableWindow", dialog.refreshButton, 0)
	call("EnableWindow", dialog.exportButton, 0)
	call("EnableWindow", dialog.deleteButton, 0)
	call("EnableWindow", dialog.settingsSave, 0)
	call("EnableWindow", dialog.retentionInput, 0)
	call("EnableWindow", dialog.fileLimitInput, 0)
	call("EnableWindow", dialog.totalLimitInput, 0)
	call("EnableWindow", dialog.closeButton, 0)
	item := dialog.items[index]
	go func() {
		result := recoveryRetryResult{itemIndex: index, target: target, profile: profile, secrets: secrets}
		ctx, cancel := context.WithTimeout(context.Background(), 5*time.Minute)
		defer cancel()
		backend, err := connection.OpenBackend(ctx, profile.Profile, secrets)
		if err == nil && inspect {
			result.state, result.entry, err = remoterecovery.Inspect(ctx, dialog.store, item, backend, target)
		}
		if err == nil && (!inspect || result.state == remoterecovery.RemoteMissing) {
			result.entry, err = remoterecovery.Upload(ctx, dialog.store, item, backend, target)
			result.uploaded = err == nil
		}
		if backend != nil {
			err = errors.Join(err, backend.Close())
		}
		result.err = err
		dialog.retryResults <- result
		call("PostMessageW", dialog.hwnd, wmRecoveryDone, 0, 0)
	}()
}

func (dialog *recoveryDialog) finishRetry(result recoveryRetryResult) {
	dialog.busy = false
	call("EnableWindow", dialog.refreshButton, 1)
	call("EnableWindow", dialog.settingsSave, 1)
	call("EnableWindow", dialog.retentionInput, 1)
	call("EnableWindow", dialog.fileLimitInput, 1)
	call("EnableWindow", dialog.totalLimitInput, 1)
	call("EnableWindow", dialog.closeButton, 1)
	dialog.updateDetails()
	if result.err != nil {
		alert(dialog.hwnd, result.err.Error()+"\n\n원본 캐시와 메타데이터는 그대로 보존했습니다.")
		return
	}
	if result.itemIndex < 0 || result.itemIndex >= len(dialog.items) {
		dialog.refresh()
		return
	}
	item := dialog.items[result.itemIndex]
	switch {
	case result.uploaded:
		dialog.offerDeleteAfterRetry(item, "원격 전송과 결과 크기 확인을 완료했습니다.")
	case result.state == remoterecovery.RemoteSame:
		dialog.offerDeleteAfterRetry(item, "원격 파일과 보존 캐시의 내용이 일치하여 업로드를 생략했습니다.")
	case result.state == remoterecovery.RemoteConflict:
		alternate := remoterecovery.AlternatePath(result.target, time.Now())
		message := "원격 파일이 보존 캐시와 다릅니다.\n\n원격 크기: " + formatByteSize(result.entry.Size) +
			"\n원격 수정 시각: " + formatRecoveryTime(result.entry.ModTime) +
			"\n로컬 크기: " + formatByteSize(item.Metadata.Size) +
			"\n로컬 수정 시각: " + formatRecoveryTime(item.Metadata.UpdatedAt) +
			"\n\n예: 기존 원격 파일 덮어쓰기\n아니요: 다른 이름으로 전송 (" + alternate + ")\n취소: 건너뛰기"
		choice := box(dialog.hwnd, message, 0x203)
		switch choice {
		case 6:
			dialog.beginRetry(result.itemIndex, result.profile, result.secrets, result.target, false)
		case 7:
			dialog.beginRetry(result.itemIndex, result.profile, result.secrets, alternate, true)
		}
	}
}

func (dialog *recoveryDialog) offerDeleteAfterRetry(item localcache.RecoveryItem, result string) {
	if dialog.ownerWindow.anyConnected() {
		box(dialog.hwnd, result+"\n\n연결된 드라이브가 있어 보존 캐시는 유지했습니다. 모든 드라이브를 해제한 뒤 선택 삭제할 수 있습니다.", 0x40)
		dialog.refresh()
		return
	}
	message := result + "\n\n보존 캐시를 지금 삭제할까요?\n아니요를 선택하면 캐시는 계속 남습니다."
	if box(dialog.hwnd, message, 0x124) == 6 {
		if err := dialog.store.Delete(item); err != nil {
			alert(dialog.hwnd, err.Error())
		}
	}
	dialog.refresh()
}

func (dialog *recoveryDialog) close() {
	if dialog.busy {
		box(dialog.hwnd, "원격 재시도가 끝날 때까지 복구 창을 닫을 수 없습니다.", 0x40)
		return
	}
	call("DestroyWindow", dialog.hwnd)
}

func formatRecoveryTime(value time.Time) string {
	if value.IsZero() {
		return "(없음)"
	}
	return value.Local().Format("2006-01-02 15:04:05")
}

func emptyValue(values ...string) string {
	for _, value := range values {
		if value != "" {
			return value
		}
	}
	return "(없음)"
}

func recoveryExportable(item localcache.RecoveryItem) bool {
	return item.Metadata.RecoveryState == localcache.StatePreserved || item.Metadata.RecoveryState == localcache.StateMissingMetadata
}

func recoveryDeletable(item localcache.RecoveryItem) bool {
	switch item.Metadata.RecoveryState {
	case localcache.StatePreserved, localcache.StateMissingMetadata, localcache.StateMissingStaging,
		localcache.StateInvalidMetadata, localcache.StateUnsafeStaging:
		return true
	default:
		return false
	}
}

func recoveryStateText(state localcache.RecoveryState) string {
	switch state {
	case localcache.StatePreserved:
		return "보존됨"
	case localcache.StateMissingMetadata:
		return "메타데이터 없음"
	case localcache.StateMissingStaging:
		return "캐시 파일 없음"
	case localcache.StateInvalidMetadata:
		return "메타데이터 오류"
	case localcache.StateUnsafeStaging:
		return "안전하지 않은 파일"
	default:
		return "알 수 없음"
	}
}

func recoveryReasonText(reason string) string {
	switch reason {
	case localcache.ReasonUploadFailed:
		return "업로드 실패"
	case localcache.ReasonForceDisconnect:
		return "사용자 승인 강제 해제"
	case "":
		return "(확인 불가)"
	default:
		return reason
	}
}

func recoveryProtocolText(protocol string) string {
	switch strings.ToLower(protocol) {
	case "sftp":
		return "SFTP"
	case "webdav":
		return "WebDAV"
	case "ftp":
		return "FTP"
	case "ftps":
		return "FTPS"
	case "":
		return "-"
	default:
		return protocol
	}
}

func formatByteSize(size int64) string {
	if size < 1024 {
		return fmt.Sprintf("%d B", size)
	}
	units := []string{"KB", "MB", "GB", "TB"}
	value := float64(size)
	for _, unit := range units {
		value /= 1024
		if value < 1024 || unit == units[len(units)-1] {
			return fmt.Sprintf("%.1f %s", value, unit)
		}
	}
	return fmt.Sprintf("%d B", size)
}

func recoverySuggestedName(item localcache.RecoveryItem) string {
	name := path.Base(strings.ReplaceAll(item.Metadata.RemotePath, "\\", "/"))
	if name == "." || name == "/" || name == "" {
		name = "DK-Drive 복구 파일.bin"
	}
	name = strings.Map(func(r rune) rune {
		if strings.ContainsRune(`<>:"/\|?*`, r) || r < 32 {
			return '_'
		}
		return r
	}, name)
	name = strings.TrimRight(name, ". ")
	if name == "" {
		return "DK-Drive 복구 파일.bin"
	}
	return name
}

func (dialog *recoveryDialog) exportSelected() {
	if dialog.selected < 0 || dialog.selected >= len(dialog.items) {
		return
	}
	item := dialog.items[dialog.selected]
	if !recoveryExportable(item) {
		return
	}
	destination, selected, err := chooseSaveFile(dialog.hwnd, "보존 캐시를 로컬 파일로 내보내기", recoverySuggestedName(item))
	if err != nil {
		alert(dialog.hwnd, err.Error())
		return
	}
	if !selected {
		return
	}
	if err := dialog.store.Export(item, destination); err != nil {
		alert(dialog.hwnd, err.Error()+"\n\n원본 캐시와 메타데이터는 그대로 보존했습니다.")
		return
	}
	box(dialog.hwnd, "로컬 파일로 내보냈습니다.\n\n"+destination+"\n\n원본 캐시는 삭제하지 않았습니다.", 0x40)
}

func (dialog *recoveryDialog) deleteSelected() {
	if dialog.selected < 0 || dialog.selected >= len(dialog.items) {
		return
	}
	if dialog.ownerWindow.anyConnected() {
		alert(dialog.hwnd, "연결된 드라이브가 있으면 복구 항목을 삭제할 수 없습니다. 모든 드라이브를 먼저 해제하세요.")
		return
	}
	item := dialog.items[dialog.selected]
	if !recoveryDeletable(item) {
		return
	}
	remotePath := emptyValue(item.Metadata.RemotePath)
	message := "선택한 보존 캐시 항목을 삭제할까요?\n\n원격 경로: " + remotePath +
		"\n로컬 캐시: " + item.Metadata.StagingPath +
		"\n크기: " + formatByteSize(item.Metadata.Size) +
		"\n\n로컬로 내보내지 않은 데이터가 영구 삭제되며 되돌릴 수 없습니다."
	if box(dialog.hwnd, message, 0x134) != 6 {
		return
	}
	if err := dialog.store.Delete(item); err != nil {
		dialog.refresh()
		alert(dialog.hwnd, err.Error())
		return
	}
	dialog.refresh()
	box(dialog.hwnd, "선택한 보존 캐시 항목을 삭제했습니다.", 0x40)
}

func (dialog *recoveryDialog) resize(width, height int32) {
	minimumWidth, minimumHeight := dialog.px(800), dialog.px(560)
	if width < minimumWidth || height < minimumHeight {
		return
	}
	margin := dialog.px(16)
	listTop := dialog.px(54)
	buttonHeight := dialog.px(30)
	buttonY := height - dialog.px(58)
	settingsY := buttonY - dialog.px(42)
	detailHeight := dialog.px(130)
	detailY := settingsY - dialog.px(16) - detailHeight
	listHeight := detailY - dialog.px(14) - listTop
	call("MoveWindow", dialog.summary, uintptr(margin), uintptr(dialog.px(10)), uintptr(width-2*margin), uintptr(dialog.px(40)), 1)
	call("MoveWindow", dialog.list, uintptr(margin), uintptr(listTop), uintptr(width-2*margin), uintptr(listHeight), 1)
	call("MoveWindow", dialog.detail, uintptr(margin), uintptr(detailY), uintptr(width-2*margin), uintptr(detailHeight), 1)
	call("MoveWindow", dialog.retentionLabel, uintptr(margin), uintptr(settingsY+dialog.px(2)), uintptr(dialog.px(94)), uintptr(dialog.px(24)), 1)
	call("MoveWindow", dialog.retentionInput, uintptr(dialog.px(110)), uintptr(settingsY), uintptr(dialog.px(58)), uintptr(dialog.px(24)), 1)
	call("MoveWindow", dialog.fileLimitLabel, uintptr(dialog.px(190)), uintptr(settingsY+dialog.px(2)), uintptr(dialog.px(110)), uintptr(dialog.px(24)), 1)
	call("MoveWindow", dialog.fileLimitInput, uintptr(dialog.px(300)), uintptr(settingsY), uintptr(dialog.px(70)), uintptr(dialog.px(24)), 1)
	call("MoveWindow", dialog.totalLimitLabel, uintptr(dialog.px(392)), uintptr(settingsY+dialog.px(2)), uintptr(dialog.px(100)), uintptr(dialog.px(24)), 1)
	call("MoveWindow", dialog.totalLimitInput, uintptr(dialog.px(492)), uintptr(settingsY), uintptr(dialog.px(70)), uintptr(dialog.px(24)), 1)
	call("MoveWindow", dialog.settingsSave, uintptr(dialog.px(580)), uintptr(settingsY-dialog.px(2)), uintptr(dialog.px(110)), uintptr(dialog.px(28)), 1)
	call("MoveWindow", dialog.refreshButton, uintptr(margin), uintptr(buttonY), uintptr(dialog.px(90)), uintptr(buttonHeight), 1)
	call("MoveWindow", dialog.folderButton, uintptr(dialog.px(114)), uintptr(buttonY), uintptr(dialog.px(110)), uintptr(buttonHeight), 1)
	call("MoveWindow", dialog.exportButton, uintptr(dialog.px(232)), uintptr(buttonY), uintptr(dialog.px(150)), uintptr(buttonHeight), 1)
	call("MoveWindow", dialog.retryButton, uintptr(dialog.px(390)), uintptr(buttonY), uintptr(dialog.px(110)), uintptr(buttonHeight), 1)
	call("MoveWindow", dialog.deleteButton, uintptr(dialog.px(508)), uintptr(buttonY), uintptr(dialog.px(110)), uintptr(buttonHeight), 1)
	call("MoveWindow", dialog.closeButton, uintptr(width-dialog.px(106)), uintptr(buttonY), uintptr(dialog.px(90)), uintptr(buttonHeight), 1)
}

func recoveryWndProc(h uintptr, msg uint32, wp, lp uintptr) uintptr {
	dialog := activeRecovery
	if dialog == nil || dialog.hwnd != h {
		return call("DefWindowProcW", h, uintptr(msg), wp, lp)
	}
	switch msg {
	case wmCommand:
		switch int(wp & 0xffff) {
		case idRecoveryRefresh:
			dialog.refresh()
		case idRecoveryFolder:
			if err := openFolder(dialog.store.Directory()); err != nil {
				alert(h, err.Error())
			}
		case idRecoveryExport:
			dialog.exportSelected()
		case idRecoveryRetry:
			dialog.retrySelected()
		case idRecoveryDelete:
			dialog.deleteSelected()
		case idRecoveryClose:
			dialog.close()
		case idRecoverySettingsSave:
			dialog.saveSettings()
		}
		return 0
	case wmRecoveryDone:
		dialog.finishRetry(<-dialog.retryResults)
		return 0
	case wmNotify:
		if lp != 0 {
			pointer := *(*unsafe.Pointer)(unsafe.Pointer(&lp))
			notification := (*notifyListView)(pointer)
			if notification.Header.WindowFrom == dialog.list && notification.Header.Code == lvnItemChanged && notification.Changed&lvifState != 0 && notification.NewState&lvisSelected != 0 && notification.Item >= 0 && int(notification.Item) < len(dialog.items) {
				dialog.selected = int(notification.Item)
				dialog.updateDetails()
			}
		}
		return 0
	case wmSize:
		dialog.resize(int32(lp&0xffff), int32((lp>>16)&0xffff))
		return 0
	case wmGetMinMaxInfo:
		if lp != 0 {
			pointer := *(*unsafe.Pointer)(unsafe.Pointer(&lp))
			limits := (*minMaxInfo)(pointer)
			limits.MinTrackSize = point{X: dialog.px(800), Y: dialog.px(560)}
			return 0
		}
	case wmClose:
		dialog.close()
		return 0
	case wmDestroy:
		dialog.syncOwner()
		if activeRecovery == dialog {
			activeRecovery = nil
		}
		return 0
	}
	return call("DefWindowProcW", h, uintptr(msg), wp, lp)
}
