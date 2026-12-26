#!/bin/bash
set -euo pipefail
if [ -n "${PICKCANVAS_VALIDATION_FILTER:-}" ]; then echo '선택 검사 설정을 해제한 뒤 전체 검증 빌드를 실행하십시오.' >&2; exit 2; fi
build_root="$(cd "$(dirname "$0")" && pwd)"
repo_root="$(cd "$build_root/.." && pwd)"
cross_root="$repo_root/src/PickCanvas"
cd "$cross_root"
runtime="${1:-osx-arm64}"
case "$runtime" in osx-arm64) arch=arm64;; osx-x64) arch=x86_64;; *) echo 'osx-arm64 또는 osx-x64를 지정하십시오.' >&2; exit 2;; esac
if [ "$(uname -s)" != Darwin ]; then echo '이 스크립트는 실제 macOS의 .app/helper 빌드 전용입니다. Windows cross-publish는 build.ps1을 사용하십시오.' >&2; exit 2; fi
mkdir -p "$repo_root/.tools"
dotnet_bin="${PICKCANVAS_DOTNET:-$repo_root/.tools/dotnet/dotnet}"
if [ ! -x "$dotnet_bin" ]; then echo 'PICKCANVAS_DOTNET 또는 .tools/dotnet/dotnet에 SDK 10.0.402가 필요합니다.' >&2; exit 2; fi
export DOTNET_ROOT="$(dirname "$dotnet_bin")" NUGET_PACKAGES="$repo_root/.tools/nuget" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
export DOTNET_CLI_HOME="$repo_root/.tools/dotnet-home" NUGET_HTTP_CACHE_PATH="$repo_root/.tools/nuget-http-cache" NUGET_PLUGINS_CACHE_PATH="$repo_root/.tools/nuget-plugins-cache" DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_NOLOGO=1
[ "$("$dotnet_bin" --version)" = 10.0.402 ] || { echo 'SDK 버전이 10.0.402와 다릅니다.' >&2; exit 2; }
version="$(sed -n 's:.*<Version>\([^<]*\)</Version>.*:\1:p' "$cross_root/PickCanvas.csproj" | head -1)"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[A-Za-z0-9.]+)?$ ]] || { echo '앱 버전을 확인하십시오.' >&2; exit 2; }
bundle_version="${version%%-*}"
[[ "$bundle_version" =~ ^[0-9]+(\.[0-9]+){0,2}$ ]] || { echo 'CFBundleVersion은 1~3개 숫자 구성의 프로젝트 버전이어야 합니다. 무시되는 네 번째 부분을 사용하지 않습니다.' >&2; exit 2; }
[ "$(find "$cross_root" -name PlatformIntegration.cs -not -path '*/obj/*' -not -path '*/bin/*' -not -path '*/dist/*' | wc -l | tr -d ' ')" = 1 ] || { echo '최종 플랫폼 연결 소스가 아직 없습니다.' >&2; exit 2; }
output="$repo_root/dist/$runtime/$version"
archive_name="PickCanvas-$version-$runtime-build1.zip"
case "${PICKCANVAS_MACOS_SIGNING:-auto}" in
  auto) ;;
  qa-ad-hoc) output="$output-qa-ad-hoc"; archive_name="PickCanvas-$version-$runtime-qa-ad-hoc-build1.zip";;
  *) echo 'PICKCANVAS_MACOS_SIGNING은 auto 또는 qa-ad-hoc만 사용할 수 있습니다.' >&2; exit 2;;
