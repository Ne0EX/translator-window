"""Check protocol 2 against a stand-in for llama-server; --model adds real inference with loopback-only networking."""

import argparse
import contextlib
import hashlib
import http.client
import http.server
import io
import json
import os
import random
import re
from pathlib import Path
import select
import socket
import socketserver
import subprocess
import sys
import tempfile
import threading
import time
import types
from unittest import mock

import native_server
from native_server import Caller, EmptyTranslationError, NativeServer, NativeServerError, OutputLimitError
import vocabulary
import worker
from worker import THAI_MANGA_GRAMMAR, InvalidRequest, Job, PythonRuntime, Service, Translator, normalize_emphasis

START = {'v': 2, 'id': 1, 'op': 'start'}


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


def passage(number, *blocks, **fields):
    return {'v': 2, 'id': number, 'op': 'translate', 'text': '\n'.join(blocks), 'blocks': list(blocks),
            'scope': f'joined:{len(blocks)}' if len(blocks) > 1 else 'independent', 'source': 'en', 'target': 'th', **fields}


def until(holds):
    deadline = time.monotonic() + 30
    while not holds():
        assert time.monotonic() < deadline, 'Nothing happened for 30 seconds.'
        time.sleep(0.002)


def refused(kind, action, *arguments):
    """The error of exactly this kind that the action must end with."""
    try:
        result = action(*arguments)
    except Exception as error:
        assert type(error) is kind, repr(error)
        return error
    raise AssertionError(f'{result!r} instead of {kind.__name__}')


class App:
    """The app's end of protocol 2: it is the worker's stdout, and read takes a line to the worker."""

    def __init__(self):
        self.text, self.events, self.sent, self.at = '', [], [], {}
        self.journal, self.over, self.news = [], False, threading.Condition()

    def write(self, text):
        with self.news:
            *lines, self.text = (self.text + text).split('\n')
            for event in map(json.loads, filter(str.strip, lines)):
                self.at[event.get('id')] = time.monotonic()
                self.events.append(event)
                self.journal.append(event)  # A check can give two streams the same journal.
            self.news.notify_all()

    def flush(self):
        pass

    def send(self, *requests):
        for request in requests:
            if request['op'] != 'cancel':
                self.sent.append(request['id'])
            self.read(json.dumps(request).encode('utf-8'))

    def cancel(self, *numbers):
        self.send({'v': 2, 'op': 'cancel', 'ids': list(numbers)})

    def ended(self, *numbers):
        """The last lines of these requests."""
        with self.news:
            last = lambda: {event['id']: event for event in self.events}
            self.news.wait_for(lambda: self.over or set(numbers) <= set(last()), 60)
            assert set(numbers) <= set(last()), (numbers, self.events)
            return [last()[number] for number in numbers]

    def settle(self):
        """Every request ended once and nothing came after its end: this worker has no other lines."""
        self.ended(*self.sent)
        assert sorted(event['id'] for event in self.events) == sorted(self.sent), self.events


class Process(App):
    """A real worker process. Its stdin stays open until leave(), because the end of stdin cancels everything."""

    def __init__(self, arguments, **environment):
        super().__init__()
        self.process = subprocess.Popen(arguments, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                        env={**os.environ, **environment})
        self.errors = []
        self.pumps = [threading.Thread(target=pump, daemon=True) for pump in (self.pump_output, self.pump_errors)]
        for pump in self.pumps:
            pump.start()

    def pump_output(self):
        for line in self.process.stdout:
            self.write(line.decode('utf-8'))
        with self.news:
            self.over = True
            self.news.notify_all()

    def pump_errors(self):
        for line in self.process.stderr:
            self.errors.append(line.decode('utf-8', 'replace').rstrip())

    def read(self, line):
        self.process.stdin.write(line + b'\n')
        self.process.stdin.flush()

    def logged(self):
        return [json.loads(line) for line in self.errors if line.startswith('{')]

    def leave(self):
        """The exit code after the end of stdin, and the seconds until then."""
        began = time.monotonic()
        self.process.stdin.close()
        try:
            code = self.process.wait(timeout=30)
        except subprocess.TimeoutExpired:
            self.process.kill()
            raise
        took = time.monotonic() - began
        for pump in self.pumps:
            pump.join(10)
        return code, took


def said(text, reason='stop', timings={'prompt_ms': 4, 'predicted_ms': 8}):
    """The events of a streamed completion as b11146 sends them, the text in two parts."""
    half = len(text) // 2
    return [{'choices': [{'delta': {'role': 'assistant', 'content': None}, 'finish_reason': None}]},
            *({'choices': [{'delta': {'content': part}, 'finish_reason': None}]} for part in (text[:half], text[half:])),
            {'choices': [{'delta': {}, 'finish_reason': reason}], 'timings': timings}]


def token_count(content, special):
    """2 tokens for a text and 40 for a prompt, unless the text itself names a number."""
    named = re.search(r'(\d+) prompt tokens' if special else r'(\d+) tokens', content)
    return int(named[1]) if named else 40 if special else 2


class Call(http.server.BaseHTTPRequestHandler):
    """One line to the stand-in. path and body are those of the request in hand."""
    protocol_version = 'HTTP/1.1'

    def setup(self):
        super().setup()
        self.server.lines.append(self.connection)

    def log_message(self, *arguments):
        pass

    def hold(self, gate):
        """Stay busy until the gate opens. Like llama-server it lets go when the client closes the request."""
        while not gate.wait(0.002):
            if select.select([self.connection], [], [], 0)[0]:
                self.server.left.append(self.path)
                raise ConnectionAbortedError

    def do_POST(self):
        server, size = self.server, int(self.headers.get('Content-Length', 0))
        self.body = json.loads(self.rfile.read(size)) if size else None
        server.calls.append((self.path, self.body, self.headers['Authorization']))
        server.before(self)
        if self.path == '/v1/chat/completions':
            reply = server.complete(self, self.body['messages'][0]['content'].rsplit('\n\n', 1)[-1])
        elif self.path == '/tokenize':
            reply = {'tokens': list(range(token_count(self.body['content'], self.body['parse_special'])))}
        elif self.path == '/apply-template':
            reply = {'prompt': 'BOS:user:' + self.body['messages'][0]['content'] + ':assistant:'}
        else:
            reply = {'/health': {'status': 'ok'}, '/props': server.props}[self.path]
        if isinstance(reply, int):
            return self.send_error(reply)
        self.send_response(200)
        if isinstance(reply, dict):
            reply = json.dumps(reply).encode('utf-8')
            self.send_header('Content-Length', str(len(reply)))
            self.end_headers()
            return self.wfile.write(reply)
        if isinstance(reply, list):
            reply = b''.join(b'data: %s\n\n' % json.dumps(event).encode('utf-8') for event in reply) + b'data: [DONE]\n\n'
        self.send_header('Transfer-Encoding', 'chunked')
        self.end_headers()
        for part in (reply[:70], reply[70:], b''):
            self.wfile.write(b'%x\r\n%s\r\n' % (len(part), part))

    do_GET = do_POST


