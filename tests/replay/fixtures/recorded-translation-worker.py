"""QA-only canonical translation transport, protocol 2. No model imports; replay never starts a child."""

import argparse
import ast
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import threading

writing = threading.Lock()


def encoded(value):
    return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(',', ':'))


def digest(value):
    return hashlib.sha256(encoded(value).encode('utf-8')).hexdigest()


def file_hash(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def require(condition, message):
    if not condition:
        raise ValueError('Recorded translation: ' + message)


def identity(worker, model, device):
    """Pin implementations as well as assets, without importing or loading the runtime."""
    require(worker.is_file() and worker.resolve() != Path(__file__).resolve(), 'real worker is missing or recursive')
    models = sorted(model.glob('*.gguf'))
    require(len(models) == 1, 'model directory must contain exactly one GGUF (hashed, never loaded in replay)')
    constants = {}
    for node in ast.parse(worker.read_text(encoding='utf-8-sig')).body:
        if isinstance(node, ast.Assign):
            for target in node.targets:
                if isinstance(target, ast.Name) and target.id in (
                        'CANONICAL_PROMPT_REVISION', 'CANONICAL_CONTEXT_TOKENS',
                        'THAI_MANGA_GRAMMAR_REVISION', 'THAI_MANGA_GRAMMAR'):
                    constants[target.id] = ast.literal_eval(node.value)
    require(len(constants) == 4, 'worker lacks canonical prompt/grammar/context declarations')
    assets = {'model': file_hash(models[0]), 'python': file_hash(Path(sys.executable))}
    for path in sorted(worker.parent.iterdir()):
        if path.suffix in ('.py', '.tsv', '.json', '.gbnf'):
            assets['worker/' + path.name] = file_hash(path)
    native = worker.parent.parent / '.tools/llama-server'
    compatibility = Path(sys.prefix) / 'Lib/site-packages/llama_cpp'
    for label, folder in [('native', native), ('compatibility', compatibility)]:
        for path in sorted(folder.rglob('*')):
            if path.is_file() and path.suffix in ('.exe', '.dll', '.py'):
                assets[label + '/' + path.relative_to(folder).as_posix()] = file_hash(path)
    vocabulary = worker.parent / 'vocabulary-ja-th.tsv'
    return {'assets': assets, 'device': device, 'constants': constants,
            'glossaryIdentity': 'vocab-' + (file_hash(vocabulary) if vocabulary.exists()
                                           else hashlib.sha256(b'').hexdigest())[:8],
            # The worker hash pins the tokenizer-dependent budget algorithm, not just this ceiling.
            'outputBudget': {'maxTokens': 512, 'contextTokens': constants['CANONICAL_CONTEXT_TOKENS']}}


def stored(message):
    """A translate request in the shape that the store keeps: protocol 1 with one passage. It leaves out id, gen and pass,
    because a recording made in one pass must serve any other."""
    require(not set(message) - {'v', 'op', 'id', 'gen', 'pass', 'text', 'blocks', 'scope', 'source', 'target', 'suppressSheet'},
            'unknown request settings')
    request = {'texts': [message.get('text')], 'blocks': [message.get('blocks')], 'scopes': [message.get('scope')],
               'source': message.get('source'), 'target': message.get('target'),
               'suppressSheet': [message.get('suppressSheet', False)], 'canonical': True, 'cache': False}
    requests(request)
    return request


def requests(request):
    """The passages of a stored request. The phase 1 app put several into one."""
    require(isinstance(request, dict), 'request must be an object')
    require(not set(request) - {'texts', 'source', 'target', 'canonical', 'cache', 'progress',
                                'blocks', 'scopes', 'suppressSheet', 'contexts'}, 'unknown request settings')
    require(request.get('canonical') is True and request.get('cache') is False,
            'only whole canonical passages with cache=false can be recorded/replayed')
    texts, blocks, scopes = (request.get(name) for name in ('texts', 'blocks', 'scopes'))
    require(isinstance(texts, list) and 0 < len(texts) <= 64, 'invalid passage count')
    require(isinstance(blocks, list) and isinstance(scopes, list)
            and len(blocks) == len(scopes) == len(texts), 'missing ordered source blocks/scopes')
    sheets = request.get('suppressSheet', [False] * len(texts))
    require(isinstance(sheets, list) and len(sheets) == len(texts)
            and all(type(value) is bool for value in sheets), 'invalid glossary suppression')
    require(request.get('contexts') in (None, [''] * len(texts)), 'canonical requests cannot have neighbor context')
    require(type(request.get('progress', False)) is bool, 'invalid progress setting')
    for language in ('source', 'target'):
        require(isinstance(request.get(language), str) and request[language].split('-')[0].lower()
                in ('ja', 'ko', 'en', 'th'), 'invalid language')
    result = []
    for text, passage, scope, suppress in zip(texts, blocks, scopes, sheets):
        require(isinstance(passage, list) and 1 <= len(passage) <= 16
                and all(isinstance(block, str) and block.strip() and len(block) <= 4000 for block in passage),
                'invalid source blocks')
        require(isinstance(text, str) and text == '\n'.join(passage) and len(text) <= 4000
                and isinstance(scope, str) and 0 < len(scope) <= 64, 'source text/order/scope mismatch')
        result.append({'blocks': passage, 'scope': scope, 'source': request['source'],
                       'target': request['target'], 'suppressSheet': suppress})
    return result


def validate_proof(source, text, proof, config):
    require(isinstance(text, str) and text.strip() and len(text) <= 16000
            and isinstance(proof, dict), 'missing complete canonical text/proof')
    revision = ''.join(f'{len(value.encode("utf-8"))}:{value}' for value in [source['scope'], *source['blocks']])
    require(proof.get('sourceRevision') == hashlib.sha256(revision.encode('utf-8')).hexdigest().upper(),
            'canonical source revision mismatch')
    require(bool(re.fullmatch(r'[0-9A-Fa-f]{64}', str(proof.get('configurationIdentity', '')))),
            'missing model/runtime configuration identity')
    require(proof.get('promptRevision') == config['constants']['CANONICAL_PROMPT_REVISION']
            and proof.get('glossaryIdentity') == config['glossaryIdentity']
            and proof.get('finishReason') == 'stop'
            and proof.get('mangaMode') == source['source'].lower().endswith(('-comic', '-vert')),
            'canonical prompt/glossary/mode/finish mismatch')
    prompt, output, context = (proof.get(name) for name in ('promptTokens', 'outputTokenLimit', 'contextTokenLimit'))
    require(all(type(value) is int for value in (prompt, output, context)) and prompt >= 1
            and 1 <= output <= config['outputBudget']['maxTokens']
            and context == config['outputBudget']['contextTokens'] and prompt + output <= context,
            'canonical output budget mismatch')


class Store:
    def __init__(self, path, config=None):
        self.path, self.entries, self.exchanges = Path(path), {}, []
        if self.path.exists():
            with self.path.open(encoding='utf-8') as stream:
                header = json.loads(next(stream))
                require(header.get('schemaVersion') == 1 and header.get('kind') == 'canonical-translation-recording',
                        'invalid store header')
                self.config = header['identity']
                require(header.get('identitySha256') == digest(self.config), 'store identity digest mismatch')
                require(config is None or self.config == config, 'configured assets/settings mismatch; fresh recording required')
                for line in stream:
                    self.add(json.loads(line))
        else:
            require(config is not None, 'store missing; no model fallback')
            self.config = config

    def add(self, exchange):
        require(exchange.get('sha256') == digest({key: exchange[key] for key in ('request', 'response')}),
                'exchange digest mismatch or incomplete write')
        sources = requests(exchange['request'])
        response = exchange['response']
        require(isinstance(response, dict) and 'error' not in response, 'failed response cannot enter store')
        texts, proofs = response.get('translations'), response.get('canonical')
        require(isinstance(texts, list) and isinstance(proofs, list)
                and len(texts) == len(proofs) == len(sources), 'incomplete canonical response')
        require(bool(re.fullmatch(r'[0-9A-Fa-f]{64}', str(response.get('activeConfigurationIdentity', '')))),
                'missing active configuration identity')
        additions = {}
        for source, text, proof in zip(sources, texts, proofs):
            validate_proof(source, text, proof, self.config)
            # Native timing is historical evidence, never a replay inference measurement.
            semantic_proof = {key: value for key, value in proof.items() if key != 'timing'}
            value = {'source': source, 'translation': text, 'canonical': semantic_proof,
                     'activeConfigurationIdentity': response['activeConfigurationIdentity']}
            key = digest({'identity': self.config, 'source': source})
            require(key not in self.entries or self.entries[key] == value, 'conflicting responses for identical key')
            require(key not in additions or additions[key] == value, 'conflicting duplicate in batch')
            additions[key] = value
        self.entries.update(additions)
        self.exchanges.append(exchange)

    def append(self, request, response):
        exchange = {'request': request, 'response': response}
        exchange['sha256'] = digest(exchange)
        self.add(exchange)
        with self.path.open('a', encoding='utf-8', newline='\n') as stream:
            stream.write(encoded(exchange) + '\n')
            stream.flush()
            os.fsync(stream.fileno())

    def create(self):
        self.path.parent.mkdir(parents=True, exist_ok=True)
        with self.path.open('x', encoding='utf-8', newline='\n') as stream:
            stream.write(encoded({'schemaVersion': 1, 'kind': 'canonical-translation-recording',
                                 'identity': self.config, 'identitySha256': digest(self.config)}) + '\n')

    def lookup(self, request):
        source, = requests(request)
        key = digest({'identity': self.config, 'source': source})
        require(key in self.entries, 'lookup miss ' + key + '; no model fallback')
        return self.entries[key]


def emit(value):
    with writing:
        print(encoded(value), flush=True)


def failed(number, problem):
    emit({'id': number, 'ev': 'error', 'code': 'invalid', 'message': str(problem)})   # asking again gives the same answer


def replay(store, reverse):
    """Answer from the store. reverse holds what comes within a moment and answers the last request first."""
    held, holding = {}, threading.Lock()

    def answer(number, message):
        try:
            value = store.lookup(stored(message))
        except ValueError as problem:
            return failed(number, problem)
        emit({'id': number, 'ev': 'result', 'translation': value['translation'], 'canonical': value['canonical'],
              'parallelism': 1, 'runtime': 'recorded', 'performanceEligible': False})

    def answer_held():
        with holding:
            messages = list(held.items())
            held.clear()
        for number, message in reversed(messages):
            answer(number, message)

    for line in sys.stdin:
        message = json.loads(line)
        require(message['v'] == 2 and message['op'] in ('start', 'translate', 'cancel'), 'unknown protocol version or operation')
        if message['op'] == 'cancel':
            with holding:
                gone = [number for number in message['ids'] if held.pop(number, None)]
            for number in gone:
                emit({'id': number, 'ev': 'canceled'})
        elif message['op'] == 'start':
            emit({'id': message['id'], 'ev': 'result', 'parallelism': 1})
        elif not reverse:
            answer(message['id'], message)
        else:
            with holding:
                held[message['id']] = message
                first = len(held) == 1
            if first:
                threading.Timer(0.1, answer_held).start()


def record(store, command):
    """Pass every line on, both ways, and keep a result before the app has it."""
    child = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=sys.stderr, encoding='utf-8',
                             creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    asked, leaving = {}, threading.Event()

    def forward():
        try:
            for line in child.stdout:
                reply = json.loads(line)
                request = asked.pop(reply['id'], None)
                if request is not None and reply['ev'] == 'result':
                    try:
                        store.append(request, {
                            'translations': [reply['translation']], 'canonical': [reply['canonical']], 'parallelism': reply['parallelism'],
                            'activeConfigurationIdentity': reply['canonical']['configurationIdentity']})
                    except ValueError as problem:
                        failed(reply['id'], problem)
                        continue
                emit(reply)
            require(leaving.is_set(), 'real worker stopped')
        except Exception as error:
            print(repr(error), file=sys.stderr, flush=True)
            os._exit(2)  # The main thread waits for the app. The end of its stdin ends the real worker.

    forwarding = threading.Thread(target=forward)
    forwarding.start()
    try:
        for line in sys.stdin:
            message = json.loads(line)
            if message.get('op') == 'translate':
                try:
                    asked[message['id']] = stored(message)
                except ValueError as problem:
                    failed(message['id'], problem)
                    continue
            child.stdin.write(line)
            child.stdin.flush()
    finally:
        leaving.set()
        child.stdin.close()
        try:
            child.wait(timeout=5)
        except subprocess.TimeoutExpired:
            child.kill()
            child.wait()
        forwarding.join()


def import_outputs(folders, destination):
    stores, views, keyed_reports = [], 0, 0
    for folder in folders:
        require(folder.is_dir(), 'output directory missing: ' + str(folder))
        stores.extend(sorted(folder.rglob('*.translation-recording.jsonl')))
        for path in folder.rglob('*.json'):
            if path.name.endswith(('.cleaning-worker.json', '.style-support.json')):
                continue
            document = json.loads(path.read_text(encoding='utf-8-sig'))
            if not isinstance(document, dict):
                continue
            views += int('regions' in document and 'captions' in document)
            keyed_reports += int(any(event.get('stage') == 'translation-cache-condition'
                                     for event in document.get('events', [])))
    print(encoded({'savedViews': views, 'reportsWithRequestHashes': keyed_reports,
                   'completeExchangeStores': len(stores), 'freshRecordingRequired': not stores}))
    require(stores, 'exports have no complete canonical exchanges; final lobe text and request hashes are insufficient')
    merged = Store(stores[0])
    for path in stores[1:]:
        other = Store(path, merged.config)
        for exchange in other.exchanges:
            merged.add(exchange)
    require(merged.entries, 'recordings contain no complete responses')
    require(not destination.exists(), 'import destination already exists')
    output = Store(destination, merged.config)
    output.create()
    for exchange in merged.exchanges:
        output.append(exchange['request'], exchange['response'])
    print(encoded({'importedPassages': len(output.entries), 'exchanges': len(output.exchanges)}))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--model', type=Path)
    parser.add_argument('--device', default=os.environ.get('LOCAL_TRANSLATOR_DEVICE', 'auto'))
    parser.add_argument('--import-outputs', nargs='+', type=Path)
    parser.add_argument('--store', type=Path, default=os.environ.get('REPLAY_RECORDING_STORE'))
    args = parser.parse_args()
    require(args.store is not None, 'set REPLAY_RECORDING_STORE or --store')
    if args.import_outputs:
        import_outputs(args.import_outputs, args.store)
        return
    mode = os.environ.get('REPLAY_RECORDING_MODE')
    require(mode in ('record', 'replay'), 'set REPLAY_RECORDING_MODE=record or replay')
    require(args.model is not None, '--model is required')
    require(mode == 'record' or not os.environ.get('TSUZUKI_LLM_FAULT'), 'TSUZUKI_LLM_FAULT needs the real worker')
    worker = Path(os.environ.get('REPLAY_REAL_WORKER', Path(__file__).resolve().parents[3] / 'local-model/worker.py')).resolve()
    require(mode != 'replay' or args.store.is_file(), 'store missing; no model fallback')
    config = identity(worker, args.model, args.device)
    store = Store(args.store, config)
    if not args.store.exists():
        store.create()
    if mode == 'replay':
        replay(store, reverse=os.environ.get('REPLAY_RECORDING_REVERSE') == '1')
    else:
        record(store, [sys.executable, '-u', str(worker), '--model', str(args.model), '--device', args.device])


if __name__ == '__main__':
    sys.stdin.reconfigure(encoding='utf-8')
    sys.stdout.reconfigure(encoding='utf-8')
    try:
        main()
    except Exception as error:
        print(repr(error), file=sys.stderr, flush=True)  # The app shows the last lines of stderr when a worker ends.
        sys.exit(2)
