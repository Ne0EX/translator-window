"""Check protocol guards; --model adds real inference with loopback-only networking."""

import argparse
import io
import json
import os
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import types
import hashlib
from unittest import mock
import urllib.parse

import native_server
from native_server import NativeServer, NativeServerError, OutputLimitError
from worker import THAI_MANGA_GRAMMAR, Translator, serve, normalize_emphasis


def command(model):
    code = '''import runpy, socket, sys
original_connect = socket.socket.connect
original_create_connection = socket.create_connection
def checked_address(address):
    if not isinstance(address, tuple) or not address or address[0] != "127.0.0.1":
        raise AssertionError("Non-loopback network access attempted during offline translation")
def loopback_connect(self, address):
    checked_address(address)
    return original_connect(self, address)
def loopback_create_connection(address, *args, **kwargs):
    checked_address(address)
    return original_create_connection(address, *args, **kwargs)
socket.socket.connect = loopback_connect
socket.create_connection = loopback_create_connection
sys.argv = sys.argv[1:]
sys.path.insert(0, str(__import__("pathlib").Path(sys.argv[0]).parent))
runpy.run_path(sys.argv[0], run_name="__main__")
'''
    return [sys.executable, '-c', code, str(Path(__file__).with_name('worker.py')),
            '--model', str(model)]


def run(model, lines):
    process = subprocess.run(command(model), input='\n'.join(lines) + '\n', capture_output=True,
                             text=True, encoding='utf-8', timeout=180)
    assert process.returncode == 0, process.stderr
    replies = [json.loads(line) for line in process.stdout.splitlines()]
    assert len(replies) == len(lines), process.stdout
    return replies


class Engine:
    def __init__(self, output='translated'):
        self.output = output
        self.completions = []
        self.closed = False

    def tokenize(self, text):
        return [1, 2]

    def create_chat_completion(self, **kwargs):
        self.completions.append(kwargs)
        return {'choices': [{'finish_reason': 'stop',
                             'message': {'content': self.output}}]}

    def close(self):
        self.closed = True


class CanonicalNative:
    def __init__(self): self.calls = []; self.job_timings = {}
    def tokenize(self, text): return [1, 2]
    def chat_prompt_tokens(self, text): return list(range(40))
    def complete_many(self, jobs, grammar=None, strict_completion=False, **_):
        assert strict_completion
        self.calls.extend(jobs)
        self.job_timings = {key: {'queueMs': index, 'httpMs': 10, 'promptMs': None,
                                 'predictedMs': 5, 'attempts': 1} for index, (key, _, _) in enumerate(jobs)}
        for key, prompt, _ in reversed(jobs): yield key, '**ครบ:** ' + key[-1]
    def close(self): pass


