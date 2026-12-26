# 구조

PickCanvas는 하나의 [Avalonia](https://avaloniaui.net/) 프로젝트로 macOS와 Windows 앱을 만듭니다. 화면과 편집 기능은 두 운영체제가 함께 쓰고, 캡처·클립보드·전역 단축키만 운영체제별로 나눕니다.

```mermaid
flowchart TB
  subgraph UI["화면"]
    EW["EditorWindow<br/>탭 · 명령 · 저장"]
    CV["CanvasView<br/>그리기 · 선택 · 확대"]
    CT["Controls<br/>색상 · 글꼴 · 테마"]
  end
  subgraph CORE["편집 코어"]
    DOC["Core.cs<br/>문서 · 요소 · 픽셀 · 실행 취소"]
    IO["PageStore · ImageCodec<br/>파일 형식"]
  end
  subgraph OS["운영체제 연결"]
    CS["CaptureService<br/>요청 순서 · 보관 · 자동 복사"]
    MAC["MacOS<br/>Swift 캡처 도우미"]
    WIN["Windows<br/>Win32 API"]
  end
  EW --> CV --> DOC
  EW --> CT
  EW --> CS
  DOC --> IO
  CS --> MAC
  CS --> WIN
```

## 폴더

| 경로 | 내용 |
| --- | --- |
| `src/PickCanvas/Core.cs`, `ImageCodec.cs` | 문서 모델, 실행 취소, 파일 입출력 |
| `src/PickCanvas/Editor/` | 편집 창, 캔버스, 명령, 복구 |
| `src/PickCanvas/Controls/` | 색상 창, 글꼴 목록, 테마, 아이콘 |
| `src/PickCanvas/Platforms/` | 캡처 순서 관리와 운영체제별 구현 |
| `src/PickCanvas/Validation/` | 앱에 들어 있는 자체 검사 |
| `src/PickCanvas/Licenses/` | 라이브러리 라이선스 원문과 해시 |
| `assets/` | 글꼴, 아이콘, 아이콘 생성 코드 |
| `build/` | 앱·ZIP·MSI·설치 파일 제작 |

## 지켜야 하는 조건

사용자의 문서와 픽셀을 보호하는 규칙입니다. 변경하려면 이유를 먼저 의논하십시오.

### 문서와 픽셀

- 캔버스를 자르거나 넓힐 때, 선택한 픽셀을 옮길 때 다시 샘플링하지 않습니다.
- 한 번의 끌기는 실행 취소 한 단계입니다. 입력 중인 텍스트와 색상 미리보기는 확정하기 전까지 이력에 넣지 않습니다.
- `.pickcanvas` 파일에서 모르는 항목을 만나면 버리지 않고 그대로 다시 저장합니다. 실행 취소 이력은 저장하지 않습니다.
- 픽셀은 위에서 아래 순서의 premultiplied RGBA로 다룹니다.

### 저장과 복구

- 저장은 임시 파일을 완성한 뒤 대상 파일을 교체합니다. 실패하면 기존 파일을 유지합니다.
- 저장·붙여넣기·색상 변경처럼 오래 걸리는 작업은 시작한 탭에만 적용합니다. 그사이 다른 탭으로 옮겨도 대상이 바뀌지 않아야 합니다.
- 보관이나 저장에 실패한 캡처의 원본은 지우지 않습니다.

### 캡처와 클립보드

- 화면은 요청할 때 한 번만 가져옵니다. 계속 녹화하는 방식을 쓰지 않습니다.
- macOS 영역 캡처는 화면을 먼저 가져와 보여 주고, 그 그림에서 잘라냅니다. 마우스를 놓은 뒤 다시 촬영하지 않습니다.
- 요청은 최대 32개까지 순서대로 처리합니다. 먼저 시작한 복사가 끝나기 전에 다음 복사가 덮어쓰지 않습니다.
- 자동 복사, 자동 저장, 창 활성화는 서로 독립된 설정입니다.

### 앱 식별자

macOS 번들 ID `local.personal.PickCanvas.REA`와 운영체제별 자료 폴더는 이전 버전과의 호환을 위해 유지합니다. 바꾸면 기존 사용자의 설정, 캡처, 화면 기록 권한이 끊깁니다.

## 크기 제한

`ImageLimits`에서 관리합니다. 앱이 계산하는 작업량의 한도이며 실제 메모리 사용량을 보장하는 값은 아닙니다.

| 항목 | 한도 |
| --- | ---: |
| 이미지 한 변 | 12,000px |
| 문서 하나의 픽셀 자료 | 128MiB |
| `.pickcanvas` 파일 | 300MiB |
| 전체 작업량 | 512MiB |
| 전체 실행 취소 이력 | 256MiB |

메모리가 부족하면 오래된 이력부터 줄어듭니다.

## macOS 캡처 도우미

`pickcanvas-capture.swift`는 앱 안에 들어가는 별도 실행 파일입니다. ScreenCaptureKit 캡처, 영역 선택 화면, 클립보드 전달, HEIC 변환을 맡습니다. 앱은 도우미가 돌려준 크기·형식·길이를 확인한 뒤에만 결과를 사용합니다.
