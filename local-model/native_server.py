"""Authenticated loopback client for the bundled native llama-server."""

from collections import deque
import http.client
import json
import math
import os
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import threading
import time


RETRY_REPEAT_PENALTY = 1.3

stderr_lock = threading.Lock()


def write_event(event):
    """Write one line for the app's event log. The app sets the variable to 1 only when it reads this stderr."""
    if os.environ.get('TSUZUKI_EVENT_LOG') != '1':
        return
    try:
        with stderr_lock:
            sys.stderr.write(json.dumps(event) + '\n')
            sys.stderr.flush()
    except (OSError, ValueError):
        pass  # A lost line must not fail a translation.


def notice(message):
    """Print a message for the app's log without breaking a line that the drain thread is writing."""
    with stderr_lock:
        print(message, file=sys.stderr, flush=True)


def telemetry(stage, started=None, owner=None, **fields):
    """Report a stage: numbers, hashes and fixed names, never page text, paths or messages. The owner is the id, gen and
    pass of the request it belongs to. Loading and hashing belong to the process and have none."""
    if started is not None:
        fields = {'ms': (time.perf_counter() - started) * 1000, **fields}
    write_event({**(owner or {}), 'ev': 't', 'stage': stage, **fields})


class OutputLimitError(ValueError):
    """A complete translation was not produced within this request's output budget."""


class EmptyTranslationError(ValueError):
    """The model had nothing to say. It decodes greedily, so asking again gives the same answer."""


class NativeServerError(RuntimeError):
    pass


class Canceled(Exception):
    """The app took the request back."""


class Caller:
    """One job's line to the server, kept open from call to call. Another thread may cancel it at any moment."""

    def __init__(self):
        self.canceled = False
        self.connection = self.socket = None

    def check(self):
        if self.canceled:
            raise Canceled

    def cancel(self):
        self.canceled = True
        line = self.socket
        if line is not None:
            try:
                line.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass  # The job hung up by itself in this moment.

    def hang_up(self):
        connection, self.connection, self.socket = self.connection, None, None
        if connection is not None:
            connection.close()


def complete_text(text, finish_reason):
    """The text of a completion that the model ended by itself."""
    if finish_reason == 'length':
        raise OutputLimitError('Translation reached its output limit; select a smaller text region.')
    if finish_reason != 'stop':
        raise ValueError('The local model returned an invalid finish reason.')
    if not text.strip():
        raise EmptyTranslationError('The local model returned an empty translation.')
    return text.strip()


