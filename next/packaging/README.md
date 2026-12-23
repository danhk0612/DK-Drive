# DK-Drive v1.1.0 패키지

Windows 11 x64, PowerShell 7 x64, .NET 10 SDK, WinFsp 빌드 참조가 필요하다.
저장소 루트에서 실행한다. 기존 결과를 보존하려면 새 출력 폴더를 지정한다.

```powershell
pwsh -NoProfile -File next/packaging/package.ps1 -OutputDirectory next/obj/release-package
```

기본 출력 폴더도 `next/obj/release-package`다. 파일이 있으면 덮어쓰지 않는다.
중간 파일은 매번 `next/obj/pack-<GUID>` 아래에 분리한다.

- `DK-Drive-v1.1.0-win-x64.zip`
- `DK-Drive-v1.1.0-win-x64-setup.msi`
- `SHA256SUMS.txt`

## 구성과 확인

제품 프로젝트만 Release로 게시한다. 실행 파일 버전·아키텍처, .NET Desktop 구성과 종속 DLL 목록을 확인한다.
앱, 런타임 설정, 허용된 라이브러리, 사용 안내, 라이선스만 새 폴더에 복사한다.
루트 MIT 고지문, .NET SDK의 앱 호스트 고지문, NuGet 패키지의 라이선스와 제3자 고지문을 포함한다.
SSH.NET은 패키지의 MIT 표기와 저작권을 확인해 MIT 전문을 넣는다.
WinFsp DLL이나 드라이버, .NET 런타임, rclone, 시험 코드와 사용자 데이터는 포함하지 않는다.
필수 구성 요소 준비 방법은 [사용 안내](START-HERE.txt)에 있다.

Windows 기본 제공 Windows Installer API와 MakeCab으로 현재 사용자용 MSI를 만든다.
사용자 지정 실행 동작이나 설치 직후 자동 실행은 없다.
설치 대상은 기존 `%LOCALAPPDATA%\Programs\DK-Drive 1`이며 사용자 시작 메뉴에 `DK-Drive` 바로가기를 등록한다.
기존 v0.9.3 설치 폴더와 앱 설정 폴더는 설치·제거 대상에 넣지 않는다.
같은 사용자의 v1.0.0 MSI를 교체하기 위해 정식판 UpgradeCode와 설치 경로, 구성 요소 식별자를 유지하고 ProductCode를 바꾼다.
[Upgrade 테이블](https://learn.microsoft.com/en-us/windows/win32/msi/upgrade-table)에서 v1.0.0 이상 v1.1.0 미만만 교체 대상으로 찾는다.
더 높은 버전이 설치돼 있으면 새 설치를 차단한다. [기존 제품 제거](https://learn.microsoft.com/en-us/windows/win32/msi/removeexistingproducts-action)는 설치 초기화 직후 파일 처리 전에 수행한다.

시작 메뉴와 설치된 앱에는 제품 아이콘을 사용한다. [Windows Installer 아이콘 형식](https://learn.microsoft.com/en-us/windows/win32/msi/icon-table)에 맞춰 EXE 리소스를 별도 Icon 스트림에 저장한다.
패키징할 때 원본 ICO의 각 크기별 이미지가 제품 EXE에 포함됐는지 검사하고 MSI의 제품 등록·업그레이드·설치 조건·바로가기·아이콘 스트림을 다시 확인한다.

ZIP과 MSI에 넣은 원본 CAB를 각각 풀어 모든 파일의 SHA-256을 게시 대상과 대조한다.
생성한 MSI는 읽기 전용으로 다시 열어 x64 및 권한 플래그, 파일 목록, 작업 순서와 내장 CAB 길이를 검사한다.
이 과정에서 설치하거나 제품을 실행하지 않는다. 코드 서명, Git 태그 생성과 공개 업로드도 수행하지 않는다.

## 공개 전 VM 검수

1. 실제 배포할 ZIP과 MSI의 해시를 확인한다. 필수 구성 요소가 없을 때 안내와 준비 후 첫 실행을 검수한다.
2. ZIP을 새 폴더에 풀고 실행한다. 종료 후 MSI 설치, 시작 메뉴 실행과 Windows 설정의 제거 동작을 확인한다.
3. 별도 시험에서는 v1.0.0 MSI를 설치한 뒤 앱을 종료하고 같은 계정에서 v1.1.0으로 업그레이드한다. 이전 MSI 등록과 `DK-Drive 1` 바로가기가 사라졌는지, 새 바로가기와 설치된 앱의 이름·아이콘, 실제 실행 경로, 제거 후 상태를 확인한다. v0.9.3과 설정·캐시·복구 자료 보존을 확인한다. 동일한 드라이브 문자를 동시에 사용하지 않는다.
4. 검수한 패키지와 해시 목록을 함께 인계한다. 다시 빌드하면 MSI 패키지 식별자 등으로 해시가 달라질 수 있다.
