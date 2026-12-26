# 보안 정책

## 지원 버전

가장 최근에 배포한 버전만 보안 수정을 제공합니다.

## 취약점 제보

공개 이슈에 올리지 말고 GitHub의 [비공개 취약점 제보](https://github.com/jeon6192/PickCanvas/security/advisories/new)를 이용해 주십시오. 다음 내용을 함께 적어 주시면 확인에 도움이 됩니다.

- 앱 버전과 운영체제 버전
- 문제를 재현하는 순서
- 예상되는 영향
- 재현용 파일이 있다면, 개인정보가 없는 파일

제보자의 화면이나 문서가 담긴 파일은 보내지 마십시오.

## 특히 확인하고 싶은 영역

- 조작된 이미지나 `.pickcanvas` 파일을 열 때의 비정상 동작
- macOS 캡처 도우미와 앱 사이의 자료 전달
- 임시 파일과 복구본의 접근 권한
- 설치 프로그램의 권한 상승과 파일 교체

## 배포 파일 확인

배포 페이지의 SHA-256 값과 받은 파일을 대조하십시오.

```sh
shasum -a 256 PickCanvas-*.zip          # macOS
```

```powershell
Get-FileHash .\PickCanvas-*.exe         # Windows
```
