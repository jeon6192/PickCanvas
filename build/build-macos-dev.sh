#!/bin/bash
set -euo pipefail
if [ -n "${PICKCANVAS_VALIDATION_FILTER:-}" ]; then echo '선택 검사 설정을 해제한 뒤 전체 검증 빌드를 실행하십시오.' >&2; exit 2; fi

# 개발 번들만 만든다. 설치·앱 실행·커서 실기·키체인/TCC 변경은 하지 않는다.
repo_root="$(cd "$(dirname "$0")/.." && pwd)"
runtime="${1:-osx-arm64}"
[ "$#" -le 1 ] || { echo '사용법: build/build-macos-dev.sh [osx-arm64|osx-x64]' >&2; exit 2; }
case "$runtime" in osx-arm64|osx-x64) ;; *) echo 'osx-arm64 또는 osx-x64를 지정하십시오.' >&2; exit 2;; esac
[ "$(uname -s)" = Darwin ] || { echo '실제 macOS에서 실행하십시오.' >&2; exit 2; }
for directory in "$repo_root/.tools" "$repo_root/dist" "$repo_root/dist/development" "$repo_root/dist/development/$runtime"; do
    [ ! -L "$directory" ] || { echo '개발 작업/출력 경로의 심볼릭 링크를 허용하지 않습니다.' >&2; exit 2; }
done
dotnet_bin="${PICKCANVAS_DOTNET:-$repo_root/.tools/dotnet/dotnet}"
[ -x "$dotnet_bin" ] || { echo 'PICKCANVAS_DOTNET 또는 .tools/dotnet/dotnet에 SDK 10.0.402가 필요합니다.' >&2; exit 2; }
mkdir -p "$repo_root/.tools"
stage="$(mktemp -d "$repo_root/.tools/macos-development-XXXXXX")"
export DOTNET_ROOT="$(cd "$(dirname "$dotnet_bin")" && pwd)"
export DOTNET_CLI_HOME="$stage/dotnet-home" NUGET_PACKAGES="$stage/nuget"
export NUGET_HTTP_CACHE_PATH="$stage/nuget-http" NUGET_PLUGINS_CACHE_PATH="$stage/nuget-plugins"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_NOLOGO=1
[ "$("$dotnet_bin" --version)" = 10.0.402 ] || { echo 'SDK 버전이 10.0.402와 다릅니다.' >&2; exit 2; }

# 같은 입력 정책으로 원본과 snapshot을 해시한다. obj/bin은 snapshot 아래에서만 생성한다.
cat > "$stage/snapshot-inputs.py" <<'PY'
from pathlib import Path
import hashlib
import json
import sys

repo, stage = map(Path, sys.argv[1:3])
verify = len(sys.argv) > 3
policy = json.loads((repo / 'build/input-policy.json').read_text())
files = set()

def relative_path(value):
    path = Path(value)
    if path.is_absolute() or '..' in path.parts:
        sys.exit('입력 정책에 저장소 밖 경로가 있습니다.')
    return path

def no_link(path):
    if path.is_symlink():
        sys.exit('빌드 입력 링크를 허용하지 않습니다: ' + str(path))

for rule in policy['roots']:
    root = repo / relative_path(rule['path'])
    for parent in (root, *root.relative_to(repo).parents):
        no_link(parent if parent.is_absolute() else repo / parent)
    pending = [root]
    while pending:
        directory = pending.pop()
        for path in directory.iterdir():
            no_link(path)
            if path.is_dir():
                if path.name not in rule['excludeDirectories']:
                    pending.append(path)
                continue
            relative = path.relative_to(root).as_posix()
            if path.suffix.lower() in rule['extensions'] or any(relative.startswith(p + '/') for p in rule['includeDirectories']):
                files.add(path)
for value in policy['files']:
    path = repo / relative_path(value)
    for parent in (path, *path.parents):
        if parent == repo:
            break
        no_link(parent)
    files.add(path)
records = []
for path in sorted(files):
    relative = path.relative_to(repo)
    data = path.read_bytes()
    if not verify:
        target = stage / 'snapshot' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
    records.append({'path': relative.as_posix(), 'sha256': hashlib.sha256(data).hexdigest(), 'bytes': len(data)})
if verify:
    if records != json.loads((stage / 'inputs.json').read_text()):
        sys.exit('빌드 중 입력 목록/해시가 바뀌었습니다. 개발 산출물을 게시하지 않습니다.')
else:
    (stage / 'inputs.json').write_text(json.dumps(records, indent=2))