class StandIn(socketserver.ThreadingTCPServer):
    """llama-server without a model: HTTP on loopback, completions that a check scripts, and the process that Popen returns."""
    daemon_threads, request_queue_size = True, 64
    pid, returncode, command = 4321, None, None

    def __init__(self, model, complete=None, errors='', port=0):
        super().__init__(('127.0.0.1', port), Call)
        self.port, self.stderr = self.server_address[1], io.StringIO(errors)
        self.props = {'model_path': str(model), 'total_slots': 4}
        self.complete = complete or (lambda call, text: said('ครบ ' + text))
        self.before = lambda call: None
        self.calls, self.lines, self.left = [], [], []
        threading.Thread(target=self.serve_forever, args=(0.01,), daemon=True).start()

    def handle_error(self, request, client_address):
        pass  # A client that left.

    def asked(self, path='/v1/chat/completions'):
        return [body for called, body, _ in self.calls if called == path]

    def launch(self, arguments, **options):
        assert self.command is None, 'llama-server was started twice'
        self.command, self.options = arguments, options
        return self

    def poll(self):
        return self.returncode

    def wait(self, timeout=None):
        return self.returncode

    def terminate(self, code=0):
        if self.returncode is None:
            self.returncode = code
            self.shutdown()
            self.server_close()
            for line in self.lines:
                with contextlib.suppress(OSError):
                    line.shutdown(socket.SHUT_RDWR)
                line.close()


@contextlib.contextmanager
def stand_in(complete=None, errors=''):
    """A stand-in, and a folder with a model and a llama-server.exe that starts it."""
    with tempfile.TemporaryDirectory() as folder:
        folder = Path(folder)
        (folder / 'model.gguf').write_bytes(b'fake model: never loaded')
        (folder / 'llama-server.exe').write_bytes(b'fake executable: never launched')
        server = StandIn(folder / 'model.gguf', complete, errors)
        server.folder = folder
        with mock.patch.object(NativeServer, '_free_port', return_value=server.port), \
             mock.patch.object(native_server.subprocess, 'Popen', side_effect=server.launch):
            try:
                yield server
            finally:
                server.terminate()


@contextlib.contextmanager
def service(complete=None, device='auto', fault=(None, 0)):
    """A worker in this process, between the app's end and a stand-in for llama-server."""
    with stand_in(complete) as server:
        app = App()
        app.translator = Translator(server.folder, device, server.folder / 'llama-server.exe')
        app.service = Service(app.translator, app, fault)
        app.read = app.service.read
        try:
            yield app, server
            app.settle()
        finally:
            app.service.close()


class Llama:
    """The embedded runtime without a model."""
    metadata = {'tokenizer.chat_template': "{{ bos_token }}{% for message in messages %}{{ message['role'] }}:{{ message['content'] }}{% endfor %}assistant:"}
    _model = types.SimpleNamespace(token_get_text=lambda token: {1: 'BOS', 2: 'EOS'}[token])

    def __init__(self, reason='stop', gate=None):
        self.reason, self.gate, self.completions, self.busy = reason, gate, [], False

    def token_bos(self):
        return 1

    def token_eos(self):
        return 2

    def tokenize(self, text, **options):
        assert not self.busy, 'Two jobs share the embedded runtime.'
        special = text.startswith(b'BOS')
        assert options == ({'add_bos': False, 'special': True} if special else {})
        tokens = list(range(token_count(text.decode('utf-8'), special)))
        if special:
            self.checked, self.source = tokens, text.decode('utf-8').removesuffix('assistant:').rsplit('\n\n', 1)[-1]
        return tokens

    def create_completion(self, **options):
        assert options['prompt'] == self.checked, 'Different prompt dispatched from checked template'
        assert not self.busy, 'Two jobs share the embedded runtime.'
        self.busy = True
        self.completions.append((self.source, options))
        while self.gate is not None and not self.gate.wait(0.002) and not options['stopping_criteria']([0], []):
            pass  # The next token.
        self.busy = False
        return {'choices': [{'finish_reason': self.reason, 'text': '**ครบ** ' + self.source}]}


def validated(request):
    job = Job(request, time.perf_counter())
    job.validate()
    return job


def check_native_client():
    errors, caller = io.StringIO(), Caller()
    times = lambda: {'queueMs': 0, 'httpMs': 0, 'promptMs': 0, 'predictedMs': 0, 'attempts': 0}
    with stand_in(errors='first line\nบรรทัด "two"\n') as server, \
         mock.patch.dict(os.environ, {'TSUZUKI_EVENT_LOG': '1'}), mock.patch('sys.stderr', errors):
        client = NativeServer(server.folder / 'llama-server.exe', server.folder / 'model.gguf')
        client.start()
        assert client.tokenize(caller, '父→子🙂') == [0, 1]
        assert server.asked('/tokenize') == [{'content': '父→子🙂', 'add_special': True, 'parse_special': False}]
        assert len(client.chat_prompt_tokens(caller, 'whole passage')) == 40
        assert server.asked('/apply-template') == [
            {'messages': [{'role': 'user', 'content': 'whole passage'}], 'add_generation_prompt': True}]
        assert server.asked('/tokenize')[-1] == {
            'content': 'BOS:user:whole passage:assistant:', 'add_special': True, 'parse_special': True}
        for flag in ('--offline', '--no-webui', '--no-agent', '--no-slots', '--cont-batching', '--no-cache-prompt'):
            assert flag in server.command, server.command
        for flag, value in (('--host', '127.0.0.1'), ('--port', str(server.port)), ('--parallel', '4'), ('--kv-unified-per-slot', '2048'),
                            ('--load-mode', 'none'), ('--cache-ram', '0'), ('--batch-size', '128'), ('--ubatch-size', '64')):
            assert server.command[server.command.index(flag) + 1] == value, (flag, server.command)
        assert server.options['env']['LLAMA_API_KEY'] == client.api_key
        assert {key for _, _, key in server.calls} == {f'Bearer {client.api_key}'}

        # A looping decode that hits the cap gets one stricter retry; a second cap still fails the passage.
        replies = iter([said('วนไป', 'length'), said(' ครบ\n'), said('วนไป', 'length'), said('วนไป', 'length')])
        server.complete = lambda call, text: next(replies)
        timing = times()
        assert client.complete(caller, 'p', 64, 'root ::= .', timing) == 'ครบ'
        assert timing.pop('httpMs') > 0 and timing == {'queueMs': 0, 'promptMs': 8, 'predictedMs': 16, 'attempts': 2}, timing
        assert 'output limit' in str(refused(OutputLimitError, client.complete, caller, 'p', 64, None, times()))
        first, second, third, _ = server.asked()
        assert first == {'messages': [{'role': 'user', 'content': 'p'}], 'temperature': 0, 'top_p': 0.6, 'top_k': 20, 'repeat_penalty': 1.05,
                         'max_tokens': 64, 'cache_prompt': False, 'stream': True, 'grammar': 'root ::= .'}, first
        assert second == {**first, 'repeat_penalty': 1.3} and third == {**first, 'grammar': ''}
        assert len(server.lines) == 2, 'The calls of one job share a line, and the start used the other.'

        def lost(call, text):
            raise ConnectionAbortedError
        cut = b''.join(b'data: %s\n\n' % json.dumps(event).encode('utf-8') for event in said('ครบ'))
        for reply, kind in ((said('ครบ', None), ValueError), (said('ครบ', 'tool_calls'), ValueError), (said(' \n'), EmptyTranslationError),
                            ([], NativeServerError), ([{'error': {'code': 500}}], NativeServerError), ([{'choices': [None]}], NativeServerError),
                            ([{'choices': [{'delta': {'content': 5}, 'finish_reason': 'stop'}]}], NativeServerError), ([5], NativeServerError),
                            (b'data: {"choices"\n\ndata: [DONE]\n\n', NativeServerError), (cut, NativeServerError), (b'', NativeServerError),
                            (500, NativeServerError), (lost, NativeServerError)):
            server.complete = reply if callable(reply) else lambda call, text: reply
            refused(kind, client.complete, caller, 'p', 64, None, times())
            assert client.alive(caller), 'A bad reply is not a dead server.'
        for invalid in (None, -1, float('nan'), float('inf'), True, 'unknown', 180_001, 10**400):
            server.complete = lambda call, text: said('ครบ', timings={'prompt_ms': invalid, 'predicted_ms': 8})
            timing = times()
            assert client.complete(caller, 'p', 64, None, timing) == 'ครบ'
            assert timing['promptMs'] is None and timing['predictedMs'] == 8 and timing['attempts'] == 1, timing
        for timings in ({'prompt_ms': 180_000, 'predicted_ms': 1}, None):
            server.complete = lambda call, text: said('ครบ', timings=timings)
            timing = times()
            assert client.complete(caller, 'p', 64, None, timing) == 'ครบ'
            assert timing['promptMs'] is timing['predictedMs'] is None, timing
        client.close()
        client.close()
        assert server.returncode == 0 and not client.alive(caller)
        refused(NativeServerError, client.start)
        assert errors.getvalue().isascii()
        events = [json.loads(line) for line in errors.getvalue().splitlines()]
        assert events[0] == {'ev': 't', 'stage': 'server-start', 'pid': 4321}, events
        ready, = (event for event in events if event.get('stage') == 'server-ready')
        assert ready.pop('ms') >= 0 and ready == {'ev': 't', 'stage': 'server-ready'}, ready
        assert list(client.stderr_lines) == ['first line', 'บรรทัด "two"']
        assert events.count({'ev': 'llama', 'text': 'first line'}) == 1
        assert events.count({'ev': 'llama', 'text': 'บรรทัด "two"'}) == 1 and len(events) == 4, events

        def taken_away():
            yield 'last line'
            raise ValueError('I/O operation on closed file.')
        client._drain_stderr(taken_away())
        assert client.stderr_lines[-1] == 'last line'

    for wrong, message in (({'model_path': 'other.gguf'}, 'Another service'), ({'total_slots': 1}, 'slot count')):
        with stand_in() as server:
            server.props.update(wrong)
            client = NativeServer(server.folder / 'llama-server.exe', server.folder / 'model.gguf')
            assert message in str(refused(NativeServerError, client.start)) and server.returncode == 0
    with stand_in() as server:
        server.returncode = 1
        client = NativeServer(server.folder / 'llama-server.exe', server.folder / 'model.gguf')
        assert 'stopped during startup' in str(refused(NativeServerError, client.start))
    print('PASS: native client is authenticated and loopback-only, streams, retries once, and names every bad reply.')


