# DynaMate Windows 64비트 배포

## 배포 빌드

개발 PC에 .NET 10 SDK를 설치한 뒤 프로젝트 폴더에서 실행합니다.

```powershell
dotnet publish Dynamo.csproj -c Release -p:PublishProfile=WindowsX64
```

또는 아래 스크립트로 게시하고 결과 파일 목록·버전·SHA256을 확인합니다.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Publish-Release.ps1
```

Visual Studio에서는 폴더 게시 프로필 `WindowsX64`와 Release 구성을 선택합니다. 버전은 `Dynamo.csproj`의 `Version`을 사용하며 자동 증가하지 않습니다.

배포 프로필에만 다음 옵션을 적용합니다. 평소 `dotnet build -c Debug`와 F5 실행 설정은 유지됩니다.

| 옵션 | 값 |
|---|---|
| 대상 | `win-x64` |
| SelfContained | `true` (.NET/Windows Desktop 런타임 포함) |
| PublishSingleFile | `true` |
| IncludeNativeLibrariesForSelfExtract | `true` (SQLite 네이티브 DLL 포함) |
| PublishTrimmed | `false` |
| 배포 EXE | `DynaMate.exe` |
| 출력 폴더 | `publish\DynaMate-<Version>-win-x64\` |

네이티브 라이브러리는 첫 실행 시 사용자의 임시 폴더 `%TEMP%\.net` 아래로 추출될 수 있습니다. 이는 DB 저장 위치와 별개입니다. [Microsoft 단일 파일 배포 설명](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)

## 다른 PC에 복사할 파일

배포 결과는 아래 단일 파일입니다(`<Version>`은 `Dynamo.csproj`의 `Version`).

```text
publish\DynaMate-<Version>-win-x64\DynaMate.exe
```

**대상 PC에는 `DynaMate.exe` 하나를 복사합니다.** 소스, SDK, DLL, PDB, `bin`, `obj`는 필요하지 않습니다. 대상은 .NET 10에서 지원하는 Windows 64비트 PC이며 .NET 런타임을 따로 설치할 필요가 없습니다. EXE는 별도 설치 프로그램 없이 실행합니다.

입력·조회·Excel 내보내기에 필요한 라이브러리와 UI 리소스는 EXE에 포함됩니다. Excel 셀 복사·붙여넣기를 실제 Excel과 함께 시험하려면 해당 PC에 Excel이 있어야 합니다. `.xlsx` 내보내기는 앱에 포함된 ClosedXML을 사용합니다.

## 기존 데이터와 설정 보존

- 사용자 설정: `%LOCALAPPDATA%\TestDiary\settings.json` (DB 폴더의 **절대 경로**를 저장합니다)
- 설정 파일이 없는 최초 실행에서는 다음 순서로 DB 폴더를 정합니다.
  1. `<실행 폴더>\data\TestDiary.db`가 있으면 그 폴더를 사용합니다.
  2. 이전 버전 위치 `%LOCALAPPDATA%\TestDiary\Data\TestDiary.db`가 있으면 그 폴더에 다시 연결합니다(기존 데이터가 있는데 빈 DB를 만들지 않습니다).
  3. 둘 다 없으면 `<실행 폴더>\data`에 새 DB를 만듭니다(생성 확인 절차를 거칩니다).
  4. 실행 폴더에 쓸 수 없으면(예: `Program Files`) `%LOCALAPPDATA%\TestDiary\Data`를 대신 사용합니다.
- 한 번 연결에 성공하면 그 절대 경로가 `settings.json`에 저장되며, 이후에는 항상 저장된 경로를 사용합니다. 사용자가 지정한 DB도 같습니다.
- 현재 작업 폴더가 바뀌어도 저장된 경로를 사용합니다.
- **EXE만 다른 폴더로 옮기면** 저장된 경로(이전 `data` 위치)에 계속 연결됩니다. 새 위치의 `data`를 쓰려면 DB 폴더째 옮긴 뒤 설정 탭에서 **기존 DB 사용**으로 다시 지정하세요.
- **쓰기 권한이 없는 폴더에 설치하면** 기본 위치가 자동으로 `%LOCALAPPDATA%`로 대체됩니다. 설정 탭에서 쓸 수 있는 다른 폴더를 지정할 수도 있습니다.
- 게시 전 DB·SQLite 보조 파일·미완료 백업·`settings.json`을 번들 및 복사 대상에서 제외합니다. 기존 게시 폴더 파일도 자동 삭제하지 않습니다. 배포 스크립트는 EXE 외의 파일이 남아 있으면 배포 전 확인하도록 중단합니다.
- 새 PC에서는 해당 Windows 사용자의 설정과 DB를 사용합니다. 필요한 폴더·DB가 없다면 앱의 생성 확인 절차를 거칩니다.
- 기존 PC를 업데이트할 때 EXE만 교체합니다. 사용자 설정과 DB를 함께 덮어쓰지 않습니다.
- 기존 데이터를 다른 PC로 이전할 경우 검증된 DB 백업을 별도로 전달하고, 새 PC의 설정에서 **기존 DB 사용**으로 연결합니다. 이전 PC의 경로가 들어 있는 `settings.json`을 그대로 덮어쓰는 대신 새 PC에서 경로를 지정합니다.

## 대상 PC 점검표

운영 데이터 대신 **별도 테스트 DB와 테스트 폴더**를 사용합니다. 기본 DB가 이미 연결되어 있다면 수정 전에 테스트 DB로 전환했는지 확인합니다.

- [ ] .NET SDK/Desktop Runtime 설치 없이 EXE 실행, 메인 화면·아이콘·탭·버전 표시 확인
- [ ] 설정에서 현재 DB의 전체 경로 확인, 새 테스트 DB 생성 확인 절차 확인
- [ ] 문자·실수·날짜·체크박스 항목 추가, 행 저장 후 다시 조회하여 SQLite 네이티브 읽기·쓰기 확인
- [ ] 행 수정·저장·재조회와 프로그램 재실행 후 데이터 유지 확인
- [ ] 테스트 행 삭제·저장 후 다른 데이터가 유지되는지 확인
- [ ] EXE를 다른 폴더로 복사해 실행하고 DB 경로·기존 시험 기록·설정 유지 확인
- [ ] 다른 현재 작업 폴더에서 실행해 동일한 DB에 연결되는지 확인
- [ ] 조회 탭의 날짜·항목 검색, 정렬, 필터, 열 표시 수, 숫자 통계 확인
- [ ] 조회 수정 허용 OFF에서 직접 수정 차단, ON에서 수정·저장과 수정 이력 확인
- [ ] Excel에서 날짜·문자·숫자 여러 행/열을 복사해 작성 탭에 Ctrl+V, 저장 후 재조회 확인
- [ ] 잘못된 자료형 붙여넣기 시 전체 붙여넣기 차단 확인
- [ ] 조회 탭에서 여러 셀 Ctrl+C 후 Excel에 Ctrl+V, 값·열 순서 확인
- [ ] 검색·필터·정렬·표시 열을 적용해 `.xlsx` 내보내기, Excel에서 헤더·전체 행·날짜·숫자 형식 확인
- [ ] 인터넷 연결 없이 실행·조회·SQLite 저장·Excel 내보내기 확인

입력 제한 규칙용 스키마 설치는 기존 승인 절차를 유지하며 배포나 실행 시 임의로 운영 DB를 마이그레이션하지 않습니다. 새 DB에서 입력 규칙 기능까지 검증할 때는 승인된 마이그레이션 절차를 별도로 적용합니다.

개발 PC에서 자동 회귀 테스트를 실행할 수 있습니다. 테스트는 임시 DB를 사용합니다.

```powershell
dotnet run --project checks/Checks.csproj -c Release
```

다른 PC의 실제 OS·권한·백신·Excel 환경 검증은 해당 PC에서 위 점검표로 수행합니다.

## 개발 PC 검증 결과 (2026-10-24)

- Release 게시와 기존 Debug 빌드: 경고 0개, 오류 0개
- 최종 게시 폴더 파일: `DynaMate.exe` 1개 (152,232,546바이트), 제품 버전 `1.0.0`
- 강제로 게시 대상에 넣은 테스트 DB·WAL·`settings.json`이 EXE 번들 및 복사 대상에서 제외되는지 검증
- 번들 파일 목록에서 `e_sqlite3.dll` 포함 확인
- EXE를 다른 폴더로 복사하고 별도의 현재 작업 폴더로 실행해 메인 창 시작·정상 종료 확인
- 배포 EXE의 번들에서 로드한 `Microsoft.Data.Sqlite`와 임시 폴더에 추출된 네이티브 DLL로 별도 테스트 DB 쓰기·읽기·재열기·트랜잭션 롤백·무결성 검사 통과
- 기존 전체 자동 테스트 통과: 임시 DB CRUD·DB 경로 변경·설정 유지·조회·수정 이력·필터·통계·TSV·XLSX 등
- 별도의 숨김 Excel 인스턴스에서 테스트용 XLSX의 자료형·필터와 2×3 TSV 붙여넣기 확인
- 기존 사용자 DB와 설정 파일의 해시 보존 확인

배포 EXE의 네이티브 검사는 EXE를 수정하지 않는 외부 테스트 계측을 사용했고 테스트 DB는 `.tools/ReleaseAudit` 아래에 생성했습니다. 이 테스트 도구와 DB는 배포에 포함하지 않습니다. 별도 Windows PC에서의 실기 검증은 위 점검표로 남겨 두었습니다.