def check_native_client():
    class Response:
        def __init__(self, value):
            self.value = value

        def __enter__(self):
            return self

        def __exit__(self, *args):
            return False

        def read(self):
            return json.dumps(self.value).encode('utf-8')

    class Opener:
        def __init__(self, model):
            self.model = model
            self.requests = []

        def open(self, request, timeout):
            path = urllib.parse.urlsplit(request.full_url).path
            body = json.loads(request.data) if request.data else None
            self.requests.append((path, dict(request.headers), body, timeout))
            if path == '/health':
                return Response({'status': 'ok'})
            assert request.get_header('Authorization', '').startswith('Bearer ')
            if path == '/props':
                return Response({'model_path': str(self.model), 'total_slots': 4})
            if path == '/tokenize':
                return Response({'tokens': [1, 7, 9]})
            if path == '/apply-template':
                return Response({'prompt': 'BOS:user:' + body['messages'][0]['content'] + ':assistant:'})
            raise AssertionError(path)

    class Process:
        pid = 4321

        def __init__(self, errors):
            self.stderr = io.StringIO(errors)
            self.returncode = None
            self.terminated = False

        def poll(self):
            return self.returncode

        def terminate(self):
            self.terminated = True
            self.returncode = 0

        def wait(self, timeout=None):
            return self.returncode

        def kill(self):
            self.returncode = -9

    with tempfile.TemporaryDirectory() as directory:
        directory = Path(directory)
        executable, model = directory / 'llama-server.exe', directory / 'model.gguf'
        executable.touch()
        model.touch()
        process, errors, owner = Process('first line\nบรรทัด "two"\n'), io.StringIO(), {'id': 17, 'gen': 42, 'pass': 7}
        with mock.patch.object(NativeServer, '_free_port', return_value=43127), \
             mock.patch.dict(os.environ, {'TSUZUKI_EVENT_LOG': '1'}), mock.patch('sys.stderr', errors), \
             mock.patch.dict(native_server.request_owner, owner, clear=True), \
             mock.patch.object(native_server.subprocess, 'Popen', return_value=process) as popen:
            server = NativeServer(executable, model)
            server.opener = Opener(model)
            server.start()
            assert server.tokenize('父→子🙂') == [1, 7, 9]
            assert server.chat_prompt_tokens('whole passage') == [1, 7, 9]
            template_request = next(item for item in server.opener.requests if item[0] == '/apply-template')
            assert template_request[2] == {'messages': [{'role': 'user', 'content': 'whole passage'}], 'add_generation_prompt': True}
            complete_tokens = [item for item in server.opener.requests if item[0] == '/tokenize'][-1]
            assert complete_tokens[2] == {'content': 'BOS:user:whole passage:assistant:', 'add_special': True, 'parse_special': True}
            command_line = popen.call_args.args[0]
            for flag in ('--offline', '--no-webui', '--no-agent', '--no-slots',
                         '--cont-batching', '--no-cache-prompt'):
                assert flag in command_line, command_line
            assert command_line[command_line.index('--parallel') + 1] == '4'
            assert command_line[command_line.index('--kv-unified-per-slot') + 1] == '2048'
            assert command_line[command_line.index('--load-mode') + 1] == 'none'
            assert command_line[command_line.index('--cache-ram') + 1] == '0'
            assert command_line[command_line.index('--batch-size') + 1] == '128'
            assert command_line[command_line.index('--ubatch-size') + 1] == '64'
            environment = popen.call_args.kwargs['env']
            assert environment['LLAMA_API_KEY'] == server.api_key
            assert all(urllib.parse.urlsplit(
                f'http://127.0.0.1:43127{path}').hostname == '127.0.0.1'
                       for path, _, _, _ in server.opener.requests)
            tokenize = next(item for item in server.opener.requests if item[0] == '/tokenize')
            assert tokenize[2] == {
                'content': '父→子🙂', 'add_special': True, 'parse_special': False,
            }
            # A looping decode that hits the cap gets one stricter retry; a second cap still fails the passage.
            finishes = iter(['length', 'stop', 'length', 'length'])
            penalties = []

            def complete(path, body=None, **_):
                penalties.append(body['repeat_penalty'])
                return {'choices': [{'finish_reason': next(finishes), 'message': {'content': 'ครบ'}}]}
            with mock.patch.object(server, '_request', complete):
                assert server._complete('k', 'p', 64) == ('k', 'ครบ')
                try:
                    server._complete('k', 'p', 64)
                    raise AssertionError('A repeated output cap must fail.')
                except OutputLimitError:
                    pass
            assert penalties == [1.05, 1.3, 1.05, 1.3], penalties
            told, both = [], threading.Event()

            def finished(key, timing):
                told.append((key, timing))
                if len(told) == 2:
                    both.set()
            for strict in (False, True):
                with mock.patch.object(server, '_complete', side_effect=OutputLimitError('output limit')), \
                        mock.patch.object(server, 'close'):
                    try:
                        list(server.complete_many([('k', 'p', 64)], strict_completion=strict, finished=finished))
                        raise AssertionError('Output limit must retain its type through native jobs.')
                    except OutputLimitError:
                        pass
            with mock.patch.object(server, '_request', return_value={'choices': [{'finish_reason': None}]}):
                try:
                    server._complete('k', 'p', 64)
                    raise AssertionError('Malformed completion must remain fatal.')
                except ValueError as error:
                    assert not isinstance(error, OutputLimitError)
            finishes = iter(['length', 'stop'])
            def timed_complete(path, body=None, **_):
                return {'choices': [{'finish_reason': next(finishes), 'message': {'content': 'complete'}}],
                        'timings': {'prompt_ms': 4, 'predicted_ms': 8}}
            with mock.patch.object(server, '_request', timed_complete):
                assert list(server.complete_many([('timed', 'p', 64)])) == [('timed', 'complete')]
            timing = server.job_timings['timed']
            assert timing['queueMs'] >= 0 and timing['httpMs'] >= 0
            assert timing['attempts'] == 2 and timing['promptMs'] == 8 and timing['predictedMs'] == 16
            assert told == [], 'A failed job must not be told as finished'
            with mock.patch.object(server, '_complete', lambda key, *_, **__: (key, 'complete')):
                results = server.complete_many([('one', 'p', 64), ('two', 'p', 64)], finished=finished)
                next(results)
                assert both.wait(10), 'A finished job waits until its caller asks for the next result'
                assert sorted(told, key=str) == [(key, server.job_timings[key]) for key in ('one', 'two')], told
                results.close()
            for invalid in (None, -1, float('nan'), float('inf'), True, 'unknown', 180_001, 10**400):
                response = {'choices': [{'finish_reason': 'stop', 'message': {'content': 'complete'}}],
                            'timings': {'prompt_ms': invalid, 'predicted_ms': invalid}}
                with mock.patch.object(server, '_request', return_value=response):
                    assert list(server.complete_many([('unknown', 'p', 64)])) == [('unknown', 'complete')]
                assert set(server.job_timings) == {'unknown'}, 'Timing from an earlier request leaked'
                assert server.job_timings['unknown']['promptMs'] is None
                assert server.job_timings['unknown']['predictedMs'] is None
                assert server.job_timings['unknown']['attempts'] == 1
            response['timings'] = {'prompt_ms': 180_000, 'predicted_ms': 1}
            with mock.patch.object(server, '_request', return_value=response):
                assert list(server.complete_many([('inconsistent', 'p', 64)])) == [('inconsistent', 'complete')]
            assert server.job_timings['inconsistent']['promptMs'] is None
            assert server.job_timings['inconsistent']['predictedMs'] is None
            server.close()
            server.close()
            assert process.terminated
            assert errors.getvalue().isascii()
            events = [json.loads(line) for line in errors.getvalue().splitlines()]
            assert events[0] == {**owner, 'ev': 't', 'stage': 'server-start', 'pid': 4321}, events
            ready, = (event for event in events if event.get('stage') == 'server-ready')
            assert ready.pop('ms') >= 0 and ready == {**owner, 'ev': 't', 'stage': 'server-ready'}, ready
            assert list(server.stderr_lines) == ['first line', 'บรรทัด "two"']
            assert events.count({'ev': 'llama', 'text': 'first line'}) == 1
            assert events.count({'ev': 'llama', 'text': 'บรรทัด "two"'}) == 1 and len(events) == 4, events

            def taken_away():
                yield 'last line'
                raise ValueError('I/O operation on closed file.')
            server._drain_stderr(taken_away())
            assert server.stderr_lines[-1] == 'last line'