def check_emphasis():
    for raw, expected in [('**word**', 'word'), ('*word*', 'word'), ('__word__', 'word'),
                          ('before **two words** after', 'before two words after'),
                          ('**unmatched', '**unmatched'), (r'\*literal\*', r'\*literal\*'),
                          ('2 * 3 * 4', '2 * 3 * 4'), ('*.txt and *.png', '*.txt and *.png'),
                          ('foo_bar_baz', 'foo_bar_baz'), ('***ambiguous***', '***ambiguous***')]:
        assert normalize_emphasis(raw, 'source') == expected, raw
        assert normalize_emphasis(raw, 'source * marker') == raw
    with service(lambda call, text: said('**word** *next* __last__')) as (app, _):
        app.send(passage(1, 'source'), passage(2, 'source * marker'))
        assert [reply['translation'] for reply in app.ended(1, 2)] == ['word next last', '**word** *next* __last__']
    print('PASS: emphasis literals.')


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
    pairs = [('ja-comic', 'th'), ('ja', 'th'), ('ja-comic', 'en'), ('ko-comic', 'th')]
    requests = [passage(number, '「いいね♥」', source=source, target=target) for number, (source, target) in enumerate(pairs, 1)]
    with service() as (app, server):
        for request in requests:
            app.send(request)
            app.ended(request['id'])
        assert [body['grammar'] for body in server.asked()] == [THAI_MANGA_GRAMMAR, '', '', '']
        import llama_cpp
        llama = Llama()
        with mock.patch.object(llama_cpp.LlamaGrammar, 'from_string', lambda value, verbose: ('compiled', value)):
            for request in requests:
                app.translator.translate(validated(request), PythonRuntime(llama, False))
        assert [options.get('grammar') for _, options in llama.completions] == [('compiled', THAI_MANGA_GRAMMAR), None, None, None]
    print('PASS: Japanese manga to Thai constrains both native and legacy generation; normal text stays unchanged.')


def check_prompts():
    vocabulary.self_check()
    with mock.patch('vocabulary._load', return_value=[('TESTTERM', 'TESTPREFERRED', None, ['TESTWRONG'])]):
        prompt = Translator._canonical_prompt('ja', 'th', True, 'TESTTERM')
        assert 'TESTTERM translates to TESTPREFERRED\n' in prompt
        assert vocabulary.edit('TESTWRONG and TESTPREFERRED', 'TESTTERM') == 'TESTPREFERRED and TESTPREFERRED'
        assert vocabulary.edit('TESTWRONG', 'TESTTERM', terms=False) == 'TESTWRONG'
        assert 'TESTTERM translates to' not in Translator._canonical_prompt('ja', 'th', True, 'TESTTERM', use_sheet=False)
    with mock.patch('names.available', return_value=True), mock.patch('names.glossary', return_value=[('TESTNAME', 'TESTNAMEOUTPUT')]):
        assert 'TESTNAME translates to' not in Translator._canonical_prompt('ja', 'th', True, 'TESTNAME'), \
            'proper names must not be injected as vocabulary'
    prompt = Translator._canonical_prompt('ja', 'th', True, 'あー\nこっちに落ちてる', balloons=2)
    assert prompt.endswith(':\n\nあー こっちに落ちてる') and Translator._balloon_count('joined:2', 'a\nb') == 2
    assert Translator._balloon_count('independent', 'a\nb') == 1 and Translator._balloon_count('joined:3', 'a\nb') == 1
    print('PASS: general terminology and no-sheet prompt; connected balloons translated as one utterance.')


