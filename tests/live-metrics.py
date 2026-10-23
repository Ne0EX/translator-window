"""Summarizes one live-qa.ps1 run: per-view caption latency, OCR passes, caption interruptions, memory and GPU.

Usage: live-metrics.py <live-qa out dir> [...]   Writes <dir>/live-metrics.json and prints one line per view.
"""
import csv
import datetime
import glob
import json
import pathlib
import statistics
import sys

SHOWN = ('render-progressive', 'render-complete')
INTERRUPTIONS = ('clear-', 'suspend-')


def utc_seconds(stamp):
    hours, minutes, seconds = stamp.split(':')
    return int(hours) * 3600 + int(minutes) * 60 + float(seconds)


def summarize(folder):
    folder = pathlib.Path(folder)
    offset = datetime.datetime.now().astimezone().utcoffset().total_seconds()
    marks = []
    for line in (folder / 'driver.log').read_text(encoding='utf-8-sig').splitlines():
        stamp, _, text = line.partition(' ')
        if text == 'started' or text.startswith(('key: ', 'flow: scroll ')) or text in ('stationary start', 'stationary end'):
            marks.append(((utc_seconds(stamp) - offset) % 86400, text))
        if text.startswith('stopped'):
            marks.append(((utc_seconds(stamp) - offset) % 86400, 'stopped'))
    events = []
    for trace in sorted(glob.glob(str(folder / 'flicker-trace-*.jsonl'))):
        for line in open(trace, encoding='utf-8'):
            event = json.loads(line)
            events.append((utc_seconds(event['utc'][11:23]), event['reason'], event))
    samples = []
    if (folder / 'metrics.csv').exists():
        for row in csv.DictReader(open(folder / 'metrics.csv', encoding='utf-8-sig')):
            try:
                samples.append((utc_seconds(row['utc']), {key: float(value) for key, value in row.items() if key != 'utc' and value}))
            except ValueError:
                continue
    starts = [(time, text) for time, text in marks if text == 'started' or text.startswith(('key: ', 'flow: scroll '))]
    end = next((time for time, text in marks if text == 'stopped'), events[-1][0] if events else 0)
    views = []
    for index, (start, label) in enumerate(starts):
        stop = starts[index + 1][0] if index + 1 < len(starts) else end
        inside = [(time, reason, event) for time, reason, event in events if start <= time < stop]
        first = next((time for time, reason, _ in inside if reason in SHOWN), None)
        complete = next((time for time, reason, _ in inside if reason == 'render-complete'), None)
        # Every recognized block has a caption on screen; render-complete lands later, after the settle check.
        all_shown = next((time for time, reason, event in inside if reason in SHOWN
                          and event['regionCount'] and event['translatedCount'] == event['regionCount']), None)
        restored = next((time for time, reason, _ in inside if reason == 'render-restored'), None)
        # The next key's navigation events land just before the driver logs the key; they belong to the next view.
        settled = [item for item in inside if complete is not None and complete < item[0] < stop - 0.6]
        window = [values for time, values in samples if start <= time < stop]
        views.append({
            'view': label,
            'seconds': round(stop - start, 1),
            'first_caption_s': None if first is None else round(first - start, 2),
            'all_shown_s': None if all_shown is None else round(all_shown - start, 2),
            'complete_s': None if complete is None else round(complete - start, 2),
            # Retained captions re-shown by frame similarity (scroll back, unchanged page) rather than new recognition.
            'restored_s': None if restored is None else round(restored - start, 2),
            'ocr_passes': sum(reason == 'inference-start' for _, reason, _ in inside),
            'rescans_after_complete': sum(reason == 'inference-start' for _, reason, _ in settled),
            'interruptions_after_complete': sum(reason.startswith(INTERRUPTIONS) and reason != 'clear-session-ended'
                                                for _, reason, _ in settled),
            'regions': max((event['regionCount'] for _, _, event in inside), default=0),
            'peak_total_mb': max((values.get('app_mb', 0) + values.get('translator_mb', 0) + values.get('ocr_mb', 0)
                                  for values in window), default=None),
            'mean_gpu_util': round(statistics.mean(values['gpu_util'] for values in window if 'gpu_util' in values), 1)
                             if any('gpu_util' in values for values in window) else None,
            'peak_gpu_mem_mb': max((values.get('gpu_mem_mb', 0) for values in window), default=None),
        })
    def median(key):
        values = [view[key] for view in views[1:] if view[key] is not None]
        return round(statistics.median(values), 2) if values else None
    report = {'run': folder.name, 'views': views, 'summary': {
        'views_with_new_captions': sum(view['first_caption_s'] is not None for view in views),
        'cold_first_caption_s': views[0]['first_caption_s'] if views else None,
        'median_first_caption_s': median('first_caption_s'), 'median_all_shown_s': median('all_shown_s'),
        'median_complete_s': median('complete_s'),
        'median_ocr_passes': median('ocr_passes'), 'total_rescans_after_complete': sum(view['rescans_after_complete'] for view in views),
        'total_interruptions_after_complete': sum(view['interruptions_after_complete'] for view in views),
        'peak_total_mb': max((view['peak_total_mb'] or 0 for view in views), default=None),
        'peak_gpu_mem_mb': max((view['peak_gpu_mem_mb'] or 0 for view in views), default=None),
        'mean_gpu_util': round(statistics.mean(view['mean_gpu_util'] for view in views if view['mean_gpu_util'] is not None), 1)
                         if any(view['mean_gpu_util'] is not None for view in views) else None}}
    (folder / 'live-metrics.json').write_text(json.dumps(report, indent=1), encoding='utf-8')
    return report


if __name__ == '__main__':
    for path in sys.argv[1:]:
        report = summarize(path)
        for view in report['views']:
            print(report['run'], json.dumps(view))
        print(report['run'], 'SUMMARY', json.dumps(report['summary']))