def check_emphasis():
    for raw, expected in [('**word**', 'word'), ('*word*', 'word'), ('__word__', 'word'),
                          ('before **two words** after', 'before two words after'),
                          ('**unmatched', '**unmatched'), (r'\*literal\*', r'\*literal\*'),
                          ('2 * 3 * 4', '2 * 3 * 4'), ('*.txt and *.png', '*.txt and *.png'),
                          ('foo_bar_baz', 'foo_bar_baz'), ('***ambiguous***', '***ambiguous***')]:
        assert normalize_emphasis(raw, 'source') == expected, raw
        assert normalize_emphasis(raw, 'source * marker') == raw
    class Native:
        def tokenize(self, text): return [1, 2]
        def complete_many(self, jobs, **kwargs):
            for key, _, _ in jobs: yield key, '**word** *next* __last__'
    for native in (False, True):
        probe = Translator('unused', 'cpu')
        probe.engine = Native() if native else Engine('**word** *next* __last__')
        probe.using_native = native
        request = {'texts': ['source'], 'source': 'en', 'target': 'th', 'progress': True}
        for cached in (False, True):
            events = []
            result = probe.translate(request, lambda i, text: events.append((i, text)))
            assert result == ['word next last'] and events == [(0, result[0])]
        assert probe.translate({**request, 'texts': ['**literal**'], 'target': 'en'}) == ['**literal**']
    print('PASS: emphasis literals, native/compatibility, cache and progress/final equality.')


def check_translator_protocol():
    class FakeNative:
        def __init__(self):
            self.calls = []
            self.closed = False

        def tokenize(self, text):
            return [1, 2]

        def complete_many(self, jobs, grammar=None, **_):
            self.calls.append(list(jobs))
            jobs = list(jobs)
            for key, _, _ in reversed(jobs):
                yield key, f'translated-{key[-1]}'

        def close(self):
            self.closed = True

    native = FakeNative()
    probe = Translator('unused', 'auto')
    probe.engine, probe.using_native, probe.using_cuda = native, True, True
    events = []
    request = {'texts': ['one', 'two', 'one', ''], 'source': 'en',
               'target': 'th', 'progress': True}
    output = probe.translate(request, lambda index, text: events.append((index, text)))
    assert output == ['translated-one', 'translated-two', 'translated-one', '']
    assert sorted(index for index, _ in events) == [0, 1, 2, 3], events
    assert events.index((1, 'translated-two')) < events.index((0, 'translated-one')), events
    assert len(native.calls) == 1 and len(native.calls[0]) == 2
    events.clear()
    assert probe.translate({'texts': ['one', 'one'], 'source': 'en',
                            'target': 'th', 'progress': True},
                           lambda index, text: events.append((index, text))) == [
                               'translated-one', 'translated-one']
    assert events == [(0, 'translated-one'), (1, 'translated-one')], events
    assert len(native.calls) == 1, 'Cache hits must not run native inference.'

    contextual = {'texts': ['one', 'one'], 'contexts': ['[1] one\n[2] friend', '[1] one\n[2] lover'],
                  'source': 'ja-comic', 'target': 'th'}
    assert len(probe.translate(contextual)) == 2
    assert len(native.calls[-1]) == 2, 'Different passage meanings must not share a cache entry.'
    prompts = [prompt for _, prompt, _ in native.calls[-1]]
    assert 'friend' in prompts[0] and 'lover' in prompts[1]
    calls = len(native.calls)
    probe.translate(contextual)
    assert len(native.calls) == calls
    for invalid in ([], ['context'], [None, 'context'], 'context'):
        try:
            probe.translate({**contextual, 'contexts': invalid})
            raise AssertionError('Invalid passage context was accepted')
        except ValueError:
            pass

    class FailingNative(FakeNative):
        def complete_many(self, jobs, grammar=None, **_):
            jobs = list(jobs)
            yield jobs[0][0], 'native-first'
            self.close()
            raise NativeServerError('native request failed')

    with tempfile.TemporaryDirectory() as model_dir:
        (Path(model_dir) / 'model.gguf').touch()
        failed = FailingNative()
        fallback = Engine('legacy-rest')
        probe = Translator(model_dir, 'auto')
        probe.engine, probe.using_native, probe.using_cuda = failed, True, True

        def load_legacy(model):
            probe.engine = fallback
            probe.using_native = False
            probe.using_cuda = False

        probe._load_legacy = load_legacy
        events = []
        output = probe.translate({'texts': ['first', 'second'], 'source': 'en',
                                  'target': 'th', 'progress': True},
                                 lambda index, text: events.append((index, text)))
        assert output == ['native-first', 'legacy-rest'], output
        assert events == [(0, 'native-first'), (1, 'legacy-rest')], events
        assert failed.closed and probe.native_failed
        assert len(fallback.completions) == 1, 'Successful native results must survive fallback.'

    class TokenFailingNative(FakeNative):
        def tokenize(self, text):
            raise NativeServerError('native tokenizer stopped')

    with tempfile.TemporaryDirectory() as model_dir:
        (Path(model_dir) / 'model.gguf').touch()
        failed = TokenFailingNative()
        fallback = Engine('legacy-after-tokenize')
        probe = Translator(model_dir, 'auto')
        probe.engine, probe.using_native, probe.using_cuda = failed, True, True

        def load_after_token_failure(model):
            probe.engine = fallback
            probe.using_native = False
            probe.using_cuda = False

        probe._load_legacy = load_after_token_failure
        events = []
        output = probe.translate({'texts': ['text'], 'source': 'en', 'target': 'th',
                                  'progress': True},
                                 lambda index, text: events.append((index, text)))
        assert output == ['legacy-after-tokenize']
        assert events == [(0, 'legacy-after-tokenize')]
        assert failed.closed and probe.native_failed

    class TruncatedNative(FakeNative):
        def complete_many(self, jobs, grammar=None, **_):
            self.close()
            raise NativeServerError('Translation reached its output limit')
            yield

    probe = Translator('unused', 'cuda')
    truncated = TruncatedNative()
    probe.engine, probe.using_native, probe.using_cuda = truncated, True, True
    try:
        probe.translate({'texts': ['test'], 'source': 'en', 'target': 'th'})
        raise AssertionError('A partial native translation was accepted')
    except NativeServerError as error:
        assert 'output limit' in str(error)
    assert not probe.cache and truncated.closed

    for invalid in ('yes', 1, None):
        try:
            probe.translate({'texts': [], 'source': 'en', 'target': 'th',
                             'progress': invalid})
            raise AssertionError('Invalid progress was accepted')
        except ValueError as error:
            assert 'progress' in str(error)

    class ClosingTranslator:
        parallelism = 1

        def __init__(self):
            self.closed = False

        def close(self):
            self.closed = True

    closing = ClosingTranslator()
    serve(closing, io.StringIO(''), io.StringIO())
    assert closing.closed, 'EOF must close the translation engine.'
    class LimitedTranslator(ClosingTranslator):
        def translate(self, request, progress):
            if request.get('limit'):
                raise OutputLimitError('output limit')
            return ['complete']
    replies = io.StringIO()
    serve(LimitedTranslator(), io.StringIO('{}\n{"limit":true}\n{}\n'), replies)
    values = [json.loads(line) for line in replies.getvalue().splitlines()]
    assert values[0]['translations'] == values[2]['translations'] == ['complete']
    assert values[1] == {'error': 'output limit', 'errorCode': 'output_limit'}

    class ServingTranslator(ClosingTranslator):
        parallelism = 4

        def translate(self, request, callback):
            assert request['progress'] is True
            callback(1, 'second')
            callback(0, 'first')
            return ['first', 'second']

    serving = ServingTranslator()
    output = io.StringIO()
    serve(serving, io.StringIO(json.dumps({
        'texts': ['one', 'two'], 'source': 'en', 'target': 'th', 'progress': True,
    }) + '\n'), output)
    lines = [json.loads(line) for line in output.getvalue().splitlines()]
    assert lines == [
        {'index': 1, 'translation': 'second'},
        {'index': 0, 'translation': 'first'},
        {'translations': ['first', 'second'], 'parallelism': 4},
    ], lines
    assert serving.closed