def check_passages():
    parts = [[' first unchanged ', 'second'], ['third', 'fourth', 'fifth'], ['neighbor']]
    with service(lambda call, text: said('**ครบ:** ' + text)) as (app, server):
        app.send(START, *(passage(number, *blocks) for number, blocks in enumerate(parts, 2)))
        started, *replies = app.ended(1, 2, 3, 4)
        assert started == {'id': 1, 'ev': 'result', 'parallelism': 4}
        prompts = {body['messages'][0]['content'].rsplit('\n\n', 1)[-1]: body for body in server.asked()}
        identity = replies[0]['canonical']['configurationIdentity']
        assert re.fullmatch('[0-9A-F]{64}', identity)
        for blocks, reply in zip(parts, replies):
            text = ' '.join(block.strip() for block in blocks)
            assert 'neighbor' in text or 'neighbor' not in prompts[text]['messages'][0]['content']
            proof = reply.pop('canonical')
            assert reply == {'id': reply['id'], 'ev': 'result', 'translation': 'ครบ: ' + text, 'parallelism': 4}, reply
            timing = proof.pop('timing')
            assert timing.pop('queueMs') > 0 and timing.pop('httpMs') > 0 and timing == {'promptMs': 4, 'predictedMs': 8, 'attempts': 1}
            pieces = ''.join(f'{len(value.encode("utf-8"))}:{value}' for value in [passage(0, *blocks)['scope'], *blocks])
            assert proof == {'sourceRevision': hashlib.sha256(pieces.encode('utf-8')).hexdigest().upper(), 'configurationIdentity': identity,
                             'promptRevision': 'canonical-passage-v5', 'glossaryIdentity': vocabulary.identity(), 'finishReason': 'stop',
                             'mangaMode': False, 'promptTokens': 40, 'outputTokenLimit': 128, 'contextTokenLimit': 2048}, proof
        engine = app.service.engine
        with mock.patch('worker.THAI_MANGA_GRAMMAR_REVISION', 'thai-manga-v2'):
            assert app.translator._configuration_identity(engine) != identity, 'Old grammar must not reuse canonical translations'

        # The output budget grows with the source, and what does not fit the context is not sent to the model.
        limits = {'50 tokens': 182, '512 tokens': 512, '1920 prompt tokens': 128, '513 tokens': None, '1921 prompt tokens': None}
        asked = len(server.asked())
        app.send(*(passage(number, text) for number, text in enumerate(limits, 10)))
        for reply, limit in zip(app.ended(*range(10, 15)), limits.values()):
            assert reply.get('canonical', {}).get('outputTokenLimit') == limit and (limit or reply['code'] == 'invalid'), reply
        assert len(server.asked()) == asked + 3 and len(server.asked('/tokenize')) == 2 * 8 - 1

        good = passage(0, 'one', 'two')
        invalid = [{'text': 'one two'}, {'text': None}, {'blocks': []}, {'blocks': None}, {'blocks': ['one', 5]}, {'blocks': 'one\ntwo'},
                   {'blocks': ['one', ' '], 'text': 'one\n '}, {'blocks': ['a'] * 17, 'text': '\n'.join('a' * 17)},
                   {'blocks': ['a' * 4001], 'text': 'a' * 4001}, {'blocks': ['\ud800'], 'text': '\ud800'},
                   {'scope': ''}, {'scope': None}, {'scope': 'a' * 65}, {'suppressSheet': 1}, {'suppressSheet': None},
                   {'source': None}, {'target': 5}, {'source': 'fr'}, {'target': ''}, {'source': 'th-TH'}]
        app.send(*({**good, **fields, 'id': number} for number, fields in enumerate(invalid, 20)))
        assert all(reply['ev'] == 'error' and reply['code'] == 'invalid' for reply in app.ended(*range(20, 20 + len(invalid)))), app.events
        assert len(server.asked('/tokenize')) == 2 * 8 - 1, 'An invalid request reached the server.'

        # Without llama-server: the same passage, the checked template, one attempt, no times.
        llama = Llama()
        runtime = PythonRuntime(llama, False)
        text, proof = app.translator.translate(validated(passage(0, *parts[0])), runtime)
        assert text == 'ครบ first unchanged second' and 'timing' not in proof and proof['promptTokens'] == 40, (text, proof)
        assert proof['configurationIdentity'] != identity
        app.translator.translate(validated(passage(0, '1920 prompt tokens')), runtime)
        for text in ('1921 prompt tokens', '513 tokens'):
            refused(InvalidRequest, app.translator.translate, validated(passage(0, text)), runtime)
        assert len(llama.completions) == 2, 'Complete-template/output overflow dispatched'
        options = llama.completions[0][1]
        assert options['stop'] and {name: options[name] for name in ('temperature', 'top_p', 'top_k', 'repeat_penalty', 'max_tokens')} == {
            'temperature': 0, 'top_p': 0.6, 'top_k': 20, 'repeat_penalty': 1.05, 'max_tokens': 128}, options
        for reason, kind in (('length', OutputLimitError), (None, ValueError)):
            refused(kind, app.translator.translate, validated(passage(0, 'one')), PythonRuntime(Llama(reason), False))
        with mock.patch.object(Llama, 'metadata', {}):
            assert 'no qualified chat template' in str(refused(ValueError, app.translator.translate, validated(passage(0, 'one')), runtime))

    with service(lambda call, text: said('**ผิด.**')) as (app, server), \
         mock.patch('vocabulary._load', return_value=[('人名', 'ถูก', None, ['ผิด'])]):
        for number, suppress in ((1, False), (2, True)):
            app.send(passage(number, '人名', source='ja-comic', suppressSheet=suppress))
            app.ended(number)
        assert [event['translation'] for event in app.events] == ['ถูก', 'ผิด.']
        assert ['人名 translates to ถูก' in body['messages'][0]['content'] for body in server.asked()] == [True, False]
    print('PASS: ordered passages, unrelated-neighbor exclusion, full template capacity, stop/config/source proof and refused input.')


def check_slots():
    gates, running = {str(number): threading.Event() for number in range(1, 7)}, []

    def complete(call, text):
        running.append(text)
        call.hold(gates[text])
        return said('ครบ ' + text)
    with service(complete) as (app, server):
        app.send(*(passage(number, str(number)) for number in range(1, 7)))
        until(lambda: len(running) == 4)
        time.sleep(0.05)
        assert sorted(running) == ['1', '2', '3', '4'] and not app.events, 'Four jobs in the order they came, and no fifth.'
        for ends, follows in (('3', '5'), ('1', '6')):
            gates[ends].set()
            until(lambda: running[-1] == follows)
        for ends in ('5', '2', '6', '4'):
            gates[ends].set()
            app.ended(int(ends))
        assert [event['id'] for event in app.events] == [3, 1, 5, 2, 6, 4], app.events
        assert all(event['translation'] == f'ครบ {event["id"]}' for event in app.events), 'An answer went to another request.'
        assert len(server.lines) == 1 + 6, 'One line per job.'
        waits = [event['canonical']['timing']['queueMs'] for event in sorted(app.events, key=lambda event: event['id'])]
        assert max(waits[:4]) < min(waits[4:]) and min(waits[4:]) >= 50, 'queueMs holds the wait for a slot.'
    print('PASS: four jobs in flight, the next starts when one ends, answers in the order they are ready.')


