#!/bin/bash
set -euo pipefail
# 실제 잠금 해제 GUI 세션이 필요하다. 실패/미실시/옛 helper를 통과로 바꾸는 옵션은 없다.
[ "$(uname -s)" = Darwin ] || { echo 'Mac 커서 게이트는 실제 macOS에서 실행하십시오.' >&2; exit 2; }
[ "$#" = 2 ] || { echo '사용법: check-macos-cursor.sh <helper> <새 JSON 경로>' >&2; exit 2; }
python3 - "$1" "$2" <<'PY'
from pathlib import Path
import datetime
import hashlib
import json
import subprocess
import sys
import uuid

helper, output = map(Path, sys.argv[1:])
if not helper.is_file() or helper.is_symlink() or output.exists():
    sys.exit('helper 파일 또는 새 게이트 기록 경로를 확인하십시오.')
if b'mac-region-cursor-v2' not in helper.read_bytes():
    sys.exit('커서 계약이 없는 옛 helper라 실행 전 차단했습니다.')
if b'mac-region-freeze-v1' not in helper.read_bytes():
    sys.exit('고정 원본 계약이 없는 옛 helper라 실행 전 차단했습니다.')
digest = lambda: hashlib.sha256(helper.read_bytes()).hexdigest()
before = digest()
freeze_nonce = str(uuid.uuid4())
freeze_names = ['fixed-source-after-scene-change', 'original-pixel-crop', 'retina-fractional-edges', 'negative-origin', 'snapshot-identity', 'invalid-crop-rejected', 'reservation-bounds', 'raw-roundtrip']
try:
    freeze_result = subprocess.run([str(helper.resolve()), 'freeze-gate', '--nonce', freeze_nonce], capture_output=True, text=True, timeout=10)
    freeze = json.loads(freeze_result.stdout)
    freeze_valid = (freeze_result.returncode == 0 and freeze.get('schema') == 1
                    and freeze.get('contract') == 'mac-region-freeze-v1' and freeze.get('nonce') == freeze_nonce
                    and freeze.get('status') == 'pass' and digest() == before
                    and [row.get('name') for row in freeze.get('checks', [])] == freeze_names
                    and all(row.get('pass') is True for row in freeze.get('checks', [])))
except (subprocess.TimeoutExpired, ValueError, TypeError, AttributeError):
    freeze = {'status': 'fail', 'checks': [], 'reason': '고정 원본 검사 응답 또는 실행 시간 오류'}
    freeze_valid = False
if not freeze_valid:
    output.parent.mkdir(parents=True, exist_ok=True)
    with output.open('x') as stream:
        json.dump({'schema': 1, 'status': 'fail', 'helperSHA256': before, 'observed': {'freezeGate': freeze}}, stream, ensure_ascii=False, indent=2)
    sys.exit('고정 원본 게이트 실패: GUI 실행·빌드·설치를 차단했습니다. ' + str(output))
