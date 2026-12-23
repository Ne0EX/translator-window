"""Model-free transport/identity controls; --fixture retains synthetic inputs for ReplayCheck."""
import argparse
import copy
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading

spec = importlib.util.spec_from_file_location('recorded', Path(__file__).with_name('recorded-translation-worker.py'))
recorded = importlib.util.module_from_spec(spec)
spec.loader.exec_module(recorded)

FAKE = '''import hashlib, json, sys
from pathlib import Path
CANONICAL_PROMPT_REVISION = 'canonical-passage-v5'
CANONICAL_CONTEXT_TOKENS = 2048
THAI_MANGA_GRAMMAR_REVISION = 'test'
THAI_MANGA_GRAMMAR = 'test'
Path(__file__).with_suffix('.started').touch()
def say(r, ev, **fields):
    print(json.dumps(dict(id=r, ev=ev, **fields), ensure_ascii=False), flush=True)
held, owners = [], []
for line in sys.stdin:
    r = json.loads(line)
    if r['op'] == 'start':
        say(r['id'], 'result', parallelism=4)
    elif r['op'] == 'cancel':
        for number in r['ids']:
            say(number, 'canceled')
    elif r['text'] == 'stop':
        sys.exit('fake worker died')
    elif r['text'] == 'long':
        say(r['id'], 'error', code='output_limit', message='too long')
    elif r['text'] != 'busy':
        held.append(r)
        owners.append([r['id'], r['gen'], r['pass']])
    # Two passages are open at a time, and the later one ends first.
    for r in (held.pop(), held.pop()) if len(held) == 2 else ():
        value = ''.join(f'{len(v.encode("utf-8"))}:{v}' for v in [r['scope'], *r['blocks']])
        say(r['id'], 'result', translation='ความรักของเรา ไม่หวานเลย' if len(r['blocks']) == 2 else 'ดีแล้ว', parallelism=4,
            canonical=dict(sourceRevision=hashlib.sha256(value.encode('utf-8')).hexdigest().upper(),
                configurationIdentity='A'*64, promptRevision=CANONICAL_PROMPT_REVISION,
                glossaryIdentity='vocab-e3b0c442', finishReason='stop', mangaMode=True,
                promptTokens=80, outputTokenLimit=128, contextTokenLimit=2048,
                timing=dict(attempts=1, queueMs=1, httpMs=2, promptMs=1, predictedMs=1)))
Path(__file__).with_suffix('.owner').write_text(json.dumps(owners))
'''


def rejected(action, message):
    try:
        action()
    except (ValueError, KeyError, TypeError):
        return
    raise AssertionError(message)