def check_cancel():
    opened, closed = threading.Event(), threading.Event()
    opened.set()

    def busy(call, text):
        """'busy' never ends, 'again' never ends in its stricter retry, 'lost' loses its connection."""
        if text == 'lost':
            raise ConnectionAbortedError
        if text == 'again' and call.body['repeat_penalty'] == 1.05:
            return said('วนไป', 'length')
        call.hold(closed if text.startswith(('busy', 'again')) else opened)
        return said('ครบ ' + text)

    def works(app, server, number, parallelism=4):
        """The worker goes on, and with all of its slots."""
        app.send(*(passage(number + index, f'next {index}') for index in range(5)))
        for reply in app.ended(*range(number, number + 5)):
            assert reply['ev'] == 'result' and reply['parallelism'] == parallelism, reply

    # Before it starts, during the completion and after the end; and an id that nobody knows.
    with service(busy) as (app, server):
        app.send(*(passage(number, f'busy {number}') for number in range(1, 6)))
        until(lambda: len(server.asked()) == 4)
        app.cancel(5, 99)
        assert app.events == [{'id': 5, 'ev': 'canceled'}], 'A waiting job ends at once.'
        app.cancel(2)
        app.ended(2)
        until(lambda: server.left)
        time.sleep(0.05)
        assert server.left == ['/v1/chat/completions'] and len(app.events) == 2, 'The other three go on.'
        app.cancel(1, 2, 3, 4, 5)
        app.ended(1, 3, 4)
        works(app, server, 10)
        app.cancel(10)
        assert len(server.asked()) == 4 + 5, 'The fifth never ran.'
        assert all(event == {'id': event['id'], 'ev': 'canceled'} for event in app.events if event['id'] < 10), app.events

    # While it tokenises, and during the stricter retry.
    for text, path, completions in (('busy', '/tokenize', 0), ('busy', '/apply-template', 0), ('again', None, 2)):
        with service(busy) as (app, server):
            server.before = lambda call: call.hold(closed) if call.path == path and not server.left else None
            app.send(passage(1, text))
            until(lambda: len(server.asked()) == completions and (not path or server.asked(path)))
            app.cancel(1)
            assert app.ended(1) == [{'id': 1, 'ev': 'canceled'}]
            until(lambda: server.left == [path or '/v1/chat/completions'])
            assert len(server.asked()) == completions
            works(app, server, 10)

    # Between two calls, and before the first one has a line: the cancel comes while the job's own thread is on its way.
    for owner, name, calls in ((NativeServer, 'chat_prompt_tokens', 1), (http.client.HTTPConnection, 'connect', 0)):
        with service(busy) as (app, server):
            app.send(START)
            app.ended(1)
            step, before = getattr(owner, name), len(server.calls)

            def interrupted(*arguments):
                app.cancel(2)
                return step(*arguments)
            with mock.patch.object(owner, name, interrupted):
                app.send(passage(2, 'ready'))
                assert app.ended(2) == [{'id': 2, 'ev': 'canceled'}] and len(server.calls) == before + calls, server.calls
            works(app, server, 10)

    # During the question whether the server is well. A cancel is no answer to it, so the server stays.
    with service(busy) as (app, server):
        app.send(START)
        app.ended(1)
        server.before = lambda call: call.hold(closed) if call.path == '/health' else None
        asked = len(server.asked('/health'))
        app.send(passage(2, 'lost'))
        until(lambda: len(server.asked('/health')) > asked)
        app.cancel(2)
        assert app.ended(2) == [{'id': 2, 'ev': 'canceled'}] and server.returncode is None
        until(lambda: server.left == ['/health'])
        works(app, server, 10)

    # During the load.
    with service(busy) as (app, server):
        loaded = threading.Event()
        server.before = lambda call: call.hold(loaded)
        app.send(START, passage(2, 'ready'), passage(3, 'ready'))
        until(lambda: server.calls)
        app.cancel(1, 2)
        assert [event['id'] for event in app.events] == [1, 2], 'A job that waits for the engine ends at once.'
        loaded.set()
        assert app.ended(3)[0]['ev'] == 'result'

    # During the swap, and while the Python runtime generates.
    with service(busy) as (app, server), mock.patch('sys.stderr', io.StringIO()):
        loading, gate = threading.Event(), threading.Event()
        llama = Llama(gate=gate)

        def load(model):
            assert loading.wait(30)
            return PythonRuntime(llama, False)
        app.translator._load_legacy = load
        app.send(*(passage(number, f'busy {number}') for number in range(1, 5)))
        until(lambda: len(server.asked()) == 4)
        server.terminate(1)
        until(lambda: len(app.service.waiting) == 4)
        app.cancel(1, 3)
        assert [event['id'] for event in app.events] == [1, 3]
        loading.set()
        until(lambda: llama.completions)
        time.sleep(0.05)
        assert len(app.events) == 2 and llama.busy
        app.cancel(2)
        assert app.ended(2) == [{'id': 2, 'ev': 'canceled'}], 'It stops at its next token.'
        gate.set()
        assert app.ended(4)[0]['parallelism'] == 1
        works(app, server, 10, parallelism=1)

    # A page of 60, half of them canceled at any moment.
    with service(lambda call, text: call.hold(opened) or time.sleep(0.004) or said('ครบ ' + text)) as (app, server):
        chance = random.Random(2)
        for number in range(1, 61):
            app.send(passage(number, str(number)))
            if chance.random() < 0.5:
                app.cancel(chance.randint(max(1, number - 6), number))
            time.sleep(chance.random() * 0.004)
        app.ended(*app.sent)
        assert {event['ev'] for event in app.events} == {'result', 'canceled'}
        assert all(event['translation'] == f'ครบ {event["id"]}' for event in app.events if event['ev'] == 'result')
        works(app, server, 100)
    print('PASS: a cancel before, during and after every step ends its own request once, and frees the slot.')


def check_failures():
    gates = {str(number): threading.Event() for number in range(1, 5)}

    def complete(call, text):
        if text in gates:
            call.hold(gates[text])
        if text == '2':
            raise ConnectionAbortedError
        return 500 if text == '3' else said('ครบ ' + text)

    # A request that fails costs itself only, whatever the server did to it.
    with service(complete) as (app, server):
        app.send(*(passage(number, str(number)) for number in range(1, 5)))
        until(lambda: len(server.asked()) == 4)
        for number in ('2', '3'):
            gates[number].set()
            reply, = app.ended(int(number))
            assert reply.pop('message') and reply == {'id': int(number), 'ev': 'error', 'code': 'failed'}
        assert len(app.events) == 2 and server.returncode is None and not server.left
        for number in ('1', '4'):
            gates[number].set()
            assert app.ended(int(number))[0]['translation'] == 'ครบ ' + number
        app.send(passage(5, 'five'))
        assert app.ended(5)[0]['parallelism'] == 4

    # A server that died is replaced once, and its jobs run again in the order they came. With cuda they fail.
    closed = threading.Event()
    for device in ('auto', 'cuda'):
        with service(lambda call, text: call.hold(closed), device) as (app, server):
            llama, notices = Llama(), io.StringIO()
            app.translator._load_legacy = mock.Mock(side_effect=lambda model: PythonRuntime(llama, False))
            app.send(*(passage(number, str(number)) for number in range(1, 7)))
            until(lambda: len(server.asked()) == 4)
            with mock.patch('sys.stderr', notices):
                server.terminate(1)
                replies = app.ended(*range(1, 7))
            if device == 'cuda':
                assert all(reply['code'] == 'failed' for reply in replies) and not app.translator._load_legacy.called
                continue
            assert app.translator._load_legacy.call_count == 1 and notices.getvalue().count('Python runtime') == 1, notices.getvalue()
            assert [source for source, _ in llama.completions] == ['1', '2', '3', '4', '5', '6']
            for number, reply in enumerate(replies, 1):
                assert reply['translation'] == f'ครบ {number}' and reply['parallelism'] == 1 and 'timing' not in reply['canonical'], reply
                assert reply['slow'] == ['translation'], 'A new process may have a server again.'

    # So is a server that still runs and says nothing any more, not even whether it is well.
    def lost(call, text):
        raise ConnectionAbortedError
    with service(lost) as (app, server), mock.patch('sys.stderr', io.StringIO()):
        app.translator._load_legacy = lambda model: PythonRuntime(Llama(), False)
        app.send(START)
        app.ended(1)
        server.before = lambda call: call.hold(closed) if call.path == '/health' else None
        began = time.monotonic()
        app.send(passage(2, 'two'))
        assert app.ended(2)[0]['parallelism'] == 1 and time.monotonic() - began < 8 and server.returncode is not None

    # A server that does not start: the Python runtime with auto, an error with cuda.
    for device, expected in (('auto', {'ev': 'result', 'parallelism': 1, 'slow': ['translation']}), ('cuda', {'ev': 'error', 'code': 'failed'})):
        with service(device=device) as (app, server), mock.patch('sys.stderr', io.StringIO()):
            server.props['total_slots'] = 1
            app.translator._load_legacy = lambda model: PythonRuntime(Llama(), False)
            app.send(START, passage(2, 'two'))
            for reply in app.ended(1, 2):
                assert {name: reply[name] for name in expected} == expected, reply

    # The runtime's own settings, and CUDA to CPU.
    made = []

    def configured(**options):
        made.append(options)
        if options['n_gpu_layers'] and options['model_path'].endswith('small.gguf'):
            raise RuntimeError('CUDA allocation failed')
        return 'llama'
    stub = types.SimpleNamespace(Llama=configured, llama_supports_gpu_offload=lambda: True)
    with tempfile.TemporaryDirectory() as folder, mock.patch.dict(sys.modules, {'llama_cpp': stub}), mock.patch('sys.stderr', io.StringIO()):
        folder = Path(folder)
        model = folder / 'model.gguf'
        model.touch()
        assert Translator(folder, 'cuda', folder / 'missing.exe').load().cuda
        assert made[-1]['n_batch'] == 128 and made[-1]['n_ubatch'] == 64 and made[-1]['n_gpu_layers'] == -1, made
        (folder / 'llama-server.exe').touch()
        with mock.patch('worker.NativeServer') as native:
            assert not Translator(folder, 'cpu', folder / 'llama-server.exe').load().cuda
            native.assert_not_called()
        assert made[-1]['n_gpu_layers'] == 0, made
        model.rename(folder / 'small.gguf')
        small = Translator(folder, 'auto', folder / 'missing.exe')
        assert not small.load().cuda and small.slow and made[-1]['n_gpu_layers'] == 0
        refused(RuntimeError, Translator(folder, 'cuda', folder / 'missing.exe').load)
    print('PASS: a failed job costs itself only; a dead server is swapped once for all its jobs; load failures and CUDA to CPU.')