esac
[ ! -e "$output" ] && [ ! -e "$repo_root/dist/$archive_name" ] && [ ! -e "$repo_root/dist/$archive_name.sha256" ] || { echo '같은 버전 산출물을 덮어쓰지 않습니다.' >&2; exit 2; }
stage="$(mktemp -d "$repo_root/.tools/cross-macos-XXXXXX")"
cp -R "$build_root/macos-inspector" "$stage/Inspector"
"$dotnet_bin" build "$stage/Inspector/Inspector.csproj" -c Release --configfile "$cross_root/NuGet.Config" --nologo -v quiet
inspector="$stage/Inspector/bin/Release/net10.0/Inspector.dll"
"$dotnet_bin" "$inspector" inputs "$repo_root" > "$stage/inputs-before.json"
app="$stage/release/PickCanvas.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Helpers" "$app/Contents/Resources/runtime"
"$dotnet_bin" restore "$cross_root/PickCanvas.csproj" --locked-mode --configfile "$cross_root/NuGet.Config" -p:Configuration=Release -p:PickCanvasDevelopment=false -p:SelfContained=true -p:RuntimeFrameworkVersion=10.0.13
"$dotnet_bin" publish "$cross_root/PickCanvas.csproj" -c Release -r "$runtime" --self-contained true --no-restore -o "$app/Contents/Resources/runtime" -p:PickCanvasDevelopment=false -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugSymbols=false -p:DebugType=None -p:RuntimeFrameworkVersion=10.0.13
"$dotnet_bin" "$inspector" symbols "$repo_root" "$app/Contents/Resources/runtime"
host_template="$DOTNET_ROOT/packs/Microsoft.NETCore.App.Host.$runtime/10.0.13/runtimes/$runtime/native/apphost"
if [ ! -f "$host_template" ]; then host_template="$NUGET_PACKAGES/microsoft.netcore.app.host.$runtime/10.0.13/runtimes/$runtime/native/apphost"; fi
[ -f "$host_template" ] || { echo '고정 10.0.13 apphost template이 없습니다.' >&2; exit 2; }
"$dotnet_bin" "$inspector" apphost "$repo_root" "$host_template" "$app/Contents/MacOS/PickCanvas"
python3 - "$app/Contents/Resources/runtime/PickCanvas" <<'PY'
from pathlib import Path
import sys
Path(sys.argv[1]).unlink()
PY
cp -R "$cross_root/Licenses" "$app/Contents/Resources/Licenses"
mkdir -p "$app/Contents/Resources/docs"
for document in guide.md release-notes.md; do cp "$repo_root/docs/$document" "$app/Contents/Resources/docs/$document"; done
# 실제 게시 DLL의 비표시 회귀도 필수다. 사용자/일반 클립보드/실제 화면을 사용하는 opt-in은 빼고 실행한다.
env -u PICKCANVAS_CAPTURE_HELPER -u PICKCANVAS_MAC_CLIPBOARD_FIXTURE -u PICKCANVAS_MAC_CAPTURE_FIXTURE_RAW "$dotnet_bin" "$app/Contents/Resources/runtime/PickCanvas.dll" --self-test "$stage/contracts"
python3 - "$stage/contracts" "$app/Contents/Resources/runtime/PickCanvas.dll" "$stage/release/headless-contracts.json" <<'PY'
from pathlib import Path
import hashlib
import json
import sys
root, assembly, output = map(Path, sys.argv[1:])
fingerprint = hashlib.sha256(assembly.read_bytes()).hexdigest()
reports = []
runtime_guard = False
for name in ('core-validation.json', 'ui-checks.json', 'integration-checks.json', 'platform-capture-validation.json'):
    matches = list(root.rglob(name))
    if len(matches) != 1:
        sys.exit('필수 자체 검사 결과가 없어 게시를 차단했습니다: ' + name)
    data = json.loads(matches[0].read_text())
    if data.get('failed', data.get('fail', -1)) != 0 or data.get('assemblySHA256') != fingerprint:
        sys.exit('다른 DLL 또는 실패한 자체 검사라 게시를 차단했습니다: ' + name)
    reports.append({'suite': name, 'passed': data.get('passed', data.get('pass')), 'notRun': data.get('notRun', 0), 'sha256': hashlib.sha256(matches[0].read_bytes()).hexdigest()})
    runtime_guard |= any(c.get('name', '').startswith('Mac 캡처 커서 계약:') and c.get('status') == 'pass' for c in data.get('checks', []))