def check_telemetry():
    """The app reads stderr only when it sets the variable to 1. No line may change a reply or hold page text."""
    class Native(CanonicalNative):
        def complete_many(self, jobs, finished, **_):
            results = list(super().complete_many(jobs, strict_completion=True))
            for key, _ in results:  # every slot is done before the first result is looked at
                if 'too long' in key[-1]:
                    raise OutputLimitError('No room for ' + key[-1])
                finished(key, self.job_timings[key])
            yield from results

    class Broken(io.StringIO):
        def write(self, text):
            raise OSError('The reader is gone.')

    owner, late = {'id': 17, 'gen': 42, 'pass': 7}, {'id': 18, 'gen': 0, 'pass': 0}
    blocks = [['MADEUP first', 'MADEUP ต้นฉบับ'], ['MADEUP second']]
    lines = '\n'.join([
        json.dumps({**owner, 'texts': ['\n'.join(passage) for passage in blocks], 'blocks': blocks,
                    'scopes': ['joined:2', 'independent'], 'source': 'en', 'target': 'th',
                    'canonical': True, 'cache': False, 'progress': True}),
        json.dumps({**late, 'texts': ['MADEUP third'], 'source': 'en', 'target': 'th', 'progress': True}),
        json.dumps({**late, 'texts': ['MADEUP too long'], 'source': 'en', 'target': 'th'}),
        json.dumps({'id': 'MADEUP', 'gen': True, 'texts': [], 'source': 'en', 'target': 'th'}),
        'MADEUP not JSON', '[]', ''])
    with tempfile.TemporaryDirectory() as directory:
        model = Path(directory)
        (model / 'model.gguf').write_bytes(b'fake model: never loaded')
        native_path = model / 'fake-native.exe'
        native_path.write_bytes(b'fake executable: never launched')

        def served(errors, output=None, **switch):
            probe = Translator(model, 'auto', native_path)
            probe.engine, probe.using_native, probe.using_cuda = Native(), True, True
            output = output or io.StringIO()
            with mock.patch.dict(os.environ), mock.patch('sys.stderr', errors), \
                 mock.patch('time.perf_counter', return_value=0):
                os.environ.pop('TSUZUKI_EVENT_LOG', None)
                os.environ.update(switch)
                serve(probe, io.StringIO(lines), output)
            return output.getvalue()

        quiet, logged, closed = io.StringIO(), io.StringIO(), io.StringIO()
        closed.close()
        replies = served(quiet)
        assert served(quiet, TSUZUKI_EVENT_LOG='0') == replies and quiet.getvalue() == '', quiet.getvalue()
        for errors in (logged, closed, Broken()):
            assert served(errors, TSUZUKI_EVENT_LOG='1') == replies, 'Timing lines changed a reply'
        both = io.StringIO()
        merged = served(both, both, TSUZUKI_EVENT_LOG='1').splitlines()
        assert all('"request-end"' in merged[index - 1] for index, text in enumerate(merged)
                   if text.startswith(('{"error"', '{"translations"'))), 'The app may stop the worker before it says how a request ended'
        final = [json.loads(line) for line in replies.splitlines()][2]
        first, second = (proof['sourceRevision'] for proof in final['canonical'])
        assert all(set(proof['timing']) == {'queueMs', 'httpMs', 'promptMs', 'predictedMs', 'attempts'}
                   for proof in final['canonical'])

        def line(owner, stage, **fields):
            return {**owner, 'ev': 't', 'stage': stage, **fields}
        generated = {'ms': 10, 'promptMs': None, 'predictedMs': 5, 'attempts': 1}
        assert logged.getvalue().isascii() and 'MADEUP' not in logged.getvalue()
        assert [json.loads(event) for event in logged.getvalue().splitlines()] == [
            line(owner, 'request-start', count=2), line(owner, 'tokenize', ms=0, count=2),
            line(owner, 'generate', passage=second, queueMs=1, **generated),
            line(owner, 'generate', passage=first, queueMs=0, **generated),
            line(owner, 'hash', ms=0), line(owner, 'request-end', ms=0, ok=True),
            line(late, 'request-start', count=1), line(late, 'tokenize', ms=0, count=1),
            line(late, 'generate', queueMs=0, **generated), line(late, 'request-end', ms=0, ok=True),
            line(late, 'request-start', count=1), line(late, 'tokenize', ms=0, count=1),
            line(late, 'request-end', ms=0, ok=False, error='OutputLimitError'),
            line({}, 'request-start', count=0), line({}, 'tokenize', ms=0, count=0), line({}, 'request-end', ms=0, ok=True),
            line({}, 'request-end', ms=0, ok=False, error='JSONDecodeError'),
            line({}, 'request-start', count=0), line({}, 'request-end', ms=0, ok=False, error='ValueError'),
        ], logged.getvalue()

    with tempfile.TemporaryDirectory() as empty:
        quiet, logged = (subprocess.run(command(empty), input=lines.encode('utf-8'), capture_output=True, timeout=180,
                                        env={**os.environ, 'TSUZUKI_EVENT_LOG': switch}) for switch in ('0', '1'))
    assert quiet.stdout == logged.stdout and quiet.stderr == b'', quiet.stderr
    events = [json.loads(event) for event in logged.stderr.decode('ascii').splitlines()]
    assert events[0] == {'ev': 't', 'stage': 'start', 'pid': events[0]['pid']} and type(events[0]['pid']) is int, events
    assert events[1] == line(owner, 'request-start', count=2) and events[2]['ms'] > 0, events
    print('PASS: timing lines leave replies unchanged, name their request, hold no page text and cannot fail a request.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--model', type=Path)
    args = parser.parse_args()
    sys.stdout.reconfigure(encoding='utf-8')
    check_manga_output_language()
    import names
    import vocabulary
    vocabulary.self_check()
    with mock.patch('vocabulary._load', return_value=[('TESTTERM', 'TESTPREFERRED', None, ['TESTWRONG'])]):
        prompt = Translator._canonical_prompt('ja', 'th', True, 'TESTTERM')
        assert 'TESTTERM translates to TESTPREFERRED\n' in prompt
        assert vocabulary.edit('TESTWRONG and TESTPREFERRED', 'TESTTERM') == 'TESTPREFERRED and TESTPREFERRED'
        assert vocabulary.edit('TESTWRONG', 'TESTTERM', terms=False) == 'TESTWRONG'
        assert 'TESTTERM translates to' not in Translator._canonical_prompt('ja', 'th', True, 'TESTTERM', use_sheet=False)
    with mock.patch('names.available', return_value=True), mock.patch('names.glossary', return_value=[('TESTNAME', 'TESTNAMEOUTPUT')]):
        for prompt in (Translator._canonical_prompt('ja', 'th', True, 'TESTNAME'),
                       Translator._prompt('ja', 'th', True, 'TESTNAME', context='TESTNAME')):
            assert 'TESTNAME translates to' not in prompt, 'proper names must not be injected as vocabulary'
    prompt = Translator._canonical_prompt('ja', 'th', True, 'あー\nこっちに落ちてる', balloons=2)
    assert prompt.endswith(':\n\nあー こっちに落ちてる') and Translator._balloon_count('joined:2', 'a\nb') == 2
    assert Translator._balloon_count('independent', 'a\nb') == 1 and Translator._balloon_count('joined:3', 'a\nb') == 1
    print('PASS: general terminology and no-sheet prompt; connected balloons translated as one utterance.')
    with tempfile.TemporaryDirectory() as empty:
        replies = run(empty, [
            'invalid json',
            '[]',
            json.dumps({'texts': [42], 'source': 'ko', 'target': 'en'}),
            json.dumps({'texts': ['hello'], 'source': 'en', 'target': 'th'}),
        ])
        assert all('error' in reply for reply in replies), replies
        assert 'Local model is missing' in replies[-1]['error'], replies[-1]

    configured = {}

    class ConfiguredEngine:
        def __init__(self, **kwargs):
            configured.update(kwargs)

        def close(self):
            pass

    with tempfile.TemporaryDirectory() as model_dir:
        (Path(model_dir) / 'model.gguf').touch()
        missing_native = Path(model_dir) / 'missing-server.exe'
        llama_stub = types.SimpleNamespace(Llama=ConfiguredEngine,
                                           llama_supports_gpu_offload=lambda: True)
        with mock.patch.dict(sys.modules, {'llama_cpp': llama_stub}):
            Translator(model_dir, 'cuda', native_path=missing_native).load()
    assert configured['n_batch'] == 128 and configured['n_ubatch'] == 64, configured
    configured.clear()
    with tempfile.TemporaryDirectory() as model_dir:
        model_dir = Path(model_dir)
        (model_dir / 'model.gguf').touch()
        available_native = model_dir / 'llama-server.exe'
        available_native.touch()
        llama_stub = types.SimpleNamespace(Llama=ConfiguredEngine,
                                           llama_supports_gpu_offload=lambda: True)
        with mock.patch.dict(sys.modules, {'llama_cpp': llama_stub}), \
             mock.patch('worker.NativeServer') as native_constructor:
            cpu = Translator(model_dir, 'cpu', native_path=available_native)
            cpu.load()
            native_constructor.assert_not_called()
    assert configured['n_gpu_layers'] == 0, configured

    completions = []

    class RecordingEngine(Engine):
        def create_chat_completion(self, **kwargs):
            completions.append(kwargs)
            return super().create_chat_completion(**kwargs)

    class MissingCuda(Engine):
        def create_chat_completion(self, **kwargs):
            raise RuntimeError('CUDA allocation failed')

    class Truncated(Engine):
        def create_chat_completion(self, **kwargs):
            return {'choices': [{'finish_reason': 'length',
                                 'message': {'content': 'partial'}}]}

    probe = Translator('unused', 'auto')
    probe.engine, probe.using_cuda = MissingCuda(), True
    probe.load = lambda: setattr(probe, 'engine', RecordingEngine())
    assert probe.complete('test', 137)['choices'][0]['message']['content'] == 'translated'
    assert probe.device == 'cpu'
    assert completions[-1]['max_tokens'] == 137, completions[-1]
    probe.engine, probe.load = Truncated(), lambda: None
    try:
        probe.translate({'texts': ['test'], 'source': 'en', 'target': 'th'})
        raise AssertionError('A partial translation was accepted')
    except ValueError as error:
        assert 'output limit' in str(error)
    assert not probe.cache, 'Partial translations must not enter the cache.'

    check_native_client()
    check_translator_protocol()
    check_emphasis()
    check_canonical_protocol()
    check_telemetry()
    print('PASS: invalid input stays in sync; native runtime is authenticated and loopback-only; '
          'bounded batches, indexed progress, duplicate/cache mapping, fallback, truncation, close and EOF pass.')
    if not args.model:
        return

    for source, target in [('MODEL_CARD.md', 'MODEL_CARD.md'),
                           ('LICENSE-APACHE-2.0.txt', 'LICENSE.txt'),
                           ('ATTRIBUTION.md', 'ATTRIBUTION.md')]:
        assert (args.model / target).read_bytes() == (
            Path(__file__).parent / 'attribution' / source).read_bytes(), target
    process = subprocess.Popen(command(args.model), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, text=True, encoding='utf-8')

    def request(source, target, texts):
        started = __import__('time').perf_counter()
        process.stdin.write(json.dumps({'texts': texts, 'source': source, 'target': target}) + '\n')
        process.stdin.flush()
        line = process.stdout.readline()
        assert line, process.stderr.read()
        reply = json.loads(line)
        assert 'error' not in reply, reply
        output = reply['translations']
        assert len(output) == len(texts) and all(output), reply
        print(json.dumps({
            'pair': source + '->' + target,
            'seconds': round(__import__('time').perf_counter() - started, 3),
            'parallelism': reply['parallelism'],
            'translations': output,
        }, ensure_ascii=False))
        return reply

    try:
        warmup = request('ja-comic', 'th', [])
        installed_native = (Path(__file__).resolve().parent.parent /
                            '.tools/llama-server/llama-server.exe').is_file()
        expected_parallelism = 4 if installed_native else 1
        assert warmup['parallelism'] == expected_parallelism, (
            'Native runtime was installed but the worker silently used its fallback.')
        print(f'BACKEND: {"native llama-server" if warmup["parallelism"] == 4 else "legacy llama_cpp"}')
        samples = {'en': 'The train leaves at 9.', 'ja': '電車は9時に出発します。',
                   'ko': '기차는 9시에 출발합니다.', 'th': 'รถไฟออกตอน 9 โมง'}
        for source, text in samples.items():
            for target in samples:
                if source == target:
                    continue
                output = request(source, target, [text])['translations'][0]
                assert output != text
                if target == 'th':
                    assert any('\u0e00' <= character <= '\u0e7f' for character in output)
                if target == 'ko':
                    assert any('\uac00' <= character <= '\ud7a3' for character in output)
                if target == 'ja':
                    assert any('\u3040' <= character <= '\u30ff' for character in output)
        first = request('ja-vert', 'th-TH',
                        ['本日は君に当院の当直のアルバイトをお願いする'])['translations']
        assert 'พาร์ทไทม์' in first[0] and 'โรงพยาบาล' in first[0], (
            'The work and hospital meanings must survive.')
        assert request('ja-comic', 'th',
                       ['本日は君に当院の当直のアルバイトをお願いする'])['translations'] == first
        assert request('en-US', 'en', ['Unchanged.'])['translations'] == ['Unchanged.']
        print('PASS: all twelve directions; region tags; cache; semantic work/hospital check; '
              'numeric loopback is the only permitted network destination.')
    finally:
        process.stdin.close()
        try:
            process.wait(timeout=30)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()

    if installed_native:
        models = list(args.model.glob('*.gguf'))
        assert len(models) == 1
        token_server = NativeServer(
            Path(__file__).resolve().parent.parent / '.tools/llama-server/llama-server.exe',
            models[0])
        try:
            token_server.start()
            source9 = 'これまでは「父から子へ」が基本とされていた皇位継承がーー'
            assert len(token_server.tokenize(source9)) == 22
            boundary = '父🙂' * 128
            assert len(token_server.tokenize(boundary)) == 512
            assert len(token_server.tokenize(boundary + '父')) == 513
        finally:
            token_server.close()
        print('PASS: native raw Unicode token counts match the Python contract at source9 and '
              'the 512/513 input boundary.')


