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
        exports.append((seconds, run / name.replace('.source.png', '')))
    marks = [time for time, text in _view_starts(run, offset)]
    manifest, previous = [], None
    for index, view in enumerate(views):
        start, stop = marks[index], marks[index + 1] if index + 1 < len(marks) else float('inf')
        export = next((prefix for time, prefix in exports if start <= time < stop), None)
        entry = {'screen': f'{index:02d}', **{key: view[key] for key in ('first_caption_s', 'all_shown_s', 'complete_s', 'regions')}}
        if export is None:
            entry['status'] = 'no-export'
        else:
            source = Image.open(f'{export}.source.png').convert('RGB')
            rendered = Image.open(f'{export}.rendered.png').convert('RGB')
            box = (crop[0], crop[1], crop[0] + crop[2], crop[1] + crop[3]) if crop else (0, 0, *source.size)
            source, rendered = source.crop(box), rendered.crop(box)
            pixels = np.asarray(source.reduce(8), dtype=np.int16)
            # The end of a chapter keeps re-exporting the same page; judge it once.
            if previous is not None and np.abs(pixels - previous).mean() < 2:
                entry['status'] = 'duplicate'
            else:
                entry['status'] = 'judge'
                height = 1400
                width = round(source.width * height / source.height)
                pair = Image.new('RGB', (width * 2 + 16, height), 'white')
                pair.paste(source.resize((width, height), Image.LANCZOS), (0, 0))
                pair.paste(rendered.resize((width, height), Image.LANCZOS), (width + 16, 0))
                pair.save(judge / f"{entry['screen']}.png")
                if os.path.exists(f'{export}.json'):
                    report = json.load(open(f'{export}.json', encoding='utf-8'))
                    entry['blocks'] = [{'source': region['recognizedText'], 'thai': region['translation'],
                                        'cover': region['coverOutcome'], 'placement': region['placementOutcome'],
                                        # A fallback square is an inpainting defect (BLACK); older exports lack the field.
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
    lines = ['| screen | first caption s | all shown s | ' + ' | '.join(DIMENSIONS) + ' | overall | notes |',
             '|' + '---|' * (len(DIMENSIONS) + 5)]
    for entry in manifest:
        score = scores.get(entry['screen'])
        if entry['status'] != 'judge' or score is None:
            continue
        values = [score[key] for key in DIMENSIONS]
        mean = statistics.mean(values)
        overall.append(mean)
        rows.append(entry)
        lines.append(f"| {entry['screen']} | {entry['first_caption_s']} | {entry['all_shown_s']} | "
                     + ' | '.join(str(value) for value in values) + f" | {mean:.1f} | {score.get('notes', '')} |")
    warm = [entry for entry in rows if entry['screen'] != '00']

    def median(key):
        values = [entry[key] for entry in warm if entry[key] is not None]
        return round(statistics.median(values), 2) if values else None
    summary = [f"# Live reading scorecard: {run.name}", '',
               f"- Screens judged: {len(rows)} (duplicates and screens without an export skipped)",
               f"- Cold start, first caption: {rows[0]['first_caption_s'] if rows else None} s",
               f"- Median after scroll: first caption {median('first_caption_s')} s, all bubbles shown {median('all_shown_s')} s",
               f"- Overall: {statistics.mean(overall):.2f}/10" if overall else '- Overall: not scored',
               *[f"- {key}: {statistics.mean(scores[entry['screen']][key] for entry in rows):.2f}" for key in DIMENSIONS if rows],
               '', *lines]
    (judge / 'scorecard.md').write_text('\n'.join(summary) + '\n', encoding='utf-8')
    print('\n'.join(summary[:6 + len(DIMENSIONS)]))


if __name__ == '__main__':
    command, run = sys.argv[1], pathlib.Path(sys.argv[2])
    if command == 'frames':
        frames(run, tuple(map(int, sys.argv[3].split(','))) if len(sys.argv) > 3 else None)
    else:
        report(run)
