"""Both workers of the app without a model, for check-scripted-replay.py. The folder a copy lies in says which of the two it is,
and the width of a page which page it reads. Of that check, only this file speaks the worker protocol."""
import hashlib
import json
from pathlib import Path
import sys
import time

here = Path(__file__).resolve().parent
views = json.loads((here.parent / 'views.json').read_text(encoding='utf-8'))


def say(request, ev='result', **reply):
    print(json.dumps(dict(id=request['id'], ev=ev, **reply)), flush=True)


def note(what, view, texts):
    with (here / 'asked.jsonl').open('a', encoding='utf-8') as asked:
        asked.write(json.dumps([what, view, texts]) + '\n')


def turned():
    return any('"trial.turn"' in log.read_text(encoding='utf-8') for log in (here.parent / 'run').glob('session-*.jsonl'))


def reader(request):
    if request.get('warm'):
        return say(request, regions=[], reused=0)
    number = next((number for number, view in enumerate(views) if view['width'] == request['mapping']['width']), None)
    if number is None:   # the page the app rehearses with
        return say(request, regions=[], reused=0)
    view, known = views[number], [row['text'] for row in request['known']]
    what = 'clean' if request.get('inpaintOnly') else 'look again' if known else 'read'
    note(what, number, known)
    if view.get('untilTurn'):   # the app has to turn while this page is still being read
        limit = time.monotonic() + 30
        while not turned() and time.monotonic() < limit:
            time.sleep(.02)
    texts = {'clean': known, 'look again': view.get('again')}.get(what, view['texts'])
    if texts is None:
        return say(request, 'error', code='failed', message='The scripted reader fails on this look.')
    rows = [dict(x=x, y=y, width=width, height=height, vertical=False, textCompleteness='Complete', membershipEvidence='IndependentDetection',
                 membershipConfidence='Confirmed', needsPatch=True, letteringBounds=[x - 5, y - 5, width + 10, height + 10])
            for x, y, width, height in ([[row[side] for side in ('x', 'y', 'width', 'height')] for row in request['known']] or view['balloons'])]
    if request.get('progress') and what == 'read':
        say(request, 'progress', detected=rows)
        for index, text in enumerate(texts):
            say(request, 'progress', recognized=[dict(index=index, text=text)])
    say(request, regions=[{**row, 'text': text, 'patchMissing': 'not-produced'} for row, text in zip(rows, texts)],
        **({} if what == 'clean' else {'reused': sum(text in known for text in texts)}))


def translator(request):
    if request['op'] == 'start':
        return say(request, parallelism=4)
    note('translate', None, [request['text']])
    if any(request['text'] == view.get('refused') for view in views):
        return say(request, 'error', code='output_limit', message='The scripted translator gives this passage up.')
    source = ''.join(f'{len(part.encode())}:{part}' for part in [request['scope'], *request['blocks']])
    # The log's filter lets Latin words through, so check-content-free.py has something to look for.
    say(request, translation='คำแปลที่แต่งขึ้น made up for a test', parallelism=4, canonical=dict(
        sourceRevision=hashlib.sha256(source.encode()).hexdigest().upper(), configurationIdentity='A' * 64, promptRevision='canonical-passage-v5',
        glossaryIdentity='none', finishReason='stop', mangaMode=True, promptTokens=40, outputTokenLimit=128, contextTokenLimit=2048))


sys.stdin.reconfigure(encoding='utf-8')
for line in map(json.loads, sys.stdin):
    if line['op'] in ('read', 'translate', 'start'):   # by the time a cancel is read, everything before it has been answered
        (reader if here.name == 'local-ocr' else translator)(line)