def check_fault_switch():
    with service(fault=('output-limit', 2)) as (app, server):
        app.send(START, passage(2, 'one'), passage(3, 'refused', target='en'), passage(4, 'two'), passage(5, 'three'))
        replies = app.ended(2, 4, 5)
        assert [reply['ev'] for reply in replies] == ['result', 'error', 'result'], replies
        refusal = 'Translation reached its output limit; select a smaller text region.'
        assert replies[1] == {'id': 4, 'ev': 'error', 'code': 'output_limit', 'message': refusal}, 'The second translation it takes'
        assert len(server.asked()) == 2
    with service(lambda call, text: said('วนไป', 'length')) as (app, server):
        app.send(passage(1, 'one'))
        assert app.ended(1) == [{**replies[1], 'id': 1}] and len(server.asked()) == 2, 'A real second limit says the same.'
    with service(fault=('failed', 1)) as (app, server):
        app.send(passage(1, 'one'))
        assert app.ended(1)[0]['code'] == 'failed' and not server.asked()
        app.events.clear()
        app.send(passage(1, 'one'))
        assert app.ended(1)[0]['ev'] == 'result', 'The same request again, under its own id'
        app.sent.pop()
    code = 'import sys; sys.path.insert(0, sys.argv.pop(1)); import check, worker; check.launch_stand_ins(True); worker.main()'
    with tempfile.TemporaryDirectory() as folder:
        (Path(folder) / 'model.gguf').write_bytes(b'fake model: never loaded')
        for kind in ('exit', 'hang'):
            app = Process([sys.executable, '-c', code, str(Path(__file__).parent), '--model', folder], TSUZUKI_LLM_FAULT=kind + '@1')
            app.send(START, passage(2, 'one'))
            if kind == 'exit':
                assert app.process.wait(30) == 3 and [event['id'] for event in app.events] == [1]
                continue
            app.ended(1)
            app.cancel(2)
            time.sleep(0.2)
            assert [event['id'] for event in app.events] == [1] and app.leave()[0] == 0, 'A job that hangs hears no cancel.'
    for typed in ('output-limit', 'output-limit@', 'exit@0', 'output-limit@2x', 'Output-limit@2', 'oom@1', '@1', ' '):
        with mock.patch.dict(os.environ, {'TSUZUKI_LLM_FAULT': typed}), mock.patch('sys.argv', ['worker.py', '--model', 'unused']), \
             mock.patch('worker.Translator', side_effect=AssertionError(f'{typed!r} passed for a clean run')), \
             contextlib.redirect_stderr(io.StringIO()) as errors:
            try:
                worker.main()
            except SystemExit as stop:
                assert stop.code == 2 and 'TSUZUKI_LLM_FAULT' in errors.getvalue()
    print('PASS: the fault switch ends one translation, or the worker with it, and a typing error stops the worker.')


def check_protocol():
    lines = [(b'not JSON', 0), (b'', 0), (b'[]', 0), (b'5', 0), (b'\xff\xfe', 0), (b'{"v":2,"id":3,"op":"start"', 0), (b'[' * 100_000, 0),
             (b'{"v":2,"op":"start"}', 0), (b'{"v":2,"id":0,"op":"start"}', 0), (b'{"v":2,"id":-4,"op":"start"}', 0),
             (b'{"v":2,"id":true,"op":"start"}', 0), (b'{"v":2,"id":"5","op":"start"}', 0), (b'{"v":2,"op":"cancel"}', 0),
             (b'{"v":2,"op":"cancel","ids":7}', 0), (b'{"id":21,"op":"start"}', 21), (b'{"v":1,"id":22,"op":"start"}', 22),
             (b'{"v":2,"id":23}', 23), (b'{"v":2,"id":24,"op":"unload"}', 24), (b'{"v":2,"id":25,"op":["start"]}', 25), (b'{"v":2,"id":2,"op":"start"}', 2)]
    gate = threading.Event()
    with service(lambda call, text: call.hold(gate) or said('ครบ ' + text)) as (app, server):
        app.send(START, passage(2, 'two'))
        until(lambda: server.asked())
        for line, number in lines:
            app.read(line)
            problem = app.events.pop()
            assert problem.pop('message') and problem == {'id': number, 'ev': 'error', 'code': 'protocol'}, (line[:40], problem)
        gate.set()
        app.read(b'{"v":2,"op":"cancel","ids":[1,"2",null,[3],99]}')
        assert app.ended(2)[0]['ev'] == 'result', 'Asking for an open id costs the open request nothing.'
        app.send(passage(26, 'three'))
        assert app.ended(26)[0]['ev'] == 'result' and len(app.events) == 3, 'The worker goes on.'

    # Jobs that end at the same time do not write into each other's lines.
    class Slow(App):
        def write(self, text):
            super().write(text)
            time.sleep(0.002)
    with service() as (app, _):
        slow = app.service.output = Slow()
        app.send(*(passage(number, str(number)) for number in range(1, 25)))
        slow.ended(*range(1, 25))
        app.sent.clear()

    # The real process: a missing model fails each job, also the next one, and stdin may hold any bytes.
    with tempfile.TemporaryDirectory() as empty:
        app = Process(command(empty))
        app.read(b'\xff')
        app.send(passage(5, 'hello'), passage(6, 'hello', source='th'))
        app.ended(5, 6)
        app.send(passage(7, 'hello'))
        for reply in app.ended(5, 7):
            assert reply['code'] == 'missing' and 'Local model is missing' in reply['message'], reply
        assert app.ended(0, 6)[0]['code'] == 'protocol' and app.ended(6)[0]['code'] == 'invalid'
        assert app.leave()[0] == 0 and app.errors == [], app.errors
    # The DLLs of the Python runtime load while the app is silent, and Thai leaves as UTF-8 whatever the code page is.
    code = '''import sys
sys.path.insert(0, sys.argv.pop(1))
import check, worker
worker.Translator.load = lambda self: __import__('llama_cpp') and worker.PythonRuntime(check.Llama(), False)
worker.main()'''
    with tempfile.TemporaryDirectory() as folder, mock.patch.dict(os.environ):
        (Path(folder) / 'model.gguf').write_bytes(b'fake model: never loaded')
        for name in ('PYTHONUTF8', 'PYTHONIOENCODING'):
            os.environ.pop(name, None)
        app = Process([sys.executable, '-c', code, str(Path(__file__).parent), '--model', folder])
        app.send(START)
        assert app.ended(1) == [{'id': 1, 'ev': 'result', 'parallelism': 1}]
        app.send(passage(2, 'one'))
        assert app.ended(2)[0]['translation'] == 'ครบ one' and app.leave()[0] == 0
    print('PASS: a line the worker cannot use is answered and costs nothing else.')


