#!/bin/bash
set -euo pipefail
[ "$(uname -s)" = Darwin ] || { echo '실제 macOS에서 실행하십시오.' >&2; exit 2; }
if [ "$#" != 1 ] && { [ "$#" != 2 ] || [ "${2:-}" != --check-only ]; }; then
    echo '사용법: install-macos.sh <PickCanvas.app> [--check-only]' >&2; exit 2
fi
build_root="$(cd "$(dirname "$0")" && pwd)"
python3 - "$build_root" "$1" "${2:-}" <<'PY'
from pathlib import Path
import hashlib
import json
import os
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile

build_root, bundle, mode = Path(sys.argv[1]), Path(sys.argv[2]).resolve(), sys.argv[3]
repo = build_root.parent
if bundle.name != 'PickCanvas.app' or not bundle.is_dir():
    sys.exit('PickCanvas.app 번들을 지정하십시오.')
with (bundle / 'Contents/Info.plist').open('rb') as stream:
    info = plistlib.load(stream)
if (info.get('CFBundleIdentifier') != 'local.personal.PickCanvas.REA'
        or info.get('PickCanvasChannel') not in (None, 'production')
        or (bundle.parent / 'development-build.json').exists()):
    sys.exit('개발용 또는 다른 앱은 실사용 PickCanvas로 설치할 수 없습니다.')
manifest_path = bundle.parent / 'build-manifest.json'
manifest = json.loads(manifest_path.read_text())
if manifest.get('channel', 'production') != 'production':
    sys.exit('개발 채널 산출물은 실사용 앱으로 설치할 수 없습니다.')
gate = manifest.get('captureCursorGate', {})
helper = bundle / 'Contents/Helpers/pickcanvas-capture'
digest = lambda p: hashlib.sha256(p.read_bytes()).hexdigest()
if (manifest.get('schema', 0) < 4 or gate.get('status') != 'pass'
        or gate.get('observed', {}).get('freezeGate', {}).get('status') != 'pass'
        or gate.get('observed', {}).get('freezeGate', {}).get('contract') != 'mac-region-freeze-v1'
        or gate.get('helperSHA256') != digest(helper)
        or manifest.get('signing', {}).get('mode') != 'dedicated-local-certificate'):
    sys.exit('커서 게이트/정상 고정 서명/동일 helper 증거가 없어 설치를 차단했습니다.')
expected = {r['path']: r['sha256'] for r in manifest['files'] if r['path'].startswith('PickCanvas.app/')}
actual = {str(p.relative_to(bundle.parent)): digest(p) for p in bundle.rglob('*') if p.is_file()}
if not expected or actual != expected:
    sys.exit('번들 전체 해시가 빌드 기록과 달라 설치를 차단했습니다.')
subprocess.run(['/usr/bin/codesign', '--verify', '--deep', '--strict', str(bundle)], check=True)
identity_path = Path.home() / 'Library/Application Support/local.personal.PickCanvas.REA/DevelopmentSigning/identity.json'
identity = json.loads(identity_path.read_text())
signer = identity.get('sha1', '')
if not re.fullmatch(r'[0-9a-fA-F]{40}', signer):
    sys.exit('로컬 신뢰 인증서 식별자가 없어 설치를 차단했습니다.')
# 미서명 manifest의 mode 문자열로 인증서를 신뢰하지 않는다.
requirement = '=certificate leaf = H"' + signer + '"'
subprocess.run(['/usr/bin/codesign', '--verify', '--strict', '--test-requirement', requirement, str(bundle)], check=True)
subprocess.run(['/usr/bin/codesign', '--verify', '--strict', '--test-requirement', requirement, str(helper)], check=True)
running = subprocess.run(['/bin/ps', '-axo', 'pid=,comm='], check=True, capture_output=True, text=True).stdout.splitlines()
live = [line.strip() for line in running if line.strip().split(None, 1)[-1].endswith('/Contents/MacOS/PickCanvas')]
if live and mode != '--check-only':
    sys.exit('실행 중인 PickCanvas가 있어 설치를 차단했습니다. 사용자 문서를 처리하고 정상 종료한 뒤 다시 실행하십시오.')
