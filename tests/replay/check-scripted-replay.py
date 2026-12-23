"""Runs the real ReplayCheck on scripted workers and made-up pages, without a model and in about ten seconds: a warm-up, a second look,
a page held during a scroll, a page turn, a passage that the translator gives up, and a page whose second look fails. Compares the passes, what the workers were asked, the
report and the files with what README.md promises, and hands the log to pipeline-timeline.py --order and to check-content-free.py.

Usage: check-scripted-replay.py COMMAND...   the command that starts ReplayCheck, such as: dotnet bin/ReplayCheck.dll
"""
import importlib.util
import json
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import types
import venv

TESTS = Path(__file__).resolve().parent.parent
BALLOONS = [[40, 40, 120, 120], [370, 40, 120, 120]]
VIEWS = [{'width': 800 + 8 * number, 'balloons': BALLOONS, 'texts': [f'これは試験のための短い文です{kana}', f'ふたつ目の吹き出しの文です{kana}']}
         for number, kana in enumerate('あいうえおかき')]
VIEWS[1]['again'] = [VIEWS[1]['texts'][0], '背景が変わった後の新しい文です']   # what the second look finds
VIEWS[4]['untilTurn'] = True
VIEWS[5]['again'] = None   # the second look fails
VIEWS[6]['refused'] = VIEWS[6]['texts'][0]
TRIALS = [(0, {}), (1, {'pass': 'rescan'}), (2, {'pass': 'held'}), (3, {'turnFrom': 'view-04.json', 'turnAfterMs': 300}), (6, {}), (5, {'pass': 'rescan'})]
# Trial, generation, whether it is a second look, how it ends, whether it draws before its end. A text that has changed waits for the last draw.
# The rehearsal comes first. Its page, which these workers find empty, belongs to no trial.
PASSES = [
    [0, -1, False, 'dropped', False], [0, -1, False, 'dropped', False], [1, 0, False, 'ready', True], [2, 0, False, 'ready', True], [2, 1, True, 'ready', False], [3, 0, False, 'ready', False],
    [4, 0, False, 'canceled', False], [4, 1, False, 'ready', True], [5, 0, False, 'ready', True], [6, 0, False, 'ready', True], [6, 1, True, 'failed', False]]


def final(view):
    return view.get('again') or view['texts']


def picture(width, height=200):
    """A white page with four black lines in each balloon, as a bitmap file."""
    blank, line = b'\xff' * width * 4, bytearray(b'\xff' * width * 4)
    for x, *_ in BALLOONS:
        line[(x + 10) * 4:(x + 110) * 4] = bytes(400)
    rows = [bytes(line) if 50 <= y < 146 and (y - 50) % 28 < 12 else blank for y in range(height)]
    return struct.pack('<2s4I2i2H6I', b'BM', 54 + width * height * 4, 0, 54, 40, width, height, 1, 32, 0, 0, 0, 0, 0, 0) + b''.join(reversed(rows))


def prepare(root):
    """What ReplayCheck looks for in a checkout, with the scripted worker for both roles, and the pages with their sequence."""
    venv.create(root / '.venv')
    for name in ('models/comic-text-detector/comictextdetector.onnx', 'models/hy-mt2/config.json', 'models/tessdata/none'):
        (root / name).parent.mkdir(parents=True)
        (root / name).touch()
    for role in ('local-ocr', 'local-model'):
        (root / role).mkdir()
        shutil.copy(TESTS / 'replay/fixtures/scripted-worker.py', root / role / 'worker.py')
    (root / 'views.json').write_text(json.dumps(VIEWS), encoding='utf-8')
    for number, view in enumerate(VIEWS):
        (root / f'view-{number:02}.bmp').write_bytes(picture(view['width']))
        (root / f'view-{number:02}.json').write_text(json.dumps(dict(
            id=f'view-{number:02}', capturedView=f'view-{number:02}.bmp', dpi=96, zoom=1, sourceLanguage='ja-comic', targetLanguage='th', protectedArtwork=[],
            intendedPassages=[dict(id=f'balloon-{index}', sourceText=text, bounds=BALLOONS[index], expectedStage='caption-complete')
                              for index, text in enumerate(final(view))])), encoding='utf-8')
    (root / 'sequence.json').write_text(json.dumps(dict(schemaVersion=1, trials=[
        dict(fixturePath=f'view-{view:02}.json', trialClass='warm-uncached' if order else 'warmup', **more) for order, (view, more) in enumerate(TRIALS)])), encoding='utf-8')


def chapter_totals(root, run):
    """What chapter-report.py counts over the failed page and then a good one, both as the sequence has left them."""
    spec = importlib.util.spec_from_file_location('chapter_report', TESTS / 'chapter-report.py')
    tool = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(tool)

    def replayed(command, **_):
        scene, target = command[command.index('--processing') + 1], command[command.index('--diagnostics') + 1]
        shutil.copy(next(run.glob(f'trial-*/{Path(scene).name}')), target)
        return subprocess.CompletedProcess(command, 0, '', '')

    tool.subprocess = types.SimpleNamespace(run=replayed)
    sys.argv = ['chapter-report.py', str(root / 'chapter'), str(root / 'view-05.json'), str(root / 'view-00.json')]
    tool.main()
    return json.loads((root / 'chapter/chapter-report.json').read_text(encoding='utf-8'))['totals']