def check(folder):
    folder.mkdir(parents=True, exist_ok=True)
    worker = folder / 'worker.py'
    worker.write_text(FAKE, encoding='utf-8')
    (folder / 'model.gguf').write_bytes(b'not a model; never loaded')
    store_path = folder / 'test.translation-recording.jsonl'
    env = dict(os.environ, PYTHONIOENCODING='utf-8', REPLAY_REAL_WORKER=str(worker),
               REPLAY_RECORDING_STORE=str(store_path))

    def talk(*lines, answers, mode='replay', **more):
        """Send lines and wait for that many replies, or for the end of the output, before stdin ends. The replies, the exit code and stderr."""
        process = subprocess.Popen([sys.executable, recorded.__file__, '--model', str(folder)], stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, encoding='utf-8', env=dict(env, REPLAY_RECORDING_MODE=mode, **more))
        watchdog = threading.Timer(30, process.kill)
        watchdog.start()
        for line in lines:
            process.stdin.write(json.dumps(line, ensure_ascii=False) + '\n')
        process.stdin.flush()
        replies = []
        while len(replies) < answers and (line := process.stdout.readline()):
            replies.append(json.loads(line))
        rest, errors = process.communicate()
        watchdog.cancel()
        assert not rest, rest
        return replies, process.returncode, errors

    def passage(number, *blocks, **fields):
        return {'v': 2, 'id': number, 'gen': 42, 'pass': 7, 'op': 'translate', 'text': '\n'.join(blocks), 'blocks': list(blocks),
                'scope': 'joined:2' if len(blocks) == 2 else 'independent', 'source': 'ja-comic', 'target': 'th', 'suppressSheet': False, **fields}

    def outline(replies):
        return [(reply['id'], reply['ev']) for reply in replies]

    start, joined, single = {'v': 2, 'id': 1, 'op': 'start'}, passage(5, '前半', '後半'), passage(8, '別')
    cancel = lambda *numbers: {'v': 2, 'op': 'cancel', 'ids': list(numbers)}
    # Five requests are open at once, and each of them ends in its own way.
    live, code, errors = talk(start, joined, passage(6, 'busy'), passage(7, 'long'), passage(9, '別', priority=1), single, cancel(6),
                              answers=6, mode='record')
    assert code == 0, errors
    assert sorted(outline(live)) == [(1, 'result'), (5, 'result'), (6, 'canceled'), (7, 'error'), (8, 'result'), (9, 'error')], live
    ended = {reply['id']: reply for reply in live}
    assert outline(live).index((8, 'result')) < outline(live).index((5, 'result')), 'the real order of completion was lost'
    assert ended[1]['parallelism'] == ended[5]['parallelism'] == 4 and 'timing' in ended[5]['canonical']
    assert ended[7]['code'] == 'output_limit' and 'unknown request settings' in ended[9]['message']
    assert json.loads(worker.with_suffix('.owner').read_text()) == [[5, 42, 7], [8, 42, 7]], 'the real worker lost the owner fields'
    assert worker.with_suffix('.started').exists()
    worker.with_suffix('.started').unlink()
    config = recorded.identity(worker, folder, env.get('LOCAL_TRANSLATOR_DEVICE', 'auto'))
    store = recorded.Store(store_path, config)
    assert len(store.entries) == len(store.exchanges) == 2, 'only complete results are kept, one passage each'
    for exchange, asked in zip(store.exchanges, (single, joined)):
        reply = ended[asked['id']]
        assert exchange['request'] == dict(texts=[asked['text']], blocks=[asked['blocks']], scopes=[asked['scope']], source='ja-comic',
            target='th', suppressSheet=[False], canonical=True, cache=False), 'the recording holds the pass that made it'
        assert exchange['response'] == dict(translations=[reply['translation']], canonical=[reply['canonical']],
            activeConfigurationIdentity='A' * 64, parallelism=4)

    replayed, code, errors = talk(start, joined, single, answers=3)
    assert code == 0 and outline(replayed) == [(1, 'result'), (5, 'result'), (8, 'result')], (replayed, errors)
    assert replayed[0]['parallelism'] == 1
    for reply in replayed[1:]:
        assert reply['translation'] == ended[reply['id']]['translation'] and reply['parallelism'] == 1 and reply['performanceEligible'] is False
        assert reply['canonical'] == {name: value for name, value in ended[reply['id']]['canonical'].items() if name != 'timing'}
    shuffled, _, _ = talk(joined, single, answers=2, REPLAY_RECORDING_REVERSE='1')
    assert shuffled == replayed[:0:-1], 'the later request ends first, with the same reply'
    taken_back, _, _ = talk(joined, single, cancel(5, 99), answers=2, REPLAY_RECORDING_REVERSE='1')
    assert taken_back == [{'id': 5, 'ev': 'canceled'}, replayed[2]]
    other, _, _ = talk({**joined, 'id': 3, 'gen': 0, 'pass': 0}, {**single, 'priority': 1}, answers=2)
    assert other[0] == {**replayed[1], 'id': 3}, 'another page pass gets another reply'
    assert other[1]['ev'] == 'error' and 'unknown request settings' in other[1]['message']
    mutations = [dict(source='en'), dict(target='ko'), dict(scope='independent'), dict(suppressSheet=True),
                 dict(text='後半\n前半', blocks=['後半', '前半']), dict(text='変更\n後半', blocks=['変更', '後半'])]
    for mutation in mutations:
        rejected(lambda: store.lookup(recorded.stored(dict(joined, **mutation))), 'changed source/configuration passed lookup')
    (miss, after), code, _ = talk(dict(joined, **mutations[-1]), single, answers=2)
    assert (miss['id'], miss['ev'], miss['code']) == (5, 'error', 'invalid') and after == replayed[2], 'a miss costs its own request only'
    assert 'lookup miss' in miss['message'] and 'no model fallback' in miss['message']
    _, code, errors = talk(answers=0, TSUZUKI_LLM_FAULT='output-limit@1')
    assert code == 2 and 'TSUZUKI_LLM_FAULT' in errors, 'a replay cannot make a fault, and must not pass for a clean run'
    assert not worker.with_suffix('.started').exists(), 'replay started a worker'
    dead, code, errors = talk(start, passage(5, 'stop'), answers=2, mode='record')
    assert code == 2 and outline(dead) == [(1, 'result')] and 'real worker stopped' in errors, (dead, errors)

    # A store of the phase 1 app: several passages in one exchange, found by their content and not by their place.
    earlier = folder / 'phase1.translation-recording.jsonl'
    old = recorded.Store(earlier, config)
    old.create()
    old.append(dict(texts=[single['text'], joined['text']], blocks=[single['blocks'], joined['blocks']], scopes=['independent', 'joined:2'],
                    source='ja-comic', target='th', suppressSheet=[False, False], canonical=True, cache=False, progress=True),
               dict(translations=[ended[8]['translation'], ended[5]['translation']], canonical=[ended[8]['canonical'], ended[5]['canonical']],
                    activeConfigurationIdentity='A' * 64, parallelism=4))
    assert talk(start, joined, single, answers=3, REPLAY_RECORDING_STORE=str(earlier))[0] == replayed

    for field, value in [('device', 'different'), ('glossaryIdentity', 'vocab-12345678'),
                         ('outputBudget', {'maxTokens': 256, 'contextTokens': 2048}),
                         ('constants', dict(config['constants'], THAI_MANGA_GRAMMAR='changed')),
                         ('assets', dict(config['assets'], model='changed'))]:
        rejected(lambda: recorded.Store(store_path, dict(config, **{field: value})), 'identity mismatch accepted')
    (folder / 'model.gguf').write_bytes(b'changed model')
    rejected(lambda: recorded.Store(store_path, recorded.identity(worker, folder, config['device'])), 'model change accepted')
    (folder / 'model.gguf').write_bytes(b'not a model; never loaded')
    bad = copy.deepcopy(store.exchanges[0])
    bad['response']['canonical'][0]['outputTokenLimit'] = 2048
    bad['sha256'] = recorded.digest({key: bad[key] for key in ('request', 'response')})
    rejected(lambda: store.add(bad), 'invalid budget accepted')
    bad = copy.deepcopy(store.exchanges[0])
    bad['response']['translations'][0] = 'conflicting text'
    bad['sha256'] = recorded.digest({key: bad[key] for key in ('request', 'response')})
    rejected(lambda: store.add(bad), 'conflicting canonical text accepted')
    imported = folder / 'imported.jsonl'
    recorded.import_outputs([folder], imported)
    assert recorded.Store(imported).entries == store.entries
    legacy = folder / 'legacy'
    legacy.mkdir()
    (legacy / 'view.json').write_text('{"regions":[],"captions":[]}', encoding='utf-8')
    rejected(lambda: recorded.import_outputs([legacy], legacy / 'invalid.jsonl'), 'legacy lobe export accepted')
    assert not (legacy / 'invalid.jsonl').exists()
    print('PASS recorded-worker checks: real transport with fake child and five open requests, replay without child, both orders, cancel, any page pass, '
          'phase 1 store, six request mismatches, five identity mismatches, changed model bytes, budget/conflict rejection, loud miss, dead child, import and legacy refusal.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--fixture', type=Path)
    args = parser.parse_args()
    if args.fixture:
        check(args.fixture)
    else:
        with tempfile.TemporaryDirectory(prefix='recorded-worker-') as folder:
            check(Path(folder))
