"""Runs complete processing for each scene manifest and tallies every intended passage's stage outcome.

Usage: python -I tests/chapter-report.py <out-dir> <scene.json>... (run inside tests/gpu-lane.ps1).
Writes <out-dir>/<scene-id>/ diagnostics and <out-dir>/chapter-report.json; prints a per-stage table.
"""

import collections
import json
from pathlib import Path
import subprocess
import sys

root = Path(__file__).resolve().parent.parent
replay = root / 'tests/replay/bin/Release/net10.0-windows10.0.19041.0/ReplayCheck.dll'
dotnet = next((path for path in [root / '.tools/dotnet10/dotnet.exe'] if path.exists()), root / '.tools/dotnet/dotnet.exe')  # dotnet10: see scripts/setup.ps1


def main():
    sys.stdout.reconfigure(encoding='utf-8')
    out = Path(sys.argv[1]).resolve()
    out.mkdir(parents=True, exist_ok=True)
    pages, totals = [], collections.Counter()
    for scene in map(Path, sys.argv[2:]):
        target = out / scene.stem
        target.mkdir(exist_ok=True)
        run = subprocess.run([str(dotnet), str(replay), '--processing', str(scene.resolve()), '--root', str(root),
                              '--diagnostics', str(target)], capture_output=True, text=True, encoding='utf-8', errors='replace')
        reports = [p for p in target.glob('*.json')]
        page = {'scene': scene.name, 'exit': run.returncode,
                'failure': next((line for line in (run.stdout + run.stderr).splitlines() if 'Exception' in line), None)}
        data = json.loads(reports[0].read_text(encoding='utf-8')) if reports else None
        if data and 'failureStage' not in data:
            page['stages'] = {s['id']: s['observedStage'] for s in data.get('stageOutcomes', [])}
            page['regions'] = [{'text': r['recognizedText'], 'thai': r['translation']} for r in data.get('regions', [])]
        else:   # a page that failed says nothing of its passages, and they still count
            page['stages'] = {p['id']: 'page-failed' for p in json.loads(scene.read_text(encoding='utf-8-sig')).get('intendedPassages') or ()}
        totals.update(page['stages'].values())
        pages.append(page)
        print(f"{scene.name}: exit {run.returncode} {collections.Counter(page.get('stages', {}).values())} {page['failure'] or ''}")
    (out / 'chapter-report.json').write_text(json.dumps({'pages': pages, 'totals': totals}, ensure_ascii=False, indent=1),
                                            encoding='utf-8')
    print('TOTAL', dict(totals))


if __name__ == '__main__':
    main()
