import importlib.util
import json
from pathlib import Path
import tempfile
from unittest.mock import patch

from PIL import Image


spec = importlib.util.spec_from_file_location('read_scorecard', Path(__file__).with_name('read-scorecard.py'))
scorecard = importlib.util.module_from_spec(spec)
spec.loader.exec_module(scorecard)

with tempfile.TemporaryDirectory() as temporary:
    run = Path(temporary)

    def export(second, phase, color, rendered=True):
        stem = f'20261031-0000{second:02d}000'
        Image.new('RGB', (16, 16), color).save(run / f'{stem}.source.png')
        if rendered:
            Image.new('RGB', (16, 16), color).save(run / f'{stem}.rendered.png')
        (run / f'{stem}.json').write_text(json.dumps({'phase': phase, 'regions': []}), encoding='utf-8')
        return stem

    export(11, 'restored', 'black')
    export(12, 'verified-partial', 'red')
    complete = export(13, 'complete', 'white')
    export(14, 'complete', 'blue')
    partial = export(20, 'verified-partial', 'red')
    export(21, 'verified-partial', 'blue')
    export(30, 'restored', 'black')
    export(31, 'unknown', 'black')
    boundary = export(40, 'complete', 'blue')
    export(50, 'complete', 'blue')
    export(55, 'complete', 'green', rendered=False)
    missing_metadata = export(56, None, 'black')
    (run / f'{missing_metadata}.json').unlink()
    views = [dict(first_caption_s=index + 1, all_shown_s=None if index == 2 else index + 2,
                  complete_s=10 if index == 4 else None, regions=0) for index in range(7)]
    with patch.object(scorecard.live_metrics, 'summarize', return_value={'views': views}), \
            patch.object(scorecard, '_view_starts', return_value=[(second, 'started') for second in (0, 10, 20, 30, 40, 50, 55)]):
        scorecard.frames(run)
    manifest = json.loads((run / 'judge/manifest.json').read_text(encoding='utf-8'))
    assert [entry['status'] for entry in manifest] == ['no-export', 'judge', 'judge', 'no-final-export', 'judge', 'duplicate', 'no-final-export']
    assert [manifest[index]['export'] for index in (1, 2, 4)] == [complete, partial, boundary]
    assert [manifest[index]['phase'] for index in (1, 2, 4)] == ['complete', 'verified-partial', 'complete']
    (run / 'judge/scores.json').write_text(json.dumps({'01': dict.fromkeys(scorecard.DIMENSIONS, 8)}), encoding='utf-8')
    scorecard.report(run)
    report = (run / 'judge/scorecard.md').read_text(encoding='utf-8')
    assert 'Intervals: 7; judgeable: 3; scored: 1; unscored: 2' in report
    assert 'Duplicates: 1; no export: 1; no final export: 2' in report
    assert 'First judged interval: 01; first caption: 2 s' in report
    assert 'median first caption 4.0 s (n=2), all-shown marker 6 s (n=1), pipeline complete 10 s (n=1)' in report
    assert 'Cold start' not in report and 'Median after scroll' not in report

print('PASS: final-phase selection, partial/missing/duplicate coverage, boundaries and judged timing denominators')
