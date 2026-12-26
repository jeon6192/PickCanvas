<div align="center">

<img src="assets/icons/AppIcon.png" width="112" alt="PickCanvas 아이콘">

# PickCanvas

**캡처하고, 표시하고, 바로 저장합니다.**<br>
화면 캡처와 이미지 편집을 한 창에서 끝내는 macOS · Windows용 데스크톱 앱입니다.

[![CI](https://github.com/jeon6192/PickCanvas/actions/workflows/ci.yml/badge.svg)](https://github.com/jeon6192/PickCanvas/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-1F7867)](LICENSE)
![Platforms](https://img.shields.io/badge/platform-macOS%20%7C%20Windows-303437)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

[다운로드](https://github.com/jeon6192/PickCanvas/releases) · [사용 가이드](docs/guide.md) · [변경 내용](docs/release-notes.md) · [English](README.en.md)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/hero-dark.png">
  <img src="docs/images/hero-light.png" width="100%" alt="캡처한 화면에 화살표, 글자, 형광펜 표시를 넣은 PickCanvas 편집 창">
</picture>

</div>

## 특징

<table>
  <tr>
    <td width="33%"><img src="docs/images/feature-start.png" alt="바로 시작 메뉴"></td>
    <td width="33%"><img src="docs/images/feature-annotate.png" alt="그래프에 넣은 글자와 화살표"></td>
    <td width="33%"><img src="docs/images/feature-elements.png" alt="문서 요소 목록"></td>
  </tr>
  <tr>
    <td valign="top"><b>단축키 한 번으로 캡처</b><br>영역 · 창 · 전체 화면을 캡처하면 새 탭에서 바로 열립니다. 자동 복사와 자동 저장도 켤 수 있습니다.</td>
    <td valign="top"><b>필요한 표시만 빠르게</b><br>글자, 화살표, 도형, 펜, 형광펜을 갖췄습니다. 기본색은 바탕 밝기에 맞춰 정해집니다.</td>
    <td valign="top"><b>언제든 다시 편집</b><br>넣은 표시는 바탕과 섞이지 않습니다. 편집 파일로 저장하면 나중에 다시 열어 옮기고, 고치고, 지울 수 있습니다.</td>
  </tr>
</table>

- **원본 화질 유지** — 캔버스를 자르거나 넓혀도 픽셀을 다시 계산하지 않습니다.
- **탭마다 따로** — 선택 상태와 실행 취소 이력을 문서별로 관리합니다.
- **작업 복구** — 앱이 예기치 않게 종료되면 다음 실행에서 저장하지 않은 문서를 되살립니다.
- **밝은 화면과 어두운 화면** — 시스템 설정을 따르거나 직접 고릅니다.
- **내 컴퓨터 안에서만** — 계정이 없고, 통계를 수집하지 않으며, 앱이 외부로 보내는 자료가 없습니다. [개인정보 안내](PRIVACY.md)

> 앱 화면은 현재 한국어로 제공합니다.

## 설치

[Releases](https://github.com/jeon6192/PickCanvas/releases)에서 운영체제에 맞는 파일을 받으십시오. .NET은 따로 설치하지 않아도 됩니다.

| 운영체제 | 요구 사항 | 현재 상태 |
| --- | --- | --- |
| macOS · Apple Silicon | macOS 14 이상 | 실제 기기에서 설치와 실행을 확인했습니다. |
| macOS · Intel | macOS 14 이상 | 소스에서 빌드할 수 있습니다. 실제 기기에서는 확인하지 않았습니다. |
| Windows · x64 | Windows 10 이상 | 자동 검사와 설치 파일 제작을 확인했습니다. 실제 기기에서는 확인하지 않았습니다. |

**macOS에서 처음 실행할 때**

1. ZIP의 압축을 풀고 `PickCanvas.app`을 응용 프로그램 폴더로 옮깁니다.
2. 앱을 한 번 엽니다. 아직 Apple 공증을 받지 않아 macOS가 실행을 막습니다.
3. 받은 파일의 SHA-256을 배포 페이지의 값과 대조한 뒤, **시스템 설정 → 개인정보 보호 및 보안**에서 **그래도 열기**를 누릅니다.
4. 화면을 캡처하려면 같은 화면의 **화면 및 시스템 오디오 녹음** 권한에서 PickCanvas를 허용합니다.

출처를 확인할 수 없는 파일이라면 허용하지 마십시오. 자세한 내용은 [Apple의 안내](https://support.apple.com/ko-kr/102445)를 참고하십시오.

## 빠른 시작

| 하려는 일 | macOS | Windows |
| --- | --- | --- |
| 영역 캡처 | <kbd>⇧</kbd> <kbd>⌘</kbd> <kbd>2</kbd> | <kbd>Ctrl</kbd> <kbd>Alt</kbd> <kbd>F9</kbd> |
| 파일 열기 | <kbd>⌘</kbd> <kbd>O</kbd> | <kbd>Ctrl</kbd> <kbd>O</kbd> |
| 이미지로 저장 | <kbd>⌘</kbd> <kbd>S</kbd> | <kbd>Ctrl</kbd> <kbd>S</kbd> |
| 편집 파일로 저장 | <kbd>⇧</kbd> <kbd>⌘</kbd> <kbd>S</kbd> | <kbd>Ctrl</kbd> <kbd>Shift</kbd> <kbd>S</kbd> |
| 글자 · 화살표 · 펜 · 형광펜 | <kbd>T</kbd> · <kbd>A</kbd> · <kbd>B</kbd> · <kbd>H</kbd> | 같음 |

캡처 단축키는 환경설정에서 바꿀 수 있습니다. 전체 목록은 [사용 가이드](docs/guide.md#단축키)에 있습니다.

## 지원 형식

| 형식 | 열기 | 저장 | 참고 |
| --- | :---: | :---: | --- |
| `.pickcanvas` | ● | ● | 넣은 표시를 그대로 보존하는 편집 파일 |
| PNG · TIFF | ● | ● | 투명 영역 유지 |
| WebP | ● | ● | 품질 100%는 무손실. 움직이는 WebP는 첫 장면만 열림 |
| JPEG (`.jpg` `.jpeg` `.jfif`) | ● | ● | 사진 방향 자동 보정 |
| BMP · GIF | ● | ● | 움직이는 GIF는 첫 장면만 열림 |
| HEIC · HEIF | macOS | HEIC, macOS | 운영체제의 변환 기능 사용 |

## 소스에서 빌드

[.NET SDK 10.0.4xx](https://dotnet.microsoft.com/download/dotnet/10.0)가 필요합니다.

```sh
git clone https://github.com/jeon6192/PickCanvas.git
cd PickCanvas/src/PickCanvas
dotnet run -c Release -p:PickCanvasDevelopment=true
```

이 명령은 설치한 앱과 설정을 나누어 쓰는 개발용으로 실행하며, 캡처와 전역 단축키는 꺼져 있습니다. 캡처까지 포함한 앱을 만드는 방법, 검사 실행, 배포 파일 제작은 [빌드 안내](docs/building.md)를 참고하십시오.

## 문서

| 문서 | 내용 |
| --- | --- |
| [사용 가이드](docs/guide.md) | 기능, 저장 형식, 단축키 |
| [구조](docs/architecture.md) | 코드 구성과 반드시 지켜야 하는 조건 |
| [디자인](docs/design.md) | 색, 모서리, 선택 표시의 기준 |
| [빌드 안내](docs/building.md) | 빌드, 검사, 배포 파일 제작 |

## 참여

버그 제보와 기능 제안은 [Issues](https://github.com/jeon6192/PickCanvas/issues)에 남겨 주십시오. 코드를 보내기 전에 [기여 안내](CONTRIBUTING.md)를 읽어 주십시오. 보안 취약점은 공개 이슈 대신 [보안 정책](SECURITY.md)에 있는 방법으로 알려 주십시오.

## 라이선스

PickCanvas의 소스는 [MIT 라이선스](LICENSE)로 배포합니다. 함께 배포하는 글꼴과 라이브러리에는 각각의 라이선스가 적용됩니다. 목록은 [외부 구성 요소 고지](THIRD_PARTY_NOTICES.md)에 있습니다.

<sub>macOS와 Finder는 Apple Inc.의 상표이고 Windows는 Microsoft 그룹의 상표입니다. PickCanvas는 두 회사와 관련이 없습니다.</sub>