def check_manga_output_language():
    allowed = re.compile(THAI_MANGA_GRAMMAR.split('::=', 1)[1].strip())
    for start, end in ((0x00c0, 0x024f), (0x0300, 0x036f), (0x1e00, 0x1eff)):
        assert all(allowed.fullmatch(chr(code)) is None for code in range(start, end + 1))
    assert allowed.fullmatch(''.join(chr(code) for code in range(32, 127)))
    assert allowed.fullmatch('ไทย “ASCII @name 123”♥')
    assert allowed.fullmatch('gi\u0300') is None
    assert allowed.fullmatch('gi\u034f\u036f') is None
    assert allowed.fullmatch('กี่ น้ำ Thai gi') is not None
    assert all(allowed.fullmatch(char) is None for char in '。「」〜あア漢한')
    class Native:
        def tokenize(self, text): return [1, 2]
        def complete_many(self, jobs, grammar=None, **_):
            assert grammar is None or grammar == THAI_MANGA_GRAMMAR
            for key, _, _ in jobs:
                yield key, 'กด “ชอบ♥”' if grammar else 'กด “いいね♥”'

    probe = Translator('unused', 'auto')
    probe.engine, probe.using_native = Native(), True
    request = {'texts': ['「いいね♥」'], 'source': 'ja-comic', 'target': 'th'}
    assert probe.translate(request) == ['กด “ชอบ♥”']
    assert probe.translate(request) == ['กด “ชอบ♥”'], 'Cached result lost the translated label'
    probe.cache.clear()
    assert probe.translate({**request, 'source': 'ja'}) == ['กด “いいね♥”']
    captured = []
    class Grammar:
        @staticmethod
        def from_string(value, verbose=False):
            captured.append(value)
            return 'compiled-grammar'
    class Legacy(Engine):
        def create_chat_completion(self, **kwargs):
            assert kwargs['grammar'] == 'compiled-grammar'
            return super().create_chat_completion(**kwargs)
    probe.engine, probe.using_native = Legacy(), False
    probe.cache.clear()
    with mock.patch.dict(sys.modules, {'llama_cpp': types.SimpleNamespace(LlamaGrammar=Grammar)}):
        probe.translate(request)
    assert captured == [THAI_MANGA_GRAMMAR]
    print('PASS: Japanese manga to Thai constrains both native and legacy generation before caching; normal text stays unchanged.')



