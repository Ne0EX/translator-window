# Model-free deferred-worker protocol used by tests/unreadable/CleaningTransportChecks.cs.
import json
import pathlib
import sys

folder = pathlib.Path(sys.argv[sys.argv.index('--model') + 1]).parent
for line in sys.stdin:
    request = json.loads(line)
    if request['op'] == 'cancel':
        continue  # Every request has been answered before the next line is read, and an ended one is not cancelled.
    with (folder / 'requests.jsonl').open('a', encoding='utf-8') as log:
        log.write(json.dumps(request) + '\n')
    assert request.get('inpaintOnly') and request.get('inpaint')
    rows = []
    for known in request['known']:
        row = {key: value for key, value in known.items() if value is not None}
        row.update(needsPatch=True, vertical=False,
                   letteringBounds=[known['x'] - 5, known['y'] - 5,
                                    known['width'] + 10, known['height'] + 10])
        if (folder / 'mode.txt').read_text() == 'deliver':
            row['inpaint'] = json.loads((folder / 'patch.json').read_text())
        else:
            row['patchMissing'] = 'not-produced'
        rows.append(row)
    print(json.dumps({'id': request['id'], 'ev': 'result', 'regions': rows}), flush=True)