if not runtime_guard:
    sys.exit('옛/변조 helper 런타임 차단 회귀가 없어 게시를 차단했습니다.')
output.write_text(json.dumps({'status': 'pass', 'assemblySHA256': fingerprint, 'runtimeCursorGuard': True, 'reports': reports}, ensure_ascii=False, indent=2))
PY
xcrun swiftc -O -module-cache-path "${PICKCANVAS_SWIFT_MODULE_CACHE:-$stage/swift-module-cache}" -target "$arch-apple-macosx14.0" -o "$app/Contents/Helpers/pickcanvas-capture" "$cross_root/Platforms/MacOS/pickcanvas-capture.swift" -framework ScreenCaptureKit -framework AppKit
chmod 755 "$app/Contents/MacOS/PickCanvas" "$app/Contents/Helpers/pickcanvas-capture"
mkdir -p "$stage/AppIcon.iconset"
for size in 16 32 128 256 512; do sips -z "$size" "$size" "$repo_root/assets/icons/AppIcon.png" --out "$stage/AppIcon.iconset/icon_${size}x${size}.png" >/dev/null; double=$((size*2)); sips -z "$double" "$double" "$repo_root/assets/icons/AppIcon.png" --out "$stage/AppIcon.iconset/icon_${size}x${size}@2x.png" >/dev/null; done
iconutil -c icns "$stage/AppIcon.iconset" -o "$app/Contents/Resources/AppIcon.icns"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?><!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd"><plist version="1.0"><dict><key>CFBundleName</key><string>PickCanvas</string><key>CFBundleDisplayName</key><string>PickCanvas</string><key>CFBundleIdentifier</key><string>local.personal.PickCanvas.REA</string><key>PickCanvasChannel</key><string>production</string><key>CFBundleExecutable</key><string>PickCanvas</string><key>CFBundlePackageType</key><string>APPL</string><key>CFBundleShortVersionString</key><string>${version%%-*}</string><key>CFBundleVersion</key><string>$bundle_version</string><key>CFBundleIconFile</key><string>AppIcon.icns</string><key>LSMinimumSystemVersion</key><string>14.0</string><key>NSHighResolutionCapable</key><true/><key>UTExportedTypeDeclarations</key><array><dict><key>UTTypeIdentifier</key><string>local.personal.pickcanvas.document</string><key>UTTypeDescription</key><string>PickCanvas 편집 파일</string><key>UTTypeConformsTo</key><array><string>public.data</string><string>public.content</string></array><key>UTTypeTagSpecification</key><dict><key>public.filename-extension</key><array><string>pickcanvas</string></array></dict></dict></array><key>CFBundleDocumentTypes</key><array><dict><key>CFBundleTypeName</key><string>PickCanvas 편집 파일</string><key>CFBundleTypeRole</key><string>Editor</string><key>LSHandlerRank</key><string>Owner</string><key>CFBundleTypeIconFile</key><string>AppIcon.icns</string><key>LSItemContentTypes</key><array><string>local.personal.pickcanvas.document</string></array></dict><dict><key>CFBundleTypeName</key><string>이미지</string><key>CFBundleTypeRole</key><string>Editor</string><key>LSHandlerRank</key><string>Alternate</string><key>LSItemContentTypes</key><array><string>public.png</string><string>public.jpeg</string><string>org.webmproject.webp</string><string>public.tiff</string><string>com.microsoft.bmp</string><string>com.compuserve.gif</string><string>public.heic</string><string>public.heif</string></array></dict></array></dict></plist>
PLIST
plutil -lint "$app/Contents/Info.plist"
"$dotnet_bin" "$inspector" inputs "$repo_root" > "$stage/inputs-after.json"
cmp "$stage/inputs-before.json" "$stage/inputs-after.json" || { echo '빌드 중 입력이 바뀌었습니다. staging을 배포하지 않습니다.' >&2; exit 1; }
python3 - "$stage/inputs-before.json" "$app" "$version" "$runtime" "$repo_root" <<'PY'
import json
import os
from pathlib import Path
import re
import shlex
import subprocess
import sys

