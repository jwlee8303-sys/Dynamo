# My Calculator — C# WPF

`D:\MyCalculator`의 Python/PySide6 프로그램을 C#과 WPF로 재현한 Windows 데스크톱 앱입니다. .NET 10 SDK가 필요합니다.

## 실행

Visual Studio에서 `Dynamo.slnx`를 열고 F5를 누르거나 다음 명령을 실행합니다.

```powershell
dotnet run --project Dynamo.csproj
```

## 기능

- 운동에너지, 초기속도, 등가관성중량, 제동거리, 감속도, 회전반경, 제동토크의 빈 항목 계산 및 연쇄 계산
- 원본과 동일한 단위 목록, 기본 단위, 소수점 설정과 반올림
- 지름 120인치 드럼 기준 RPM 표시
- 항목명 또는 결과 클릭 시 수식과 필요한 항목의 깜박임 표시
- 속도·압력·질량·길이·토크·에너지·온도 실시간 환산, 항목별 두 행
- 초기화, Enter 계산, 창 크기 표시, 작은 창에서 스크롤

계산할 항목은 비워 둡니다. 다이나모 입력을 수정하면 결과를 지우고, 계산하기 또는 Enter로 다시 계산합니다. 단위 및 소수점 변경은 자동 재계산합니다. 초기화는 입력과 결과를 지우며 선택 단위와 소수점 설정은 유지합니다. 원본처럼 다이나모의 계산 불가 항목은 별도 오류 패널 없이 표시됩니다.

## 검증 및 배포 빌드

```powershell
dotnet run --project checks/Checks.csproj
dotnet build Dynamo.csproj -c Release
```

실행 파일: `bin/Release/net10.0-windows/Dynamo.exe` (같은 폴더의 DLL 및 설정 파일과 함께 사용). Python 설치는 필요하지 않습니다. 실행 PC에 .NET 10 Desktop Runtime이 필요합니다.

`Calculator.cs`는 계산/환산 로직, `units.json`은 원본에서 가져온 단위 계수, `MainWindow.xaml`과 `MainWindow.xaml.cs`는 화면과 상호작용입니다. WPF 기본 컨트롤 특성에 따라 PySide6와 일부 테두리, 드롭다운, 창 크기 측정은 차이가 있습니다.