PY
python3 "$stage/snapshot-inputs.py" "$repo_root" "$stage"

snapshot="$stage/snapshot"
cross_root="$snapshot/src/PickCanvas"
version="$(sed -n 's:.*<Version>\([^<]*\)</Version>.*:\1:p' "$cross_root/PickCanvas.csproj" | head -1)"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[A-Za-z0-9.]+)?$ ]] || { echo '앱 버전을 확인하십시오.' >&2; exit 2; }
output="$repo_root/dist/development/$runtime/$version-$(basename "$stage")"
[ ! -e "$output" ] || { echo '기존 개발 산출물을 덮어쓰지 않습니다.' >&2; exit 2; }
app="$stage/release/PickCanvas Dev.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources/runtime" "$stage/Inspector"
cat > "$stage/Inspector/Inspector.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>disable</Nullable></PropertyGroup><ItemGroup><Reference Include="Microsoft.NET.HostModel"><HintPath>$(MSBuildToolsPath)/Microsoft.NET.HostModel.dll</HintPath></Reference></ItemGroup></Project>
PROJECT
cat > "$stage/Inspector/Program.cs" <<'CSHARP'
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
// 앱을 로드/실행하지 않고 PE metadata만 읽는다.
using(var stream=File.OpenRead(args[0]))
using(var pe=new PEReader(stream))
{
    var reader=pe.GetMetadataReader();int channels=0;
    foreach(var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
    {
        var attribute=reader.GetCustomAttribute(handle);
        if(attribute.Constructor.Kind!=HandleKind.MemberReference)continue;
        var constructor=reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if(constructor.Parent.Kind!=HandleKind.TypeReference)continue;
        var type=reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
        if(reader.GetString(type.Namespace)!="System.Reflection"||reader.GetString(type.Name)!="AssemblyMetadataAttribute")continue;
        var value=reader.GetBlobReader(attribute.Value);
        if(value.ReadUInt16()!=1)throw new IOException("채널 metadata 형식 불일치");
        if(value.ReadSerializedString()!="PickCanvas.Channel")continue;
        if(value.ReadSerializedString()!="development")throw new IOException("개발 채널이 아닌 DLL");
        channels++;
    }
    if(channels!=1)throw new IOException("개발 채널 metadata 누락/중복");
}
Microsoft.NET.HostModel.AppHost.HostWriter.CreateAppHost(args[1],args[2],"../Resources/runtime/PickCanvas.dll");
CSHARP

"$dotnet_bin" build "$stage/Inspector/Inspector.csproj" -c Release --configfile "$cross_root/NuGet.Config" --nologo -v quiet
"$dotnet_bin" restore "$cross_root/PickCanvas.csproj" --locked-mode --configfile "$cross_root/NuGet.Config" -p:Configuration=Release -p:PickCanvasDevelopment=true -p:SelfContained=true -p:RuntimeFrameworkVersion=10.0.13
"$dotnet_bin" publish "$cross_root/PickCanvas.csproj" -c Release -r "$runtime" --self-contained true --no-restore -o "$app/Contents/Resources/runtime" -p:PickCanvasDevelopment=true -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugSymbols=false -p:DebugType=None -p:RuntimeFrameworkVersion=10.0.13
host_template="$DOTNET_ROOT/packs/Microsoft.NETCore.App.Host.$runtime/10.0.13/runtimes/$runtime/native/apphost"
if [ ! -f "$host_template" ]; then host_template="$NUGET_PACKAGES/microsoft.netcore.app.host.$runtime/10.0.13/runtimes/$runtime/native/apphost"; fi
[ -f "$host_template" ] || { echo '고정 10.0.13 apphost template이 없습니다.' >&2; exit 2; }
"$dotnet_bin" "$stage/Inspector/bin/Release/net10.0/Inspector.dll" "$app/Contents/Resources/runtime/PickCanvas.dll" "$host_template" "$app/Contents/MacOS/PickCanvas"
python3 - "$app/Contents/Resources/runtime" <<'PY'
from pathlib import Path
import sys
runtime = Path(sys.argv[1])
(runtime / 'PickCanvas').unlink()
for path in runtime.rglob('*.pdb'):
    path.unlink()
PY
chmod 755 "$app/Contents/MacOS/PickCanvas"
cp -R "$cross_root/Licenses" "$app/Contents/Resources/Licenses"
mkdir -p "$app/Contents/Resources/docs" "$stage/AppIcon.iconset"
for document in guide.md release-notes.md; do cp "$snapshot/docs/$document" "$app/Contents/Resources/docs/$document"; done
for size in 16 32 128 256 512; do
    sips -z "$size" "$size" "$snapshot/assets/icons/AppIcon.png" --out "$stage/AppIcon.iconset/icon_${size}x${size}.png" >/dev/null
    double=$((size*2)); sips -z "$double" "$double" "$snapshot/assets/icons/AppIcon.png" --out "$stage/AppIcon.iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$stage/AppIcon.iconset" -o "$app/Contents/Resources/AppIcon.icns"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?><!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd"><plist version="1.0"><dict><key>CFBundleName</key><string>PickCanvas Dev</string><key>CFBundleDisplayName</key><string>PickCanvas Dev</string><key>CFBundleIdentifier</key><string>local.personal.PickCanvas.Development</string><key>PickCanvasChannel</key><string>development</string><key>CFBundleExecutable</key><string>PickCanvas</string><key>CFBundlePackageType</key><string>APPL</string><key>CFBundleShortVersionString</key><string>${version%%-*}</string><key>CFBundleVersion</key><string>${version%%-*}</string><key>CFBundleIconFile</key><string>AppIcon.icns</string><key>LSMinimumSystemVersion</key><string>14.0</string><key>NSHighResolutionCapable</key><true/></dict></plist>
PLIST
plutil -lint "$app/Contents/Info.plist"
python3 "$stage/snapshot-inputs.py" "$repo_root" "$stage" verify

python3 - "$repo_root" "$stage" "$app" "$version" "$runtime" <<'PY'
from pathlib import Path
import hashlib
import json
import subprocess
import sys

repo, stage, app = map(Path, sys.argv[1:4])
version, runtime = sys.argv[4:]
inputs = json.loads((stage / 'inputs.json').read_text())
provenance = {'schema': 1, 'channel': 'development', 'developmentOnly': True, 'productionInstallerCompatible': False,
              'version': version, 'runtime': runtime, 'sdk': '10.0.402', 'signing': 'ad-hoc-development',
              'nativeHelperIncluded': False, 'osCaptureEnabledByDefault': False,
              'globalHotkeysEnabledByDefault': False, 'generalClipboardEnabledByDefault': False,
              'nativeCaptureCursor': 'not-run', 'headlessContracts': 'not-run', 'appExecution': 'not-run',
              'userDataIncluded': False, 'inputs': inputs}
(app / 'Contents/Resources/development-build-inputs.json').write_text(json.dumps(provenance, indent=2))
magic = {b'\xcf\xfa\xed\xfe', b'\xce\xfa\xed\xfe', b'\xfe\xed\xfa\xcf', b'\xfe\xed\xfa\xce',
         b'\xca\xfe\xba\xbe', b'\xbe\xba\xfe\xca', b'\xca\xfe\xba\xbf', b'\xbf\xba\xfe\xca'}
for path in sorted(app.rglob('*')):
    if path.is_file():
        with path.open('rb') as stream:
            native = stream.read(4) in magic
        if native:
            subprocess.run(['/usr/bin/codesign', '--force', '--sign', '-', '--timestamp=none', str(path)], check=True)
subprocess.run(['/usr/bin/codesign', '--force', '--sign', '-', '--timestamp=none', '--identifier', 'local.personal.PickCanvas.Development', str(app)], check=True)
subprocess.run(['/usr/bin/codesign', '--verify', '--deep', '--strict', str(app)], check=True)
# production build-manifest.json/signing.json/커서 통과 계약을 생성하지 않는다.
provenance['bundleSignature'] = 'ad-hoc-strict-verified'
provenance['assemblySHA256'] = hashlib.sha256((app / 'Contents/Resources/runtime/PickCanvas.dll').read_bytes()).hexdigest()
(stage / 'release/development-build.json').write_text(json.dumps(provenance, indent=2))
PY
mkdir -p "$(dirname "$output")"
# 기존 경로로 병합하지 않고 새 이름의 디렉터리로만 옮긴다.
python3 - "$stage/release" "$output" <<'PY'
from pathlib import Path
import sys
source, output = map(Path, sys.argv[1:])
if output.exists() or output.is_symlink():
    sys.exit('기존 개발 산출물을 덮어쓰지 않습니다.')
source.rename(output)
PY
echo "ad-hoc 개발 전용 번들을 만들었습니다: $output/PickCanvas Dev.app"
echo 'production 커서 게이트·자체 검사·앱 실행·권한 검증은 실시하지 않았습니다. production 설치/배포본으로 사용할 수 없습니다.'
