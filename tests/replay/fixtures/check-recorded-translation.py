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
for line in sys.stdin:
    r = json.loads(line)
    Path(__file__).with_suffix('.owner').write_text(json.dumps([r['id'], r['gen'], r['pass']]))
    texts, proofs = [], []
    for blocks, scope in zip(r['blocks'], r['scopes']):
        value = ''.join(f'{len(v.encode("utf-8"))}:{v}' for v in [scope, *blocks])
        texts.append('ความรักของเรา ไม่หวานเลย' if len(blocks) == 2 else 'ดีแล้ว')
        proofs.append(dict(sourceRevision=hashlib.sha256(value.encode('utf-8')).hexdigest().upper(),
            configurationIdentity='A'*64, promptRevision=CANONICAL_PROMPT_REVISION,
            glossaryIdentity='vocab-e3b0c442', finishReason='stop', mangaMode=True,
            promptTokens=80, outputTokenLimit=128, contextTokenLimit=2048,
            timing=dict(attempts=1, queueMs=1, httpMs=2, promptMs=1, predictedMs=1)))
    for i in reversed(range(len(texts))):
        print(json.dumps(dict(index=i, translation=texts[i], canonical=proofs[i]), ensure_ascii=False), flush=True)
    print(json.dumps(dict(translations=texts, canonical=proofs, activeConfigurationIdentity='A'*64, parallelism=4), ensure_ascii=False), flush=True)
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
    request = dict(texts=['前半\n後半', '別'], blocks=[['前半', '後半'], ['別']],
                   scopes=['joined:2', 'independent'], source='ja-comic', target='th',
                   suppressSheet=[False, False], canonical=True, cache=False, progress=True)
    env = dict(os.environ, PYTHONIOENCODING='utf-8', REPLAY_REAL_WORKER=str(worker),
               REPLAY_RECORDING_STORE=str(store_path), REPLAY_RECORDING_MODE='record')
    def run(payload, mode='replay'):
        return subprocess.run([sys.executable, str(Path(recorded.__file__)), '--model', str(folder)],
            input=json.dumps(payload, ensure_ascii=False) + '\n', capture_output=True, encoding='utf-8',
            env=dict(env, REPLAY_RECORDING_MODE=mode), timeout=30)
    result = run({**request, 'id': 17, 'gen': 42, 'pass': 7}, 'record')
    assert result.returncode == 0, result.stdout + result.stderr
    assert json.loads(worker.with_suffix('.owner').read_text()) == [17, 42, 7], 'the real worker lost the owner fields'
    assert worker.with_suffix('.started').exists()
    worker.with_suffix('.started').unlink()
    config = recorded.identity(worker, folder, env.get('LOCAL_TRANSLATOR_DEVICE', 'auto'))
    store = recorded.Store(store_path, config)
    assert len(store.entries) == 2 and len(store.exchanges) == 1
    assert store.exchanges[0]['request'] == request, 'the recording holds the pass that made it'
    normal, shuffled = store.replay(request), store.replay(request, reverse=True)
    assert [item['index'] for item in normal[:-1]] == [0, 1]
    assert [item['index'] for item in shuffled[:-1]] == [1, 0]
    assert normal[-1] == shuffled[-1]
    assert all('timing' not in item for item in normal[-1]['canonical'])
    assert all('timing' in item for item in store.exchanges[0]['response']['canonical'])
    assert normal[-1]['parallelism'] == 1 and normal[-1]['performanceEligible'] is False
    replayed, other = run(request), run({**request, 'id': 3, 'gen': 0, 'pass': 0})
    assert replayed.returncode == other.returncode == 0 and replayed.stdout == other.stdout, other.stdout
    assert run({**request, 'priority': 1}).returncode == 2, 'an unknown request setting was accepted'
    warmup = run({'id': 1, 'gen': 0, 'pass': 0, 'texts': [], 'source': 'ja-comic', 'target': 'th', 'contexts': None})
    assert warmup.returncode == 0 and json.loads(warmup.stdout)['translations'] == []
    assert not worker.with_suffix('.started').exists(), 'replay started a worker'
    mutations = [dict(source='en'), dict(target='ko'), dict(scopes=['independent', 'independent']),
                 dict(suppressSheet=[True, False]), dict(texts=['後半\n前半', '別'], blocks=[['後半', '前半'], ['別']]),
                 dict(texts=['変更\n後半', '別'], blocks=[['変更', '後半'], ['別']])]
    for mutation in mutations:
        rejected(lambda: store.replay(dict(request, **mutation)), 'changed source/configuration passed lookup')
    miss = run(dict(request, **mutations[-1]))
    assert miss.returncode == 2 and 'lookup miss' in miss.stdout and 'no model fallback' in miss.stdout
    assert not worker.with_suffix('.started').exists()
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
    # Rebatching and request ordering must use content keys, never an arrival index.
    reordered = {**request, **{name: list(reversed(request[name])) for name in ('texts', 'blocks', 'scopes', 'suppressSheet')}}
    assert store.replay(reordered)[-1]['translations'] == list(reversed(normal[-1]['translations']))
    solo = {**request, **{name: request[name][:1] for name in ('texts', 'blocks', 'scopes', 'suppressSheet')}}
    assert store.replay(solo)[-1]['translations'] == normal[-1]['translations'][:1]
    imported = folder / 'imported.jsonl'
    recorded.import_outputs([folder], imported)
    assert recorded.Store(imported).replay(request) == normal
    legacy = folder / 'legacy'
    legacy.mkdir()
    (legacy / 'view.json').write_text('{"regions":[],"captions":[]}', encoding='utf-8')
    rejected(lambda: recorded.import_outputs([legacy], legacy / 'invalid.jsonl'), 'legacy lobe export accepted')
    assert not (legacy / 'invalid.jsonl').exists()
    print('PASS recorded-worker checks: real transport with fake child, replay without child, shuffled/rebatched associations, any page pass, six request mismatches, five identity mismatches, changed model bytes, budget/conflict rejection, loud miss, import and legacy refusal.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--fixture', type=Path)
    args = parser.parse_args()
    if args.fixture:
        check(args.fixture)
    else:
        with tempfile.TemporaryDirectory(prefix='recorded-worker-') as folder:
            check(Path(folder))