names = ['initial-stationary', 'idle', 'move-after-reset', 'cursor-update-after-reset', 'down-after-reset', 'drag-after-reset', 'drag-idle', 'restored']
rounds = []
valid = True
for completion in ('confirm', 'cancel', 'fast-confirm', 'fast-cancel', 'queued-cancel'):
    # 생산 경로처럼 매 선택마다 새 helper 프로세스로 검사한다.
    nonce = str(uuid.uuid4())
    try:
        result = subprocess.run([str(helper.resolve()), 'cursor-gate', '--nonce', nonce, '--finish', completion, '--trace-region'], capture_output=True, text=True, timeout=15)
        try:
            observed = json.loads(result.stdout)
        except (ValueError, TypeError):
            reason = result.stderr.strip() or '검사 JSON 없음'
            environment_changed = result.returncode == 13 or any(s in reason for s in ('잠금', '포인터', '전경 앱', '콘솔 세션', 'GUI 세션'))
            observed = {'status': 'blocked' if environment_changed else 'fail', 'checks': [], 'reason': reason}
    except subprocess.TimeoutExpired:
        observed = {'status': 'blocked', 'checks': [], 'reason': '실제 커서 검사 시간 초과'}
        result = None
    rounds.append(observed)
    rows = observed.get('checks', [])
    safety = observed.get('safetyChecks', [])
    geometry = observed.get('panelGeometry', [])
    safety_names = ['closed-events-ignored', 'key-loss-no-reacquire', 'stale-session-isolated', 'panel-handoff-ignores-old-events', 'drag-owner-stays-on-start-panel', 'owned-monitor-handoff', 'publication-clock', 'completion-recheck', 'same-size-other-color-rejected']
    expected = 'cancel' if completion == 'queued-cancel' else completion.removeprefix('fast-')
    valid = (result is not None and result.returncode == 0 and observed.get('schema') == 1 and observed.get('contract') == 'mac-region-cursor-v2'
             and observed.get('nonce') == nonce and observed.get('status') == 'pass' and digest() == before
             and observed.get('environmentStable') is True
             and observed.get('productionPanels') is True and len(geometry) > 0
             and all(r.get('pass') is True and r.get('screenFrame') == r.get('panelFrame') for r in geometry)
             and observed.get('completion') == completion and observed.get('outcomes') == [expected])
    if completion.startswith('fast-') or completion == 'queued-cancel':
        fast = observed.get('fastChecks', [])
        fast_names = ['queued-before-ready', 'outcome-once', 'selection-preserved', 'session-released', 'cursor-restored', 'stale-update-ignored', 'ready-before-confirm']
        valid = (valid and [r.get('name') for r in fast] == fast_names and all(r.get('pass') is True for r in fast)
                 and observed.get('observationInjected') is (completion == 'queued-cancel'))
        if not valid:
            break
        continue
    probe = observed.get('bootstrapProbe', {})
    valid = (valid and [r.get('stage') for r in rows] == names
             and [r.get('name') for r in safety] == safety_names and all(r.get('pass') is True for r in safety)
             and probe.get('requestedMs') == 100 and isinstance(probe.get('customSystemCursor'), bool)
             and probe.get('state') in ('preparing', 'ready') and probe.get('observedMs', -1) >= 0
             and observed.get('preparationLimitMs') == 2000
             and 0 <= observed.get('firstAttemptMs', -1) <= observed.get('readyMs', -1)
             and observed['readyMs'] - observed['firstAttemptMs'] <= 2000)
    for row in rows:
        restoring = row.get('stage') == 'restored'
        valid = (valid and row.get('pass') is True and row.get('foregroundPreserved') is True
                 and row.get('trackingCursorUpdates') is True and row.get('pointerStable') is True
                 and row.get('panelMain') is False and row.get('customSystemCursor') is (not restoring)
                 and row.get('leaseActive') is (not restoring)
                 and row.get('panelKey') is (not restoring))
        if not restoring:
            valid = valid and row.get('leasePublished') is True and row.get('leaseUpdates', 0) > 0 and row.get('pointerInside') is True and row.get('mintPixels', 0) >= 20 and row.get('whitePixels', 0) >= 3
        else:
            valid = valid and row.get('restoredMatchesBaseline') is True
    if not valid:
        break
processes = [r.get('helperPID') if r.get('completion', '').startswith('fast-') or r.get('completion') == 'queued-cancel' else (r.get('checks') or [{}])[0].get('helperPID') for r in rounds]
valid = valid and len(rounds) == 5 and len(processes) == 5 and all(isinstance(pid, int) for pid in processes) and len(set(processes)) == 5
report = {'schema': 1, 'status': 'pass' if valid else ('blocked' if any(r.get('status') == 'blocked' for r in rounds) else 'fail'), 'helperSHA256': before,
          'createdUtc': datetime.datetime.now(datetime.timezone.utc).isoformat(), 'observed': {'contract': 'mac-region-cursor-v2', 'freezeGate': freeze, 'rounds': rounds}}
output.parent.mkdir(parents=True, exist_ok=True)
with output.open('x') as stream:
    json.dump(report, stream, ensure_ascii=False, indent=2)
if not valid:
    reason = '시험 조건 변경으로 차단' if report['status'] == 'blocked' else '기능 검사 실패'
    sys.exit('캡처 커서 게이트 ' + reason + ': 빌드·설치를 차단했습니다. ' + str(output))
print('새 helper 5회·준비 관측/제한·실제 커서16단계·빠른 선택/큐 취소21개·안전18개 통과: ' + before)
print('고정 원본·원크기 crop·예약·raw 회귀8개 통과: ' + before)
PY