def check_canonical_protocol():
    class CanonicalEngine(Engine):
        metadata = {'tokenizer.chat_template': "{{ bos_token }}{% for message in messages %}{{ message['role'] }}:{{ message['content'] }}{% endfor %}assistant:"}
        _model = types.SimpleNamespace(token_get_text=lambda token: {1: 'BOS', 2: 'EOS'}[token])
        prompt_size = 32
        reason = 'stop'
        def token_bos(self): return 1
        def token_eos(self): return 2
        def tokenize(self, text, **options):
            if text.startswith(b'BOS'):
                assert options == {'add_bos': False, 'special': True}
                self.checked_prompt = text
                return list(range(self.prompt_size))
            return [1, 2]
        def create_completion(self, **options):
            assert options['prompt'] == list(range(self.prompt_size)), 'Different prompt dispatched from checked template'
            self.completions.append(options)
            return {'choices': [{'finish_reason': self.reason, 'text': '**ข้อความครบทั้งหมด**'}]}
    with tempfile.TemporaryDirectory() as directory:
        model = Path(directory)
        (model / 'model.gguf').write_bytes(b'fake model: never loaded')
        native_path = model / 'fake-native.exe'
        native_path.write_bytes(b'fake executable: never launched')
        blocks = [[' first unchanged ', 'second'], ['third', 'fourth', 'fifth'], ['neighbor']]
        request = {'texts': ['\n'.join(passage) for passage in blocks], 'blocks': blocks,
                   'scopes': ['joined:2', 'joined:3', 'independent'], 'source': 'en', 'target': 'th',
                   'canonical': True, 'cache': False, 'progress': True}
        native = CanonicalNative()
        probe = Translator(model, 'auto', native_path)
        probe.engine, probe.using_native, probe.using_cuda = native, True, True
        events = []
        values = probe.translate(request, lambda index, text, proof: events.append((index, text, proof)))
        assert all('*' not in text for text in values)
        assert all(values[index] == text for index, text, _ in events)
        assert [index for index, _, _ in events] == [2, 1, 0]
        assert len(native.calls) == 3 and not probe.cache
        for index, ((key, prompt, output_limit), proof) in enumerate(zip(native.calls, probe.reply_metadata)):
            tail = (' '.join(block.strip() for block in blocks[index])
                    if request['scopes'][index].startswith('joined:') else request['texts'][index])
            assert prompt.endswith(tail) and key[-1] == request['texts'][index]
            assert 'neighbor' not in prompt if index < 2 else True
            expected = ''.join(f'{len(text.encode("utf-8"))}:{text}' for text in [request['scopes'][index], *blocks[index]])
            assert proof['sourceRevision'] == hashlib.sha256(expected.encode('utf-8')).hexdigest().upper()
            assert proof['finishReason'] == 'stop' and proof['promptTokens'] + output_limit <= 2048
            assert len(proof['configurationIdentity']) == 64
            assert proof['timing']['queueMs'] == index and proof['timing']['promptMs'] is None
            assert events[2 - index][2]['timing'] == proof['timing'], 'Staged/final per-key timings changed'
        original_identity = probe.reply_metadata[0]['configurationIdentity']
        with mock.patch('worker.THAI_MANGA_GRAMMAR_REVISION', 'thai-manga-v2'):
            assert probe._configuration_identity() != original_identity, 'Old grammar must not reuse canonical translations'
        probe.translate(request)
        assert len(native.calls) == 6, 'Worker canonical cache must be disabled; host owns cancellation-safe reuse'
        output = io.StringIO()
        serve(probe, io.StringIO(json.dumps(request) + '\n'), output)
        frames = [json.loads(line) for line in output.getvalue().splitlines()]
        assert len(frames) == 4 and all('canonical' in frame for frame in frames)
        assert frames[-1]['activeConfigurationIdentity'] == original_identity

        class SheetNative(CanonicalNative):
            def complete_many(self, jobs, grammar=None, strict_completion=False, **_):
                assert strict_completion
                self.calls.extend(jobs)
                for key, _, _ in jobs: yield key, '**ผิด.**'
        sheet_native = SheetNative()
        sheet_probe = Translator(model, 'auto', native_path)
        sheet_probe.engine, sheet_probe.using_native, sheet_probe.using_cuda = sheet_native, True, True
        sheet_request = {'texts': ['人名', '人名'], 'blocks': [['人名'], ['人名']],
                         'scopes': ['independent', 'independent'], 'source': 'ja-comic', 'target': 'th',
                         'canonical': True, 'cache': False, 'suppressSheet': [False, True]}
        with mock.patch('names.available', return_value=False), \
                mock.patch('vocabulary._load', return_value=[('人名', 'ถูก', None, ['ผิด'])]):
            assert sheet_probe.translate(sheet_request) == ['ถูก', 'ผิด.']
            assert len(sheet_native.calls) == 2
            assert '人名 translates to ถูก' in sheet_native.calls[0][1]
            assert '人名 translates to ถูก' not in sheet_native.calls[1][1]
            for invalid in ([], [True], [False, 1], 'yes'):
                try:
                    sheet_probe.translate({**sheet_request, 'suppressSheet': invalid})
                    raise AssertionError('Invalid sheet suppression flags accepted')
                except ValueError: pass
        sheet_probe.close()

        engine = CanonicalEngine()
        probe = Translator(model, 'cpu', native_path)
        probe.engine = engine
        result = probe.translate(request)
        assert result == ['ข้อความครบทั้งหมด'] * 3 and len(engine.completions) == 3
        assert probe.reply_metadata[0]['configurationIdentity'] != original_identity
        assert not probe.cache
        engine.prompt_size = 1920
        probe.translate({**request, 'texts': ['boundary'], 'blocks': [['boundary']], 'scopes': ['independent']})
        calls = len(engine.completions)
        engine.prompt_size = 1921
        try:
            probe.translate(request)
            raise AssertionError('Complete-template/output overflow dispatched')
        except ValueError as error: assert 'complete prompt' in str(error)
        assert len(engine.completions) == calls
        engine.prompt_size, engine.reason = 32, 'length'
        try:
            probe.translate(request)
            raise AssertionError('Limit stop became a canonical result')
        except ValueError as error: assert 'output limit' in str(error)
        assert not probe.cache and all(proof is None for proof in probe.reply_metadata)
        for invalid in ({'contexts': ['unrelated'] * 3}, {'cache': True}, {'blocks': [['changed'], *blocks[1:]]}):
            try:
                probe.translate({**request, **invalid})
                raise AssertionError('Canonical source contract accepted rewritten/contextual input')
            except ValueError: pass
        probe.close()
    print('PASS: canonical native/compatibility ordered passages, unrelated-neighbor exclusion, full template capacity, stop/config/source proof, uncached worker and limit rejection.')

if __name__ == '__main__':
    main()
