# 빌드 안내

## 준비

- [.NET SDK 10.0.4xx](https://dotnet.microsoft.com/download/dotnet/10.0). 기준 버전은 `src/PickCanvas/global.json`에 있습니다.
- macOS 앱을 만들려면 Xcode 명령줄 도구(`xcode-select --install`)와 Python 3
- Windows 설치 파일을 만들려면 Windows PowerShell 5.1과 .NET Framework 4.8

Avalonia는 빌드할 때 자체 사용 통계를 보낼 수 있습니다. 원하지 않으면 `AVALONIA_TELEMETRY_OPTOUT=1`을 설정하십시오. 만들어진 앱에는 해당하지 않습니다.

## 실행

```sh
cd src/PickCanvas
dotnet run -c Release -p:PickCanvasDevelopment=true
```

`PickCanvasDevelopment=true`는 설정과 자료를 설치한 앱과 분리합니다. 이 방식에서는 캡처, 전역 단축키, 일반 클립보드를 사용하지 않습니다.

## 자체 검사

검사는 앱 안에 들어 있습니다. 창을 띄우지 않으며 사용자의 화면, 파일, 클립보드를 사용하지 않습니다.

```sh
cd src/PickCanvas
dotnet build -c Release
dotnet bin/Release/net10.0/PickCanvas.dll --self-test ../../artifacts/self-test
```

결과는 지정한 폴더에 저장됩니다. 결과에는 작업 폴더의 경로가 들어가므로 Git이 무시하는 `artifacts/`를 사용하십시오. `src/PickCanvas`나 `build` 아래에 만들면 결과 파일이 빌드 입력에 섞이거나 배포용 빌드가 중단될 수 있습니다. 실패가 있으면 종료 코드가 1입니다. 화면 검사만 골라 실행하려면 `PICKCANVAS_VALIDATION_FILTER`에 검사 이름의 일부를 쉼표로 구분하여 지정합니다.

실제 화면 캡처, 한글 입력기, 여러 모니터는 자체 검사로 확인할 수 없습니다. 관련 코드를 바꾸면 실제 기기에서 확인하십시오.

## 배포 파일

배포용 스크립트는 전역 SDK 대신 저장소의 `.tools/dotnet`에 있는 SDK 10.0.402를 사용합니다. 버전의 정본은 `src/PickCanvas/PickCanvas.csproj`이며, 결과는 `dist/`에 만듭니다. 같은 버전의 결과가 있으면 덮어쓰지 않고 중단합니다.

### macOS

```sh
curl -fsSL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
bash dotnet-install.sh --version 10.0.402 --install-dir .tools/dotnet
build/build-macos.sh osx-arm64   # Intel은 osx-x64
```

자체 검사와 함께 화면에 캡처 선택 창을 잠시 띄워 커서 표시를 확인합니다. 잠금을 해제한 상태에서 실행하고 끝날 때까지 마우스를 움직이지 마십시오.

| 환경 변수 | 용도 |
| --- | --- |
| `PICKCANVAS_DOTNET` | 다른 위치의 SDK 실행 파일 |
| `PICKCANVAS_SIGNING_DIR` | 로컬 서명 인증서 설정 폴더 |
| `PICKCANVAS_MACOS_SIGNING=qa-ad-hoc` | 인증서 없이 시험용으로 제작 |

빌드마다 서명이 달라지면 macOS가 화면 기록 권한을 다시 요청합니다.

### Windows

```powershell
Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile dotnet-install.ps1
.\dotnet-install.ps1 -Version 10.0.402 -InstallDir .tools\dotnet

build\build.ps1                       # 앱
build\package.ps1 -UseExistingBuild   # ZIP
build\installer.ps1                   # MSI
build\build-setup.ps1                 # 설치 EXE
```

### 버전

Windows 설치 프로그램은 버전의 앞 세 자리만 비교합니다. `2.1.0-preview.1`에서 `2.1.0`으로는 업그레이드할 수 없으므로, 배포할 때마다 앞 세 자리 중 하나를 올리십시오.

### 기록

`build-manifest.json`에는 입력 파일과 결과 파일의 SHA-256이 들어갑니다. 입력으로 기록할 범위는 `build/input-policy.json`에서 정합니다. 빌드 중에 입력이 바뀌면 결과를 만들지 않습니다.