report_dir = Path(tempfile.mkdtemp(prefix='install-cursor-', dir=repo / '.tools'))
subprocess.run([str(build_root / 'check-macos-cursor.sh'), str(helper), str(report_dir / 'cursor-gate.json')], check=True)
if mode == '--check-only':
    print('설치 전 서명·전체 해시·실제 커서 게이트 통과. 설치본은 변경하지 않았습니다.')
    sys.exit(0)
# 검사 뒤 새로 시작한 앱도 보호한다. 실행 앱을 강제 종료하는 옵션은 제공하지 않는다.
now = subprocess.run(['/bin/ps', '-axo', 'comm='], check=True, capture_output=True, text=True).stdout.splitlines()
if any(line.strip().endswith('/Contents/MacOS/PickCanvas') for line in now):
    sys.exit('검사 중 앱이 시작되어 설치를 차단했습니다.')
destination = Path('/Applications/PickCanvas.app')
stage = Path(tempfile.mkdtemp(prefix='.PickCanvas-install-', dir=destination.parent))
old = stage / 'previous.app'
try:
    staged = stage / 'PickCanvas.app'
    subprocess.run(['/usr/bin/ditto', str(bundle), str(staged)], check=True)
    subprocess.run(['/usr/bin/codesign', '--verify', '--deep', '--strict', str(staged)], check=True)
    copied = {str(p.relative_to(stage)): digest(p) for p in staged.rglob('*') if p.is_file()}
    if copied != expected:
        raise RuntimeError('설치 staging 해시 불일치')
    guard_dir = report_dir / 'guard'
    guard_dir.mkdir()
    shutil.copyfile(build_root / 'macos-install-guard.cs', guard_dir / 'Program.cs')
    (guard_dir / 'Guard.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>')
    dotnet = repo / '.tools/dotnet/dotnet'
    environment = dict(os.environ, DOTNET_ROOT=str(dotnet.parent), DOTNET_CLI_HOME=str(repo / '.tools/dotnet-home'), NUGET_PACKAGES=str(repo / '.tools/nuget'))
    subprocess.run([str(dotnet), 'build', str(guard_dir / 'Guard.csproj'), '-c', 'Release', '--configfile', str(repo / 'src/PickCanvas/NuGet.Config'), '--nologo'], env=environment, check=True)
    action = report_dir / 'replace.py'
    action.write_text('''from pathlib import Path
import os, shutil, subprocess, sys
stage, destination, backup = map(Path, sys.argv[1:])
old = stage / 'previous.app'
running = subprocess.run(['/bin/ps', '-axo', 'comm='], check=True, capture_output=True, text=True).stdout.splitlines()
if any(line.strip().endswith('/Contents/MacOS/PickCanvas') for line in running):
    sys.exit('실행 앱이 있어 최종 교체를 차단했습니다.')
if destination.exists():
    subprocess.run(['/usr/bin/ditto', '-c', '-k', '--keepParent', str(destination), str(backup)], check=True)
    running = subprocess.run(['/bin/ps', '-axo', 'comm='], check=True, capture_output=True, text=True).stdout.splitlines()
    if any(line.strip().endswith('/Contents/MacOS/PickCanvas') for line in running):
        sys.exit('백업 중 실행 앱이 관측되어 교체를 차단했습니다.')
    os.rename(destination, old)
try:
    os.rename(stage / 'PickCanvas.app', destination)
except OSError:
    if old.exists():
        os.rename(old, destination)
    raise
# 새 공통 앱과 같은 전역 mutex를 보유한 채 옛 staging 정리까지 끝낸다.
shutil.rmtree(stage)
''')
    subprocess.run([str(dotnet), str(guard_dir / 'bin/Release/net10.0/Guard.dll'), '/usr/bin/python3', str(action), str(stage), str(destination), str(report_dir / 'previous-app.zip')], env=environment, check=True)
finally:
    # 이 실행이 만든 staging만 정리하며 옛 앱 ZIP·사용자 프로필은 보존한다.
    if old.exists() and not destination.exists():
        print('정상 복원되지 않은 기존 앱 staging을 보존했습니다: ' + str(stage), file=sys.stderr)
    elif stage.exists():
        shutil.rmtree(stage)
print('게이트를 통과한 앱으로 설치했습니다: ' + manifest['version'])
print('설치 앱을 자동 실행하거나 사용자 설정·캡처를 변경하지 않았습니다.')
PY
