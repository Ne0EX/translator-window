"""Both workers of the app without a model, for check-scripted-replay.py. The folder a copy lies in says which of the two it is,
and the width of a page which page it reads. Of that check, only this file speaks the worker protocol."""
import hashlib
import json
from pathlib import Path
import sys
import time

here = Path(__file__).resolve().parent
views = json.loads((here.parent / 'views.json').read_text(encoding='utf-8'))


def say(**reply):
    print(json.dumps(reply), flush=True)


def note(what, view, texts):
    with (here / 'asked.jsonl').open('a', encoding='utf-8') as asked:
        asked.write(json.dumps([what, view, texts]) + '\n')


def turned():
    return any('"trial.turn"' in log.read_text(encoding='utf-8') for log in (here.parent / 'run').glob('session-*.jsonl'))


def reader(request):
    if request.get('cancel'):
        return say(canceled=True)
    if request.get('warm'):
        return say(regions=[], reused=0)
    number = next(number for number, view in enumerate(views) if view['width'] == request['mapping']['width'])
    view, known = views[number], [row['text'] for row in request['known']]
    what = 'clean' if request.get('inpaintOnly') else 'look again' if known else 'read'
    note(what, number, known)
    if view.get('untilTurn'):   # the app has to turn while this page is still being read
        limit = time.monotonic() + 30
        while not turned() and time.monotonic() < limit:
            time.sleep(.02)
    texts = {'clean': known, 'look again': view.get('again')}.get(what, view['texts'])
    if texts is None:
        return say(error='The scripted reader fails on this look.')
    rows = [dict(x=x, y=y, width=width, height=height, vertical=False, textCompleteness='Complete', membershipEvidence='IndependentDetection',
                 membershipConfidence='Confirmed', needsPatch=True, letteringBounds=[x - 5, y - 5, width + 10, height + 10])
            for x, y, width, height in ([[row[side] for side in ('x', 'y', 'width', 'height')] for row in request['known']] or view['balloons'])]
    if request.get('progress') and what == 'read':
        say(detected=rows)
        for index, text in enumerate(texts):
            say(recognized=[dict(index=index, text=text)])
    say(regions=[{**row, 'text': text, 'patchMissing': 'not-produced'} for row, text in zip(rows, texts)],
        **({} if what == 'clean' else {'reused': sum(text in known for text in texts)}))


def translator(request):
    if not request['texts']:
        return say(translations=[], parallelism=4)   # the app only starts the worker
    proofs = []
    for text, blocks, scope in zip(request['texts'], request['blocks'], request['scopes']):
        note('translate', None, [text])
        source = ''.join(f'{len(part.encode())}:{part}' for part in [scope, *blocks])
        proofs.append(dict(sourceRevision=hashlib.sha256(source.encode()).hexdigest().upper(), configurationIdentity='A' * 64,
                           promptRevision='canonical-passage-v5', glossaryIdentity='none', finishReason='stop', mangaMode=True,
                           promptTokens=40, outputTokenLimit=128, contextTokenLimit=2048))
    # The log's filter lets Latin words through, so check-content-free.py has something to look for.
    say(translations=['คำแปลที่แต่งขึ้น made up for a test'] * len(proofs), canonical=proofs, activeConfigurationIdentity='A' * 64, parallelism=4)


sys.stdin.reconfigure(encoding='utf-8')
for line in sys.stdin:
    (reader if here.name == 'local-ocr' else translator)(json.loads(line))