inputs, bundle, version, runtime, repo = sys.argv[1:]
app = Path(bundle)
qa_only = os.environ.get("PICKCANVAS_MACOS_SIGNING") == "qa-ad-hoc"
provenance = {"schema": 1, "version": version, "runtime": runtime, "sdk": "10.0.402", "qaOnly": qa_only, "inputs": json.loads(Path(inputs).read_text())}
(app / "Contents/Resources/build-inputs.json").write_text(json.dumps(provenance, indent=2))
directory = Path(os.environ.get("PICKCANVAS_SIGNING_DIR", str(Path.home() / "Library/Application Support/local.personal.PickCanvas.REA/DevelopmentSigning")))
identity_file = directory / "identity.json"
password = None

def run(arguments, timeout=30):
    try:
        result = subprocess.run(arguments, capture_output=True, text=True, timeout=timeout)
    except subprocess.TimeoutExpired:
        sys.exit("Mac 빌드 검증 도구가 시간 초과되어 중단했습니다.")
    if result.returncode:
        message = result.stderr or result.stdout
        if password:
            message = message.replace(password, "<비공개>")
        sys.exit("Mac 빌드 검증 실패: " + message)
    return result.stdout

signer = "-"
extra = []
mode = "ad-hoc"
if qa_only:
    mode = "explicit-qa-ad-hoc"
elif identity_file.exists():
    identity = json.loads(identity_file.read_text())
    signer = identity["sha1"]
    if not re.fullmatch(r"[0-9A-Fa-f]{40}", signer):
        sys.exit("전용 로컬 인증서 식별자가 올바르지 않습니다.")
    keychain = str(directory / identity["keychain"])
    password = (directory / "keychain-password").read_text()
    run(["/usr/bin/security", "unlock-keychain", "-p", password, keychain])
    extra = ["--keychain", keychain]
    mode = "dedicated-local-certificate"
elif directory.exists() or "PICKCANVAS_SIGNING_DIR" in os.environ:
    sys.exit("지정한 로컬 서명 설정을 찾을 수 없어 빌드를 중단했습니다.")

native = []
for path in app.rglob("*"):
    if not path.is_file() or path.is_symlink():
        continue
    with path.open("rb") as stream:
        magic = stream.read(4)
    if magic in (b"\xcf\xfa\xed\xfe", b"\xce\xfa\xed\xfe", b"\xfe\xed\xfa\xcf", b"\xfe\xed\xfa\xce", b"\xca\xfe\xba\xbe", b"\xbe\xba\xfe\xca", b"\xca\xfe\xba\xbf", b"\xbf\xba\xfe\xca"):
        native.append(path)
original_search_list = None
search_list_changed = False
pause = os.environ.get("PICKCANVAS_CURSOR_GATE_PAUSE", "")
if pause not in ("", "1"):
    sys.exit("PICKCANVAS_CURSOR_GATE_PAUSE는 1 또는 미설정만 허용합니다.")
if pause:
    print("CURSOR_GATE_READY: 컴파일·비표시 검사 완료. 실행 앱은 유지 중이며 서명·실기 게이트를 기다립니다.", flush=True)
    try:
        with open("/dev/tty") as gate_input:
            if gate_input.readline().strip() != "run-cursor-gate":
                sys.exit("실기 게이트 재개를 확인하지 못해 제작을 중단했습니다.")
    except OSError:
        sys.exit("실기 대기 모드는 입력 가능한 TTY가 필요합니다.")