def check(command, root):
    prepare(root)
    run, wrong = root / 'run', []

    def expect(what, got, wanted):
        if got != wanted:
            wrong.append(f'{what}\n     is {got}\n    not {wanted}')

    done = subprocess.run([*command, '--processing-sequence', str(root / 'sequence.json'), '--processing-report', str(run / 'report.json'), '--root', str(root),
                           '--diagnostics', str(run), '--reading', 'best'], capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=300)
    try:
        log, = run.glob('session-*.jsonl')
        report = json.loads((run / 'report.json').read_text(encoding='utf-8'))
        events = sorted(map(json.loads, log.read_text(encoding='utf-8').splitlines()), key=lambda event: (event['t'], event['seq']))
        trial, begun, passes, turns = 0, 0, {}, []
        for event in events:
            name, data, number = event['ev'], event.get('data') or {}, event.get('pass')
            if name == 'trial.start':
                trial, begun = data['order'], event['t']
            elif name == 'pass.start':
                passes[number] = [trial, event['gen'], data['rescan'], None, False]
            elif name == 'pass.end':
                passes[number][3] = data['outcome']
            elif name == 'session.render-progressive':
                passes[number][4] = True
            elif name == 'trial.turn':
                turns.append([trial, data, event['t'] - begun >= data['afterMs'], [trial, 1] not in [row[:2] for row in passes.values()]])
        expect('the passes in the log', list(passes.values()), PASSES)
        expect('the page turn in the log: its trial, what it says, not too early, before the pass of the new page', turns, [[4, {'afterMs': 300}, True, True]])

        reader, translator = ([json.loads(line) for line in (root / role / 'asked.jsonl').read_text(encoding='utf-8').splitlines()]
                              for role in ('local-ocr', 'local-model'))
        # A busy computer may turn before the page to leave is asked for at all.
        expect('the looks the reader was asked for', [asked for asked in reader if asked[0] != 'clean' and asked[1] != 4],
               [['read', 0, []], ['read', 1, []], ['look again', 1, VIEWS[1]['texts']], ['read', 2, []], ['read', 3, []], ['read', 6, []], ['read', 5, []],
                *[['look again', 5, VIEWS[5]['texts']]] * 3])   # twice in one process, once in the next
        expect('the pages that were cleaned', sorted({view for what, view, _ in reader if what == 'clean'}), [0, 1, 2, 3, 5, 6])
        expect('the texts the translator was asked for', sorted(text for _, _, texts in translator for text in texts),
               sorted([text for view, _ in TRIALS for text in VIEWS[view]['texts']] + VIEWS[1]['again'][1:]))

        ended = [event for event in report['events'] if event['stage'] == 'trial-end']
        expect('the exit code', done.returncode, 1)
        expect('the trials that succeeded', [event['data']['succeeded'] for event in ended], [True] * 4 + [False] * 2)
        expect('the failures that let the next trial run', [event['data']['failureCode'] for event in ended], [None] * 4 + ['untranslated', None])
        expect('the pages left, by trial', [Path(event['trial'].get('turnFrom') or '-').name for event in ended], ['-', '-', '-', 'view-04.json', '-', '-'])
        expect('the pages among the inputs', sorted(Path(file['path']).name for event in report['events'] if event['stage'] == 'sequence-inputs'
                                                    for file in event['data']['fixtures']), [f'view-{number:02}.json' for number in range(7)])
        *good, failed = (json.loads((run / f'trial-{order:02}/view-{view:02}.json').read_text(encoding='utf-8')) for order, (view, _) in enumerate(TRIALS, 1))
        expect('the exported texts', [[region['recognizedText'] for region in view['regions']] for view in good], [final(VIEWS[view]) for view, _ in TRIALS[:-1]])
        expect('the stages of the page with a passage given up', [passage['observedStage'] for passage in good[-1]['stageOutcomes']], ['translation-failure', 'caption-complete'])
        expect('the file of the failed page', [failed['failureStage'], failed['fallbackReason'].split(': ')[-1], failed['regions'],
                                               [passage['observedStage'] for passage in failed['stageOutcomes']]],
               ['unknown', 'The scripted reader fails on this look.', None, ['page-failed'] * 2])
        expect('what chapter-report.py counts', chapter_totals(root, run), {'page-failed': 2, 'caption-complete': 2})
        for tool in (['pipeline-timeline.py', '--order', log], ['check-content-free.py', 'log', log, '--views', run]):
            found = subprocess.run([sys.executable, '-X', 'utf8', '-B', TESTS / tool[0], *tool[1:]], capture_output=True, text=True, encoding='utf-8')
            print(found.stdout, end='')
            expect(tool[0], [found.returncode, found.stderr], [0, ''])
    except Exception:
        print(*(done.stdout + done.stderr).splitlines()[-30:], sep='\n')
        raise
    if wrong:
        sys.exit('\n'.join(wrong))
    print('PASS scripted replay: second look, held page, page turn, given-up passage and failed page behave as the README says; no models.')


if __name__ == '__main__':
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    sys.stdout.reconfigure(encoding='utf-8')
    with tempfile.TemporaryDirectory(prefix='scripted-replay-', ignore_cleanup_errors=True) as folder:
        check(sys.argv[1:], Path(folder))
