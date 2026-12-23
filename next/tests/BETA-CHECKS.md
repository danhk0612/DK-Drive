# DK-Drive 1.0의 Windows 호스트 검사

저장소 루트에서 Windows x64 PowerShell 7, .NET 10 SDK와 WinFsp .NET 바인딩이 준비된 환경으로 실행한다.

```powershell
./next/scripts/verify-beta.ps1
```

[검사 스크립트](../scripts/verify-beta.ps1)는 Release 솔루션과 두 콜백 시험 프로젝트를 빌드한다. xUnit은 [검사 목록](beta-cases.csv)의 `Host` 메서드만 정확한 이름으로 선택한다. 각 메서드의 사례 수와 전체 성공 수를 TRX에서 확인한다. 결과는 `next/obj/verify-beta/` 아래에 남는다. WinFsp 시험은 `--no-mount`로만 실행하고 개발판 콜백 시험은 기본 검사와 24개 지정 옵션을 실행한다. 중단 복구 검사는 임시 폴더에서 시험용 자식 프로세스를 시작한다. 제품 GUI, 드라이브 마운트, NAS 접속은 수행하지 않는다.

## xUnit 687건의 분류

기준 커밋 `2245d94`의 592건에 제품의 기본 권한, 명시적 쓰기 연결 조건, 시험 코드 분리, 도구 검증 실패 처리 4건을 더해 596건을 실행한다. 보류 91건은 아래 다섯 그룹으로 나뉜다. 새 검사 추가나 기존 사례 수 변경 시 CSV의 그룹과 수를 검토한다. 인수 없는 전체 `dotnet test`는 호스트 검사 절차에 포함하지 않는다.

| 그룹 | 건수 | 검증 환경과 우선순위 |
|---|---:|---|
| UI · Dpi | 24 | VM에서 기본 배율과 주요 고배율의 드라이브 검색, 설정, 지문·복구 창을 확인한다. 미세한 배치 개선은 이후로 미룬다. |
| UI · Keyboard | 4 | VM에서 메인·설정·복구 창의 키보드 접근을 확인한다. |
| UI · PolicyFlow | 6 | VM에서 설정 저장과 복구 대기·재개 흐름을 확인한다. |
| UI · WindowsTests | 40 | VM에서 잘못된 설정, 자격 정보 수정, 복구, 미리보기와 연결 설정 전달을 확인한다. |
| Integration · Loopback | 17 | 격리 VM에서 rclone 시험 서버를 사용한다. SFTP 관련 기능과 연결·인증·장애 복구를 우선하고 WebDAV 쓰기 전용 실험은 후속으로 둔다. |

마지막 17건은 `LocalFact` 15건과 `DavConditionsFact` 2건이다. 일부는 임시 드라이브 문자와 별도 시험 서버를 사용한다. 실제 NAS 시험과 구분하며, 보안 차단 이력이 있는 사례는 검토 없이 일괄 실행하지 않는다. UI·통합 검사의 통과 여부와 실제 탐색기·설치 패키지 동작은 별도로 기록한다.

## VM 검사 결과

호스트에서 제외한 91건 중 UI 74건을 지정 VM에서 별도로 실행했다. [07~12 검증 기록](BETA-VM.md)에 수정 전후 결과와 실제 화면, NAS, 설치 시험을 구분했다. 나머지 Loopback 17건을 일괄 실행하지 않았다.

## CI 범위

[Windows 정식판 검사](../../.github/workflows/next-beta.yml)는 일회용 Windows 러너에서 저장소의 [WinFsp 고정 정보](../../internal/prerequisite/winfsp.json)와 SHA-256을 대조해 의존성을 준비한다. 위 호스트 검사와 ZIP·MSI 생성 및 정적 검사를 실행한다. 제품 설치와 공개 릴리스는 실행하지 않는다. 기존 Go 버전의 CI와 배포 절차는 별도다.
