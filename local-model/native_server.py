"""Authenticated loopback client for the bundled native llama-server."""

from collections import deque
import concurrent.futures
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
import urllib.error
import urllib.request


RETRY_REPEAT_PENALTY = 1.3

request_owner = {}  # id, gen and pass of the request that worker.serve is handling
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


def telemetry(stage, started=None, **fields):
    """Report a stage of the request in hand: numbers, hashes and fixed names, never page text, paths or messages."""
    if started is not None:
        fields = {'ms': (time.perf_counter() - started) * 1000, **fields}
    write_event({**request_owner, 'ev': 't', 'stage': stage, **fields})


class OutputLimitError(ValueError):
    """A complete translation was not produced within this request's output budget."""


class NativeServerError(RuntimeError):
    pass


class NativeServer:
    parallelism = 4

    def __init__(self, executable, model):
        self.executable = Path(executable).resolve()
        self.model = Path(model).resolve()
        self.api_key = secrets.token_urlsafe(32)
        self.port = self._free_port()
        self.process = None
        self.stderr_lines = deque(maxlen=100)
        self.stderr_thread = None
        self.job_timings = {}
        self.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    @staticmethod
    def _free_port():
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
            listener.bind(('127.0.0.1', 0))
            return listener.getsockname()[1]

    def start(self):
        if self.process is not None:
            return
        if not self.executable.is_file():
            raise FileNotFoundError(f'Native translation runtime is missing: {self.executable}')
        command = [
            str(self.executable), '--model', str(self.model), '--host', '127.0.0.1',
            '--port', str(self.port), '--threads', '4', '--n-gpu-layers', '99',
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
        self.process = subprocess.Popen(
            command, cwd=self.executable.parent, env=environment,
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
            startupinfo=startup, creationflags=creation_flags, text=True, encoding='utf-8',
            errors='replace',
        )
        telemetry('server-start', pid=self.process.pid)
        self.stderr_thread = threading.Thread(
            target=self._drain_stderr, args=(self.process.stderr,), daemon=True)
        self.stderr_thread.start()
        try:
            self._wait_ready()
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

    def _request(self, path, body=None, timeout=180, authenticated=True):
        data = None if body is None else json.dumps(body, ensure_ascii=False).encode('utf-8')
        headers = {'Content-Type': 'application/json'}
        if authenticated:
            headers['Authorization'] = f'Bearer {self.api_key}'
        request = urllib.request.Request(
            f'http://127.0.0.1:{self.port}{path}', data=data, headers=headers)
        with self.opener.open(request, timeout=timeout) as response:
            return json.loads(response.read().decode('utf-8'))

    def _wait_ready(self):
        deadline = time.monotonic() + 120
        while time.monotonic() < deadline:
            if self.process.poll() is not None:
                detail = '\n'.join(self.stderr_lines)
                raise NativeServerError(f'Native translation server stopped during startup. {detail[-2000:]}')
            try:
                try:
                    health = self._request('/health', timeout=1, authenticated=False)
                except urllib.error.HTTPError as error:
                    if error.code != 401:
                        raise
                    health = self._request('/health', timeout=1, authenticated=True)
                if health.get('status') == 'ok':
                    props = self._request('/props', timeout=2, authenticated=True)
                    if not isinstance(props, dict):
                        raise NativeServerError('Native translation server returned invalid properties.')
                    reported = props.get('model_path')
                    if reported and Path(reported).resolve() != self.model:
                        raise NativeServerError('Another service answered on the native translation port.')
                    slots = props.get('total_slots')
                    if slots is not None and slots != self.parallelism:
                        raise NativeServerError('Native translation server activated an unexpected slot count.')
                    return
            except (OSError, urllib.error.URLError, json.JSONDecodeError):
                pass
            time.sleep(0.05)
        raise NativeServerError('Native translation server did not become ready.')

    def tokenize(self, text):
        try:
            response = self._request('/tokenize', {
                'content': text, 'add_special': True, 'parse_special': False,
            })
        except (OSError, urllib.error.URLError, json.JSONDecodeError) as error:
            raise NativeServerError(f'Native translation tokenization failed: {error}') from error
        tokens = response.get('tokens') if isinstance(response, dict) else None
        if not isinstance(tokens, list) or any(not isinstance(token, int) for token in tokens):
            raise NativeServerError('Native translation server returned invalid tokens.')
        return tokens

    def chat_prompt_tokens(self, prompt):
        """Count the actual server-applied chat template, not just the source text."""
        try:
            applied = self._request('/apply-template', {
                'messages': [{'role': 'user', 'content': prompt}], 'add_generation_prompt': True,
            })
            rendered = applied.get('prompt') if isinstance(applied, dict) else None
            if not isinstance(rendered, str):
                raise NativeServerError('Native runtime did not expose its complete chat prompt.')
            response = self._request('/tokenize', {'content': rendered, 'add_special': True, 'parse_special': True})
            tokens = response.get('tokens') if isinstance(response, dict) else None
            if not isinstance(tokens, list) or any(not isinstance(token, int) for token in tokens):
                raise NativeServerError('Native runtime returned invalid complete-prompt tokens.')
            return tokens
        except (OSError, urllib.error.URLError, json.JSONDecodeError) as error:
            raise NativeServerError(f'Native complete-prompt tokenization failed: {error}') from error

    def _complete(self, key, prompt, max_tokens, grammar=None, repeat_penalty=1.05, timing=None):
        started = time.perf_counter()
        response = self._request('/v1/chat/completions', {
            'messages': [{'role': 'user', 'content': prompt}],
            'temperature': 0, 'top_p': 0.6, 'top_k': 20,
            'repeat_penalty': repeat_penalty, 'max_tokens': max_tokens,
            'cache_prompt': False, 'stream': False,
            'grammar': grammar or '',
        })
        if timing is not None:
            timing['httpMs'] += (time.perf_counter() - started) * 1000
            timing['attempts'] += 1
            observed = response.get('timings', {})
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
        try:
            choice = response['choices'][0]
            if choice.get('finish_reason') == 'length' and repeat_penalty < RETRY_REPEAT_PENALTY:
                # A greedy decode that hits the cap is almost always looping; one stricter retry ends most loops.
                return self._complete(key, prompt, max_tokens, grammar, RETRY_REPEAT_PENALTY, timing)
            if choice.get('finish_reason') == 'length':
                raise OutputLimitError('Translation reached its output limit; select a smaller text region.')
            if choice.get('finish_reason') != 'stop':
                raise ValueError('Native translation server returned an invalid finish reason.')
            translated = choice['message']['content'].strip()
        except (KeyError, IndexError, TypeError, AttributeError) as error:
            raise NativeServerError('Native translation server returned an invalid response.') from error
        if not translated:
            raise ValueError('The local model returned an empty translation.')
        return key, translated

    def complete_many(self, jobs, grammar=None, strict_completion=False, finished=None):
        """Yield results as they arrive; finished(key, timing) runs at that moment, however busy the caller is."""
        self.job_timings = {}
        def complete(job, queued_at):
            timing = {'queueMs': (time.perf_counter() - queued_at) * 1000, 'httpMs': 0,
                      'promptMs': 0, 'predictedMs': 0, 'attempts': 0}
            try:
                result = self._complete(*job, grammar=grammar, timing=timing)
            finally:
                self.job_timings[job[0]] = timing
            if finished is not None:
                finished(job[0], timing)
            return result
        executor = concurrent.futures.ThreadPoolExecutor(max_workers=self.parallelism)
        futures = [executor.submit(complete, job, time.perf_counter()) for job in jobs]
        failed = False
        try:
            for future in concurrent.futures.as_completed(futures):
                try:
                    yield future.result()
                except Exception as error:
                    failed = True
                    self.close()
                    for pending in futures:
                        pending.cancel()
                    if isinstance(error, OutputLimitError) or strict_completion and isinstance(error, ValueError):
                        raise
                    raise NativeServerError(f'Native translation failed: {error}') from error
        finally:
            executor.shutdown(wait=True, cancel_futures=failed)

    def close(self):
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
