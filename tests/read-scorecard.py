"""Turns one live-qa.ps1 flow run into judge material and, once judged, a per-screen scorecard.

Usage: read-scorecard.py frames <run dir> [x,y,w,h]   -> <run>/judge/NN.png (source | translated) + manifest.json
       read-scorecard.py report <run dir>             -> <run>/judge/scorecard.md from manifest.json + scores.json
The crop (capture pixels) trims browser chrome so the judge sees only the page column; default is the whole capture.
scores.json is written by the judge: {"NN": {"coverage": 0-10, ..., "notes": "..."}}; see the live-read-qa skill.
"""
import datetime as dt
import glob
import json
import os
import pathlib
import statistics
import sys

import numpy as np
from PIL import Image

sys.path.insert(0, str(pathlib.Path(__file__).parent))
live_metrics = __import__('live-metrics')

DIMENSIONS = ('coverage', 'translation', 'fit', 'legibility', 'styling', 'cleanliness')


def frames(run, crop=None):
    judge = run / 'judge'
    judge.mkdir(exist_ok=True)
    views = live_metrics.summarize(run)['views']
    offset = dt.datetime.now().astimezone().utcoffset().total_seconds()
    exports = []
    # Progressive layers have no source/rendered pair to grade.
    for source in sorted(glob.glob(str(run / '*.source.png'))):
        name = os.path.basename(source)
        stamp = dt.datetime.strptime(name[:18], '%Y%m%d-%H%M%S%f')
        seconds = stamp.hour * 3600 + stamp.minute * 60 + stamp.second + stamp.microsecond / 1e6
        prefix = run / name.replace('.source.png', '')
        metadata = pathlib.Path(f'{prefix}.json')
        record = json.loads(metadata.read_text(encoding='utf-8-sig')) if metadata.exists() else {}
        exports.append((seconds, prefix, record))
    marks = [time for time, text in _view_starts(run, offset)]
    manifest, previous = [], None
    for index, view in enumerate(views):
        start, stop = marks[index], marks[index + 1] if index + 1 < len(marks) else float('inf')
        interval = [(prefix, record) for time, prefix, record in exports if start <= time < stop]
        selected = next(((prefix, record) for phase in ('complete', 'verified-partial')
                         for prefix, record in interval if record.get('phase') == phase
                         and pathlib.Path(f'{prefix}.rendered.png').exists()), None)
        entry = {'screen': f'{index:02d}', **{key: view[key] for key in ('first_caption_s', 'all_shown_s', 'complete_s', 'regions')}}
        if selected is None:
            entry['status'] = 'no-final-export' if interval else 'no-export'
        else:
            export, report = selected
            entry['phase'] = report['phase']
            source = Image.open(f'{export}.source.png').convert('RGB')
            rendered = Image.open(f'{export}.rendered.png').convert('RGB')
            box = (crop[0], crop[1], crop[0] + crop[2], crop[1] + crop[3]) if crop else (0, 0, *source.size)
            source, rendered = source.crop(box), rendered.crop(box)
            pixels = np.asarray(source.reduce(8), dtype=np.int16)
            # The end of a chapter keeps re-exporting the same page; judge it once.
            if previous is not None and pixels.shape == previous.shape and np.abs(pixels - previous).mean() < 2:
                entry['status'] = 'duplicate'
            else:
                entry['status'] = 'judge'
                height = 1400
                width = round(source.width * height / source.height)
                pair = Image.new('RGB', (width * 2 + 16, height), 'white')
                pair.paste(source.resize((width, height), Image.LANCZOS), (0, 0))
                pair.paste(rendered.resize((width, height), Image.LANCZOS), (width + 16, 0))
                pair.save(judge / f"{entry['screen']}.png")
                entry['blocks'] = [{'source': region['recognizedText'], 'thai': region['translation'],
                                    'cover': region['coverOutcome'], 'placement': region['placementOutcome'],
                                    'coverKind': region.get('coverKind'), 'coverReason': region.get('coverReason')}
                                   for region in report['regions']]
            previous = pixels
            entry['export'] = export.name
        manifest.append(entry)
    (judge / 'manifest.json').write_text(json.dumps(manifest, ensure_ascii=False, indent=1), encoding='utf-8')
    for entry in manifest:
        print(entry['screen'], entry['status'], entry.get('first_caption_s'), entry.get('all_shown_s'), len(entry.get('blocks', [])))