def launch_stand_ins(ready):
    """For a worker process of a check: its llama-server is a stand-in that never ends a completion, and maybe never a load."""
    real = subprocess.Popen
    code = f'import sys; sys.path.insert(0, {str(Path(__file__).parent)!r}); import check; check.stand_in_process({ready})'
    native_server.subprocess.Popen = lambda arguments, **options: real([sys.executable, '-c', code, *arguments[1:]], **options)
    Translator.__init__.__defaults__ = (sys.executable,)


def stand_in_process(ready):
    model, port = (sys.argv[sys.argv.index(name) + 1] for name in ('--model', '--port'))
    never = threading.Event()
    server = StandIn(Path(model), lambda call, text: call.hold(never), port=int(port))
    if not ready:
        server.before = lambda call: call.hold(never)
    print('port', port, file=sys.stderr, flush=True)
    never.wait(60)


def check_end_of_stdin():
    code = 'import sys; sys.path.insert(0, sys.argv.pop(1)); import check, worker; check.launch_stand_ins({}); worker.main()'
    with tempfile.TemporaryDirectory() as folder:
        (Path(folder) / 'model.gguf').write_bytes(b'fake model: never loaded')
        for ready in (True, False):
            app = Process([sys.executable, '-c', code.format(ready), str(Path(__file__).parent), '--model', folder], TSUZUKI_EVENT_LOG='1')
            app.send(*(passage(number, 'busy') for number in range(1, 7)))
            stage = 'tokenize' if ready else 'server-start'
            until(lambda: [event.get('stage') for event in app.logged()].count(stage) == (4 if ready else 1)
                  and any(event.get('text', '').startswith('port') for event in app.logged()))
            if not ready:  # No request needs the hashes yet.
                until(lambda: any(event.get('stage') == 'hash' for event in app.logged()))
            port, = (int(event['text'].split()[1]) for event in app.logged() if event.get('text', '').startswith('port'))
            time.sleep(0.1)
            assert not app.events
            exit_code, took = app.leave()
            assert exit_code == 0 and took < 5, (exit_code, took, app.errors[-5:])
            app.settle()
            assert {event['ev'] for event in app.events} == {'canceled'}, app.events
            with socket.socket() as probe:
                assert probe.connect_ex(('127.0.0.1', port)), 'llama-server outlived the worker.'

    # The Python runtime reads the model file: what ends meanwhile is told at once, and the process does not wait for it.
    code = '''import sys, time
from pathlib import Path
sys.path.insert(0, sys.argv.pop(1))
import llama_cpp.llama_cpp as library
library.llama_model_load_from_file = lambda path, options: Path(sys.argv[2], 'loading').touch() or time.sleep(60)
import worker
worker.main()'''
    with tempfile.TemporaryDirectory() as folder:
        (Path(folder) / 'model.gguf').write_bytes(b'fake model: never loaded')
        app = Process([sys.executable, '-c', code, str(Path(__file__).parent), '--model', folder, '--device', 'cpu'], TSUZUKI_EVENT_LOG='1')
        app.send(START, passage(2, 'one'), passage(3, 'two'))
        until(Path(folder, 'loading').exists)
        app.cancel(2)
        app.send(passage(4, 'three', target='en'))
        assert [reply['ev'] for reply in app.ended(2, 4)] == ['canceled', 'error'] and len(app.events) == 2, app.events
        exit_code, took = app.leave()
        assert exit_code == 0 and took < 5, (exit_code, took)
        app.settle()

    # An app that stopped reading cannot hold the worker up.
    blocked, gate = threading.Event(), threading.Event()
    with service() as (app, server):
        def write(text):
            blocked.set()
            gate.wait(30)
        app.write, written = write, app.write
        app.send(passage(1, 'one'), passage(2, 'two'))
        assert blocked.wait(30)
        began = time.monotonic()
        app.service.close()
        assert time.monotonic() - began < 3 and server.returncode == 0
        app.sent.clear()
        gate.set()
    print('PASS: the end of stdin cancels what runs, loads or waits, ends llama-server and then the worker.')


def check_telemetry():
    """The app reads stderr only when it sets the variable to 1. No line may change a reply or hold page text."""
    class Broken(io.StringIO):
        def write(self, text):
            raise OSError('The reader is gone.')

    owners = {2: {'id': 2, 'gen': 42, 'pass': 7}, 3: {'id': 3, 'gen': 0, 'pass': 0}, 4: {'id': 4}, 5: {'id': 5, 'gen': 1}, 6: {'id': 6}}

    def served(errors, **switch):
        both, closed = threading.Barrier(2), threading.Event()

        def complete(call, text):
            if 'too long' in text:
                return said('MADEUP', 'length')
            if 'busy' in text:
                call.hold(closed)
            both.wait(30)  # Two jobs are in the same step at the same time.
            return said('MADEUP ครบ ' + text)
        with mock.patch.dict(os.environ), mock.patch('sys.stderr', errors), \
             mock.patch('time.perf_counter', return_value=0), service(complete) as (app, server):
            os.environ.pop('TSUZUKI_EVENT_LOG', None)
            os.environ.update(switch)
            app.journal = getattr(errors, 'journal', [])
            app.send({**START, 'gen': True, 'pass': 'MADEUP'})
            app.ended(1)
            app.send({**passage(2, 'MADEUP first', 'MADEUP ต้นฉบับ'), **owners[2]}, {**passage(3, 'MADEUP second'), **owners[3]},
                     passage(4, 'MADEUP too long'), {**passage(5, 'MADEUP busy'), **owners[5]}, passage(6, 'MADEUP', scope='MADEUP' * 20))
            until(lambda: 'MADEUP busy' in str(server.asked()))
            app.cancel(5)
            app.ended(*owners)
        return sorted(app.events, key=lambda event: event['id'])

    quiet, logged, closed, both = io.StringIO(), io.StringIO(), io.StringIO(), App()
    closed.close()
    replies = served(quiet)
    assert served(quiet, TSUZUKI_EVENT_LOG='0') == replies and quiet.getvalue() == '', quiet.getvalue()
    for errors in (logged, closed, Broken(), both):
        assert served(errors, TSUZUKI_EVENT_LOG='1') == replies, 'Timing lines changed a reply'
    assert [reply.get('code', reply['ev']) for reply in replies] == ['result', 'result', 'result', 'output_limit', 'canceled', 'invalid']
    ends = [(event['id'], event.get('stage')) for event in both.journal if event.get('stage') == 'request-end' or event['ev'] != 't']
    assert all(ends.index((number, 'request-end')) < ends.index((number, None)) for number in range(1, 7)), \
        'The app may stop the worker before it says how a request ended'

    assert logged.getvalue().isascii() and 'MADEUP' not in logged.getvalue()
    events = [json.loads(line) for line in logged.getvalue().splitlines()]
    revisions = {reply['id']: reply['canonical']['sourceRevision'] for reply in replies if 'canonical' in reply}
    generated = {number: ('generate', {'ms': 0, 'passage': revision, 'queueMs': 0, 'promptMs': 4, 'predictedMs': 8, 'attempts': 1})
                 for number, revision in revisions.items()}
    begun, counted = ('request-start', {'count': 1}), ('tokenize', {'ms': 0, 'count': 1})
    end = lambda **fields: ('request-end', {'ms': 0, **fields})
    for number, stages in {1: [('request-start', {'count': 0}), end(ok=True)],
                           2: [begun, counted, generated[2], end(ok=True)], 3: [begun, counted, generated[3], end(ok=True)],
                           4: [begun, counted, end(ok=False, error='OutputLimitError')], 5: [begun, counted, end(ok=False, canceled=True)],
                           6: [begun, end(ok=False, error='InvalidRequest')]}.items():
        expected = [{**owners.get(number, {'id': 1}), 'ev': 't', 'stage': stage, **fields} for stage, fields in stages]
        assert [event for event in events if event.get('id') == number] == expected, events
    assert [event['stage'] for event in events if 'id' not in event] == ['server-start', 'server-ready', 'hash'], events

    with tempfile.TemporaryDirectory() as empty:
        runs = []
        for switch in ('0', '1'):
            runs.append(Process(command(empty), TSUZUKI_EVENT_LOG=switch))
            runs[-1].send({**passage(2, 'MADEUP'), **owners[2]})
            runs[-1].ended(2)
            runs[-1].leave()
    quiet, logged = runs
    assert quiet.events == logged.events and quiet.errors == [], quiet.errors
    events = logged.logged()
    assert len(events) == len(logged.errors) and 'MADEUP' not in str(events), logged.errors
    assert events[0] == {'ev': 't', 'stage': 'start', 'pid': events[0]['pid']} and type(events[0]['pid']) is int, events
    assert events[1] == {**owners[2], 'ev': 't', 'stage': 'request-start', 'count': 1} and events[2]['ms'] > 0, events
    print('PASS: timing lines leave replies unchanged, name their request, hold no page text and cannot fail a request.')