try:
    if mode == "dedicated-local-certificate":
        original_search_list = shlex.split(run(["/usr/bin/security", "list-keychains", "-d", "user"]))
        if keychain not in original_search_list:
            search_list_changed = True
            run(["/usr/bin/security", "list-keychains", "-d", "user", "-s", *original_search_list, keychain])
    for path in sorted(native, key=lambda p: str(p)):
        identifier = "local.personal.PickCanvas.REA" if path.name == "PickCanvas" else "local.personal.PickCanvas.REA." + re.sub(r"[^A-Za-z0-9.-]", "-", path.name)
        run(["/usr/bin/codesign", "--force", "--sign", signer, *extra, "--timestamp=none", "--identifier", identifier, str(path)])
    gate_report = app.parent / "capture-cursor-gate.json"
    run([str(Path(repo) / "build/check-macos-cursor.sh"), str(app / "Contents/Helpers/pickcanvas-capture"), str(gate_report)], timeout=100)
    gate = json.loads(gate_report.read_text())
    if gate.get("status") != "pass" or gate.get("observed", {}).get("freezeGate", {}).get("status") != "pass":
        sys.exit("Native capture cursor gate failed")
    contract = {"schema": 1, "status": "pass", "contract": gate["observed"]["contract"], "frozenRegionContract": gate["observed"]["freezeGate"]["contract"], "helperSHA256": gate["helperSHA256"]}
    (app / "Contents/Resources/capture-cursor-contract.json").write_text(json.dumps(contract, indent=2))
    run(["/usr/bin/codesign", "--force", "--sign", signer, *extra, "--timestamp=none", "--identifier", "local.personal.PickCanvas.REA", str(app)])
    run(["/usr/bin/codesign", "--verify", "--deep", "--strict", str(app)])
finally:
    if search_list_changed:
        run(["/usr/bin/security", "list-keychains", "-d", "user", "-s", *original_search_list])
        if shlex.split(run(["/usr/bin/security", "list-keychains", "-d", "user"])) != original_search_list:
            sys.exit("키체인 검색 목록 원상복구를 확인하지 못해 빌드를 중단했습니다.")
report = {"mode": mode, "qaOnly": qa_only, "certificateSHA1": signer if signer != "-" else None, "nativeFilesSigned": len(native), "strictDeepVerification": "pass", "notarized": False, "distributionIdentity": False, "capturePermission": "not-run", "keychainSearchListChanged": search_list_changed, "keychainSearchListRestored": True}
(app.parent / "signing.json").write_text(json.dumps(report, indent=2))
print("최종 번들·helper·native library의 로컬 서명을 검증했습니다. 권한 실기는 별도입니다.")
if qa_only:
    print("명시적 ad-hoc 자체 검수 전용 번들입니다. 기존 앱 교체·권한 안정화·배포 완료를 뜻하지 않습니다.")
PY
"$dotnet_bin" "$inspector" manifest "$repo_root" "$stage/release" "$version" "$runtime" "$stage/inputs-before.json"
ditto -c -k --norsrc --noextattr --noqtn --keepParent "$app" "$stage/$archive_name"
"$dotnet_bin" "$inspector" manifest "$repo_root" "$stage/release" "$version" "$runtime" "$stage/inputs-before.json" "$stage/$archive_name"
"$dotnet_bin" "$inspector" move "$repo_root" "$stage/release" "$output"
"$dotnet_bin" "$inspector" copy "$repo_root" "$stage/$archive_name" "$repo_root/dist/$archive_name"
(cd "$repo_root/dist" && shasum -a 256 "$archive_name" > "$archive_name.sha256")
echo "Mac 앱/helper 컴파일과 .app/ZIP 내용을 확인했습니다: $output"
echo '비활성 자체 캡처 패널의 실제 OS 커서 게이트를 통과했습니다. 전체 앱 실행·권한·공증·물리 IME/포인터는 별도입니다.'