def _view_starts(run, offset):
    for line in (run / 'driver.log').read_text(encoding='utf-8-sig').splitlines():
        stamp, _, text = line.partition(' ')
        if text == 'started' or text.startswith(('key: ', 'flow: scroll ')):
            yield (live_metrics.utc_seconds(stamp) - offset) % 86400, text


def report(run):
    judge = run / 'judge'
    manifest = json.load(open(judge / 'manifest.json', encoding='utf-8'))
    scores = json.load(open(judge / 'scores.json', encoding='utf-8'))
    rows, overall = [], []
    lines = ['| screen | phase | first caption s | all-shown marker s | pipeline complete s | ' + ' | '.join(DIMENSIONS) + ' | overall | notes |',
             '|' + '---|' * (len(DIMENSIONS) + 7)]
    for entry in manifest:
        score = scores.get(entry['screen'])
        if entry['status'] != 'judge' or score is None:
            continue
        values = [score[key] for key in DIMENSIONS]
        mean = statistics.mean(values)
        overall.append(mean)
        rows.append(entry)
        lines.append(f"| {entry['screen']} | {entry.get('phase', 'unknown')} | {entry['first_caption_s']} | {entry['all_shown_s']} | {entry['complete_s']} | "
                     + ' | '.join(str(value) for value in values) + f" | {mean:.1f} | {score.get('notes', '')} |")
    judged = [entry for entry in manifest if entry['status'] == 'judge']
    subsequent = judged[1:]

    def median(key):
        values = [entry[key] for entry in subsequent if entry[key] is not None]
        value = round(statistics.median(values), 2) if values else None
        return f'{value} s (n={len(values)})'
    summary = [f"# Live reading scorecard: {run.name}", '',
               f"- Intervals: {len(manifest)}; judgeable: {len(judged)}; scored: {len(rows)}; unscored: {len(judged) - len(rows)}",
               f"- Duplicates: {sum(entry['status'] == 'duplicate' for entry in manifest)}; no export: {sum(entry['status'] == 'no-export' for entry in manifest)}; no final export: {sum(entry['status'] == 'no-final-export' for entry in manifest)}",
               f"- Judgeable phases: complete {sum(entry.get('phase') == 'complete' for entry in judged)}; verified-partial {sum(entry.get('phase') == 'verified-partial' for entry in judged)}; unknown {sum(entry.get('phase') not in ('complete', 'verified-partial') for entry in judged)}",
               f"- First judged interval: {judged[0]['screen'] if judged else None}; first caption: {judged[0]['first_caption_s'] if judged else None} s (model cold/warm state not inferred)",
               f"- Subsequent judged intervals ({len(subsequent)}): median first caption {median('first_caption_s')}, all-shown marker {median('all_shown_s')}, pipeline complete {median('complete_s')}",
               '- The all-shown marker requires equal nonzero region and translation counts; it does not establish correct or visibly complete translation.',
               f"- Overall: {statistics.mean(overall):.2f}/10" if overall else '- Overall: not scored',
               *[f"- {key}: {statistics.mean(scores[entry['screen']][key] for entry in rows):.2f}" for key in DIMENSIONS if rows],
               '', *lines]
    (judge / 'scorecard.md').write_text('\n'.join(summary) + '\n', encoding='utf-8')
    print('\n'.join(summary[:-len(lines)]))


if __name__ == '__main__':
    command, run = sys.argv[1], pathlib.Path(sys.argv[2])
    if command == 'frames':
        frames(run, tuple(map(int, sys.argv[3].split(','))) if len(sys.argv) > 3 else None)
    else:
        report(run)