def check_model(folder):
    for source, target in [('MODEL_CARD.md', 'MODEL_CARD.md'),
                           ('LICENSE-APACHE-2.0.txt', 'LICENSE.txt'),
                           ('ATTRIBUTION.md', 'ATTRIBUTION.md')]:
        assert (folder / target).read_text(encoding='utf-8') == (
            Path(__file__).parent / 'attribution' / source).read_text(encoding='utf-8'), target
    app = Process(command(folder))

    def translated(*requests):
        """The translations, and the seconds until the last of them."""
        first, began = max(app.sent) + 1, time.monotonic()
        app.send(*({**request, 'id': number} for number, request in enumerate(requests, first)))
        replies = app.ended(*range(first, first + len(requests)))
        assert all(reply['ev'] == 'result' for reply in replies), replies
        return [reply['translation'] for reply in replies], round(max(app.at[reply['id']] for reply in replies) - began, 3)

    try:
        app.send(START)
        started, = app.ended(1)
        installed_native = (Path(__file__).resolve().parent.parent /
                            '.tools/llama-server/llama-server.exe').is_file()
        assert started == {'id': 1, 'ev': 'result', 'parallelism': 4 if installed_native else 1}, (
            'Native runtime was installed but the worker silently used its fallback.', started, app.errors)
        print(f'BACKEND: {"native llama-server" if installed_native else "legacy llama_cpp"}')
        samples = {'en': 'The train leaves at 9.', 'ja': '電車は9時に出発します。',
                   'ko': '기차는 9시에 출발합니다.', 'th': 'รถไฟออกตอน 9 โมง'}
        scripts = {'en': '[A-Za-z]', 'th': '[\u0e00-\u0e7f]', 'ko': '[\uac00-\ud7a3]', 'ja': '[\u3040-\u30ff]'}
        for source, text in samples.items():
            for target in samples:
                if source == target:
                    continue
                (output,), seconds = translated(passage(0, text, source=source, target=target))
                print(json.dumps({'pair': source + '->' + target, 'seconds': seconds, 'translation': output}, ensure_ascii=False))
                assert output != text and re.search(scripts[target], output)
        hospital = '本日は君に当院の当直のアルバイトをお願いする'
        (first,), _ = translated(passage(0, hospital, source='ja-vert', target='th-TH'))
        print(json.dumps({'hospital': first}, ensure_ascii=False))
        assert 'พาร์ทไทม์' in first and 'โรงพยาบาล' in first, 'The work and hospital meanings must survive.'
        assert translated(passage(0, hospital, source='ja-comic'))[0] == [first]
        print('PASS: all twelve directions; region tags; semantic work/hospital check; '
              'numeric loopback is the only permitted network destination.')
        if installed_native:
            short = [passage(0, f'The train leaves at {hour}.') for hour in range(1, 5)]
            endless = [passage(number, f'Train {number}. ' + ' '.join(['The train leaves the station at 9.'] * 45)) for number in range(100, 108)]
            translated(*short)
            _, idle = translated(*short)
            app.send(*endless[:4])
            time.sleep(0.8)
            running = 4 - sum(event['id'] >= 100 for event in app.events)
            began = time.monotonic()
            app.cancel(100, 101, 102, 103)
            ends = app.ended(100, 101, 102, 103)
            freed = round(max(app.at[number] for number in range(100, 104)) - began, 3)
            _, after = translated(*short)
            print(json.dumps({'running when canceled': running, 'canceled after': freed, 'four short ones, idle slots': idle, 'right after the cancel': after}))
            assert running == 4 and {event['ev'] for event in ends} == {'canceled'}, ends
            assert after < idle + 0.5, 'The canceled jobs kept their slots.'
            print('PASS: canceled jobs give their slots back at once.')
            app.send(*({**request, 'id': request['id'] + 100} for request in endless[4:]))
            time.sleep(0.8)
    finally:
        exit_code, took = app.leave()
    app.settle()
    print(json.dumps({'jobs at the end of stdin': 4 if installed_native else 0, 'exit code': exit_code, 'seconds': round(took, 3)}))
    assert exit_code == 0 and took < 5, app.errors[-5:]

    if installed_native:
        models = list(folder.glob('*.gguf'))
        assert len(models) == 1
        token_server, caller = NativeServer(
            Path(__file__).resolve().parent.parent / '.tools/llama-server/llama-server.exe',
            models[0]), Caller()
        try:
            token_server.start()
            source9 = 'これまでは「父から子へ」が基本とされていた皇位継承がーー'
            assert len(token_server.tokenize(caller, source9)) == 22
            boundary = '父🙂' * 128
            assert len(token_server.tokenize(caller, boundary)) == 512
            assert len(token_server.tokenize(caller, boundary + '父')) == 513
        finally:
            token_server.close()
        print('PASS: native raw Unicode token counts match the Python contract at source9 and '
              'the 512/513 input boundary.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--model', type=Path)
    args = parser.parse_args()
    sys.stdout.reconfigure(encoding='utf-8')
    for check in (check_native_client, check_emphasis, check_manga_output_language, check_prompts, check_passages, check_slots,
                  check_cancel, check_failures, check_fault_switch, check_protocol, check_end_of_stdin, check_telemetry):
        check()
    if args.model:
        check_model(args.model)


if __name__ == '__main__':
    main()