class NativeServer:
    parallelism, backend, cuda = 4, 'native', True

    def __init__(self, executable, model):
        self.executable = Path(executable).resolve()
        self.assets = [self.executable]
        self.model = Path(model).resolve()
        self.api_key = secrets.token_urlsafe(32)
        self.port = self._free_port()
        self.process = None
        self.closed = False
        self.lock = threading.Lock()
        self.stderr_lines = deque(maxlen=100)
        self.stderr_thread = None

    @staticmethod
    def _free_port():
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
            listener.bind(('127.0.0.1', 0))
            return listener.getsockname()[1]

    def start(self):
        if not self.executable.is_file():
            raise FileNotFoundError(f'Native translation runtime is missing: {self.executable}')
        command = [
            str(self.executable), '--model', str(self.model), '--host', '127.0.0.1',
            '--port', str(self.port), '--threads', '4',
            # A model larger than the card runs with part of its layers on the CPU.
            '--n-gpu-layers', str(int(os.environ.get('LOCAL_TRANSLATOR_GPU_LAYERS', '99'))),
            # b11146 cannot unmap offloaded mmap fragments on Windows, so direct
            # reads avoid retaining the full GGUF in the server working set.
            '--load-mode', 'none',
            '--batch-size', '128', '--ubatch-size', '64', '--flash-attn', 'on',
            # Q8 KV reduces GPU allocation for the four 2048-token slots.
            '--parallel', '4', '--kv-unified-per-slot', '2048',
            '--cache-type-k', 'q8_0', '--cache-type-v', 'q8_0', '--cont-batching',
            # Requests do not reuse server prompts; avoid retaining completed slot states in RAM.
            '--no-cache-prompt', '--cache-ram', '0',
            '--no-webui', '--no-agent', '--no-slots', '--offline',
        ]
        environment = os.environ.copy()
        environment['LLAMA_API_KEY'] = self.api_key
        environment['PATH'] = str(self.executable.parent) + os.pathsep + environment.get('PATH', '')
        startup = None
        creation_flags = 0
        if sys.platform == 'win32':
            startup = subprocess.STARTUPINFO()
            startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            creation_flags = subprocess.CREATE_NO_WINDOW
        started = time.perf_counter()
        with self.lock:  # Nobody would end a server that starts after close().
            if self.closed:
                raise NativeServerError('Native translation server was closed.')
            self.process = process = subprocess.Popen(
                command, cwd=self.executable.parent, env=environment,
                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                startupinfo=startup, creationflags=creation_flags, text=True, encoding='utf-8',
                errors='replace',
            )
        telemetry('server-start', pid=process.pid)
        self.stderr_thread = threading.Thread(
            target=self._drain_stderr, args=(process.stderr,), daemon=True)
        self.stderr_thread.start()
        try:
            self._wait_ready(process)
        except Exception:
            self.close()
            raise
        telemetry('server-ready', started)

    def _drain_stderr(self, stream):
        if stream is None:
            return
        try:
            for line in stream:
                self.stderr_lines.append(line.rstrip())
                write_event({'ev': 'llama', 'text': line.rstrip()})
        except ValueError:
            pass  # close() waits one second for the last lines and then takes the stream away.

    def _call(self, caller, path, body=None, timeout=30):
        """The body of the reply to one request on the caller's line. A server that sends nothing for thirty seconds
        hangs: of a hundred jobs the slowest needs three."""
        data = None if body is None else json.dumps(body, ensure_ascii=False).encode('utf-8')
        try:
            if caller.connection is None:
                caller.connection = http.client.HTTPConnection('127.0.0.1', self.port, timeout=timeout)
            if caller.connection.sock is None:
                caller.connection.connect()
                caller.socket = caller.connection.sock
            caller.check()  # From here on a cancel finds the socket.
            caller.connection.request('GET' if data is None else 'POST', path, data, {
                'Content-Type': 'application/json', 'Authorization': f'Bearer {self.api_key}'})
            response = caller.connection.getresponse()
            reply = response.read()
        except (OSError, http.client.HTTPException) as error:
            caller.hang_up()
            caller.check()
            raise NativeServerError(f'Native translation server did not answer {path}: {error}') from error
        if response.status != 200:
            raise NativeServerError(f'Native translation server answered {path} with HTTP {response.status}.')
        return reply

    def _ask(self, caller, path, body=None, timeout=30):
        try:
            reply = json.loads(self._call(caller, path, body, timeout))
        except ValueError as error:
            raise NativeServerError(f'Native translation server answered {path} with invalid JSON.') from error
        return reply if isinstance(reply, dict) else {}

    def alive(self, caller):
        """Whether the server still answers. It does so beside its slots, so a busy one is not taken for a dead one."""
        process = self.process
        if process is None or process.poll() is not None:
            return False
        caller.hang_up()
        try:
            return self._ask(caller, '/health', timeout=5).get('status') == 'ok'
        except NativeServerError:
            return False

    def _wait_ready(self, process):
        caller, deadline = Caller(), time.monotonic() + 120
        while time.monotonic() < deadline:
            if process.poll() is not None:
                detail = '\n'.join(self.stderr_lines)
                raise NativeServerError(f'Native translation server stopped during startup. {detail[-2000:]}')
            try:
                if self._ask(caller, '/health', timeout=2).get('status') == 'ok':
                    props = self._ask(caller, '/props')
                    break
            except NativeServerError:
                pass  # It does not listen yet, or it loads the model.
            finally:
                caller.hang_up()
            time.sleep(0.05)
        else:
            raise NativeServerError('Native translation server did not become ready.')
        reported = props.get('model_path')
        if reported and Path(reported).resolve() != self.model:
            raise NativeServerError('Another service answered on the native translation port.')
        slots = props.get('total_slots')
        if slots is not None and slots != self.parallelism:
            raise NativeServerError('Native translation server activated an unexpected slot count.')

    def tokenize(self, caller, text, special=False):
        tokens = self._ask(caller, '/tokenize', {
            'content': text, 'add_special': True, 'parse_special': special,
        }).get('tokens')
        if not isinstance(tokens, list) or any(not isinstance(token, int) for token in tokens):
            raise NativeServerError('Native translation server returned invalid tokens.')
        return tokens

    def chat_prompt_tokens(self, caller, prompt):
        """Count the actual server-applied chat template, not just the source text."""
        rendered = self._ask(caller, '/apply-template', {
            'messages': [{'role': 'user', 'content': prompt}], 'add_generation_prompt': True,
        }).get('prompt')
        if not isinstance(rendered, str):
            raise NativeServerError('Native runtime did not expose its complete chat prompt.')
        return self.tokenize(caller, rendered, special=True)

    def complete(self, caller, prompt, max_tokens, grammar, timing, repeat_penalty=1.05):
        """The text for one prompt. Every attempt adds its times to timing."""
        started = time.perf_counter()
        reply = self._call(caller, '/v1/chat/completions', {
            'messages': [{'role': 'user', 'content': prompt}],
            'temperature': 0, 'top_p': 0.6, 'top_k': 20,
            'repeat_penalty': repeat_penalty, 'max_tokens': max_tokens,
            # The server sees at its next token that a streamed request was canceled, but any other only after seconds.
            'cache_prompt': False, 'stream': True,
            'grammar': grammar or '',
        })
        timing['httpMs'] += (time.perf_counter() - started) * 1000
        timing['attempts'] += 1
        try:
            *events, end = [line[6:] for line in reply.splitlines() if line.startswith(b'data: ')]
            if end != b'[DONE]':
                raise ValueError('The stream was cut off.')
            events = [json.loads(event) for event in events]
            choices = [event['choices'][0] for event in events if event['choices']]
            text = ''.join(choice['delta'].get('content') or '' for choice in choices)
            finish_reason = next((choice['finish_reason'] for choice in reversed(choices) if choice.get('finish_reason')), None)
            observed = events[-1].get('timings')
        except (ValueError, KeyError, IndexError, TypeError, AttributeError) as error:
            raise NativeServerError('Native translation server returned an invalid response.') from error
        for source, target in (('prompt_ms', 'promptMs'), ('predicted_ms', 'predictedMs')):
            value = observed.get(source) if isinstance(observed, dict) else None
            if (isinstance(value, (int, float)) and not isinstance(value, bool)
                    and 0 <= value <= 180_000 and math.isfinite(value)
                    and timing[target] is not None):
                timing[target] += value
            else:
                timing[target] = None
        if (timing['promptMs'] is not None and timing['predictedMs'] is not None
                and timing['promptMs'] + timing['predictedMs'] > timing['attempts'] * 180_000):
            timing['promptMs'] = timing['predictedMs'] = None
        if finish_reason == 'length' and repeat_penalty < RETRY_REPEAT_PENALTY:
            # A greedy decode that hits the cap is almost always looping; one stricter retry ends most loops.
            return self.complete(caller, prompt, max_tokens, grammar, timing, RETRY_REPEAT_PENALTY)
        return complete_text(text, finish_reason)

    def close(self):
        with self.lock:
            self.closed = True
            process, self.process = self.process, None
            if process is None:
                return
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=10)
            if self.stderr_thread is not None:
                self.stderr_thread.join(timeout=1)
                self.stderr_thread = None
            if process.stderr is not None:
                process.stderr.close()
