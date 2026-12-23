"""Offline JSON-lines translation worker, protocol 2. stdout is reserved for protocol replies."""

import argparse
import bisect
import hashlib
import json
import os
import re
from pathlib import Path
import sys
import threading
import time

from native_server import (Caller, EmptyTranslationError, NativeServer, NativeServerError, OutputLimitError, complete_text, notice,
                           telemetry)
import names
import vocabulary


os.environ['HF_HUB_OFFLINE'] = '1'
os.environ['TRANSFORMERS_OFFLINE'] = '1'
os.environ['HF_HUB_DISABLE_TELEMETRY'] = '1'

CANONICAL_PROMPT_REVISION = 'canonical-passage-v5'
CANONICAL_CONTEXT_TOKENS = 2048

LANGUAGES = {'ja': 'Japanese', 'ko': 'Korean', 'en': 'English', 'th': 'Thai'}
# Thai manga excludes source scripts and accented Latin leakage while retaining ASCII names and handles.
THAI_MANGA_GRAMMAR_REVISION = 'thai-manga-v4'
THAI_MANGA_GRAMMAR = r'root ::= [^\u00c0-\u024f\u0300-\u036f\u1e00-\u1eff\u3000-\u303f\u3040-\u30ff\u3400-\u9fff\uf900-\ufaff\u1100-\u11ff\u3130-\u318f\uac00-\ud7af]+'


def normalize_emphasis(text, source):
    # Source punctuation makes ownership ambiguous; escaped and unmatched markers stay literal.
    if '*' in source or '_' in source:
        return text
    pattern = r'(?<![\w\\*_])(?P<mark>\*\*|__|\*)(?P<body>[^\s*_\\](?:[^*_\\\n]*?[^\s*_\\])?)(?P=mark)(?![\w*_])'
    return re.sub(pattern, lambda match: match['body'] if any(c.isalpha() for c in match['body'])
                  else match[0], text)


class InvalidRequest(ValueError):
    """The request itself cannot be served. Asking again gives the same answer."""


# What the app must know of an error. "failed" may pass, so it asks again; the others would only repeat themselves.
CODES = {OutputLimitError: 'output_limit', InvalidRequest: 'invalid', EmptyTranslationError: 'invalid',
         FileNotFoundError: 'missing', ModuleNotFoundError: 'missing'}


class Job(Caller):
    """One request: a complete passage to translate, or the start of the engine."""

    def __init__(self, request, arrived):
        super().__init__()
        self.request, self.arrived = request, arrived
        self.owner = {name: request[name] for name in ('id', 'gen', 'pass') if type(request.get(name)) is int}
        self.fault = None

    def validate(self):
        text, blocks, scope = (self.request.get(name) for name in ('text', 'blocks', 'scope'))
        source, target, suppress_sheet = self.request.get('source'), self.request.get('target'), self.request.get('suppressSheet', False)
        if (not isinstance(blocks, list) or not 1 <= len(blocks) <= 16
                or any(not isinstance(block, str) or not block.strip() for block in blocks)
                or '\n'.join(blocks) != text or len(text) > 4000
                or not isinstance(scope, str) or not scope or len(scope) > 64):
            raise InvalidRequest('Invalid complete passage; at most 4000 characters in unchanged and ordered source blocks.')
        if not isinstance(suppress_sheet, bool):
            raise InvalidRequest('suppressSheet must be true or false.')
        if not isinstance(source, str) or not isinstance(target, str):
            raise InvalidRequest('source and target must be language codes.')
        self.comic = source.lower().endswith(('-comic', '-vert'))
        self.source, self.target = source.split('-', 1)[0].lower(), target.split('-', 1)[0].lower()
        if self.source not in LANGUAGES or self.target not in LANGUAGES or self.source == self.target:
            raise InvalidRequest('source and target must be two of the supported languages: ja, ko, en, th.')
        try:
            data = ''.join(f'{len(value.encode("utf-8"))}:{value}' for value in [scope, *blocks])
            self.revision = hashlib.sha256(data.encode('utf-8')).hexdigest().upper()
        except UnicodeEncodeError as error:
            raise InvalidRequest('The passage has characters that UTF-8 cannot hold.') from error
        self.text, self.scope, self.suppress_sheet = text, scope, suppress_sheet


class PythonRuntime:
    """The engine without llama-server."""
    parallelism, backend = 1, 'compatibility'

    def __init__(self, llama, cuda):
        self.llama, self.cuda = llama, cuda

    @property
    def assets(self):
        import llama_cpp
        from llama_cpp import llama_cpp as runtime
        return [Path(llama_cpp.__file__), Path(runtime._lib._name)]

    def tokenize(self, job, text):
        return self.llama.tokenize(text.encode('utf-8'))

    def _formatted(self, prompt):
        from llama_cpp.llama_chat_format import Jinja2ChatFormatter
        template = self.llama.metadata.get('tokenizer.chat_template')
        if not isinstance(template, str) or not template:
            raise ValueError('The compatibility runtime has no qualified chat template; no passage was dispatched.')
        formatter = Jinja2ChatFormatter(template=template,
            eos_token=self.llama._model.token_get_text(self.llama.token_eos()),
            bos_token=self.llama._model.token_get_text(self.llama.token_bos()),
            stop_token_ids=[self.llama.token_eos()])
        formatted = formatter(messages=[{'role': 'user', 'content': prompt}])
        tokens = self.llama.tokenize(formatted.prompt.encode('utf-8'),
                                     add_bos=not formatted.added_special, special=True)
        return tokens, formatted

    def chat_prompt_tokens(self, job, prompt):
        return self._formatted(prompt)[0]

    def complete(self, job, prompt, max_tokens, grammar, timing):
        # Dispatch exactly the tokenized template used for capacity checking.
        tokens, formatted = self._formatted(prompt)
        options = {}
        if grammar:
            from llama_cpp import LlamaGrammar
            options['grammar'] = LlamaGrammar.from_string(grammar, verbose=False)
        job.check()
        ends = formatted.stopping_criteria
        # Asked at every token: on a CPU a long passage takes 40 s, and the app ends a worker that keeps a canceled one for 30.
        response = self.llama.create_completion(prompt=tokens, stop=formatted.stop,
            stopping_criteria=lambda *state: job.canceled or ends is not None and ends(*state), temperature=0, top_p=0.6, top_k=20,
            repeat_penalty=1.05, max_tokens=max_tokens, **options)
        job.check()
        try:
            return complete_text(response['choices'][0]['text'], response['choices'][0]['finish_reason'])
        except (KeyError, IndexError, TypeError, AttributeError) as error:
            raise ValueError('The local model returned an invalid translation.') from error


class Translator:
    def __init__(self, model_path, device, native_path=None):
        self.model_path = Path(model_path).resolve()
        self.device = device
        self.native_path = (Path(native_path).resolve() if native_path is not None else
                            Path(__file__).resolve().parent.parent / '.tools/llama-server/llama-server.exe')
        self.native = None
        self.closed = False
        self.slow = False  # Something faster failed, so a new process may be faster again.
        self.asset_hashes = {}
        self.hashing = threading.Lock()
        self.dll_directories = []

    def _model_file(self):
        models = list(self.model_path.glob('*.gguf'))
        if len(models) != 1:
            raise FileNotFoundError('Local model is missing or ambiguous. Run local-model/setup.ps1; the model folder must contain exactly one GGUF file.')
        return models[0]

    def load(self):
        """The engine for the jobs from now on: llama-server, or the Python runtime once the server failed or died."""
        model = self._model_file()
        if self.native is None and self.device != 'cpu' and self.native_path.is_file():
            self.native = NativeServer(self.native_path, model)
            try:
                if self.closed:  # close() did not see this server.
                    raise NativeServerError('The worker is closing.')
                self.native.start()
                return self.native
            except Exception:
                if self.device != 'auto' or self.closed:
                    raise
        if self.native is not None:
            self.native.close()
            self.slow = True
            notice('Native CUDA translation unavailable; using the local Python runtime.')
        return self._load_legacy(model)

    def _load_legacy(self, model):
        # Full CUDA setup also installs the OCR Torch wheel, which carries CUDA runtime DLLs.
        # Register that folder without importing Torch or allocating its CUDA context.
        torch_dlls = Path(sys.prefix) / 'Lib/site-packages/torch/lib'
        if sys.platform == 'win32' and torch_dlls.is_dir() and not self.dll_directories:
            self.dll_directories.append(os.add_dll_directory(str(torch_dlls)))
            os.environ['PATH'] = str(torch_dlls) + os.pathsep + os.environ.get('PATH', '')
        from llama_cpp import Llama, llama_supports_gpu_offload

        use_cuda = self.device != 'cpu' and llama_supports_gpu_offload()
        if self.device == 'cuda' and not use_cuda:
            raise RuntimeError('The installed local runtime has no CUDA support. Run setup with -Cuda.')
        try:
            return PythonRuntime(Llama(model_path=str(model), n_ctx=2048,
                                       n_gpu_layers=-1 if use_cuda else 0, n_threads=4,
                                       n_batch=128, n_ubatch=64, flash_attn=use_cuda,
                                       verbose=False), use_cuda)
        except (RuntimeError, ValueError, OSError):
            if self.device != 'auto' or not use_cuda:
                raise
            self.slow = True
            notice('CUDA unavailable; using local CPU translation.')
            self.device = 'cpu'
            return self._load_legacy(model)

    def close(self):
        """End the server, also one that starts. The Python runtime ends with the process: it may still run a job."""
        self.closed = True
        if self.native is not None:
            self.native.close()

    def _hashes(self, paths):
        paths = [path.resolve() for path in paths]
        with self.hashing:  # One thread hashes a file, the others wait for the result.
            started, known = time.perf_counter(), len(self.asset_hashes)
            for path in paths:
                if path not in self.asset_hashes:
                    with path.open('rb') as stream:
                        self.asset_hashes[path] = hashlib.file_digest(stream, 'sha256').hexdigest()
            if len(self.asset_hashes) > known:
                telemetry('hash', started)
            return [self.asset_hashes[path] for path in paths]

    def _assets(self):
        return [self._model_file(), Path(__file__), Path(__file__).with_name('native_server.py'), Path(sys.executable)]

    def hash_assets(self):
        """Hash ahead what every proof names: reading the model file takes seconds."""
        try:
            self._hashes([*self._assets(), self.native_path])
        except (OSError, ValueError):
            pass  # The first job reports what is missing.

    def _configuration_identity(self, engine):
        configuration = {'assets': self._hashes([*self._assets(), *engine.assets]),
                         'backend': engine.backend,
                         'cuda': engine.cuda, 'context': CANONICAL_CONTEXT_TOKENS,
                         'temperature': 0, 'topP': 0.6, 'topK': 20, 'repeatPenalty': 1.05,
                         'promptRevision': CANONICAL_PROMPT_REVISION, 'grammarRevision': THAI_MANGA_GRAMMAR_REVISION,
                         'glossary': vocabulary.identity()}
        return hashlib.sha256(json.dumps(configuration, sort_keys=True).encode('utf-8')).hexdigest().upper()

    @staticmethod
    def _canonical_prompt(source, target, comic, text, balloons=1, use_sheet=True):
        # Hy-MT2's documented default and terminology templates; general terms use the latter.
        pairs = dict(vocabulary.matches(text) if source == 'ja' and use_sheet else [])
        reference = ''.join(f'{name} translates to {thai}\n' for name, thai in pairs.items())
        prefix = f'Reference the following translations:\n{reference}\n' if reference else ''
        if balloons > 1:
            # Connected balloons are one utterance: translated whole, so Thai word order is free; the caller splits it
            # across the balloons. Per-balloon tags made the model follow Japanese order (ซาราเมะของ / ความรักไม่หวาน).
            # A space keeps the pause between balloons (オタケイ なーに描いてんの?) without forcing a sentence break.
            text = ' '.join(block.strip() for block in text.split('\n'))
        return (f'{prefix}Translate the following text into {LANGUAGES[target]}. Note that you must ONLY output '
                f'the translated result without any additional explanation:\n\n{text}')

    @staticmethod
    def _balloon_count(scope, text):
        # A canonical 'joined:N' scope is N connected balloons, one source line each.
        count = int(scope.split(':', 1)[1]) if isinstance(scope, str) and re.fullmatch(r'joined:\d+', scope) else 1
        return count if count > 1 and len(text.split('\n')) == count else 1

    def translate(self, job, engine):
        """The translation of one complete passage and its proof."""
        # The overlay removes Japanese lettering; constrain generation before it can lose words.
        grammar = THAI_MANGA_GRAMMAR if job.comic and job.source == 'ja' and job.target == 'th' else None
        started = time.perf_counter()
        input_tokens = len(engine.tokenize(job, job.text))
        if input_tokens > 512:
            raise InvalidRequest('The passage exceeds 512 model tokens.')
        max_tokens = min(512, max(128, input_tokens * 3 + 32))
        prompt = self._canonical_prompt(job.source, job.target, job.comic, job.text,
                                        self._balloon_count(job.scope, job.text), not job.suppress_sheet)
        prompt_tokens = len(engine.chat_prompt_tokens(job, prompt))
        if prompt_tokens + max_tokens > CANONICAL_CONTEXT_TOKENS:
            raise InvalidRequest('The complete prompt and requested output exceed the pinned runtime context.')
        telemetry('tokenize', started, job.owner, count=1)
        if job.fault:
            complete_text('', 'length')  # Raises what a second output limit raises.
        timing = {'queueMs': (time.perf_counter() - job.arrived) * 1000, 'httpMs': 0,
                  'promptMs': 0, 'predictedMs': 0, 'attempts': 0}
        translated = engine.complete(job, prompt, max_tokens, grammar, timing)
        measured = {}
        if timing['attempts']:  # Only llama-server reports times.
            measured = {'timing': timing}
            telemetry('generate', owner=job.owner, ms=timing['httpMs'], passage=job.revision,
                      **{name: timing[name] for name in ('queueMs', 'promptMs', 'predictedMs', 'attempts')})
        translated = normalize_emphasis(translated, job.text)
        if job.target == 'th' and not job.suppress_sheet:
            translated = vocabulary.edit(translated, *((job.text, job.scope) if job.source == 'ja' else ()))
        if not translated.strip() or len(translated) > 16000:
            raise ValueError('Invalid or over-budget canonical output.')
        return translated, {'sourceRevision': job.revision, 'configurationIdentity': self._configuration_identity(engine),
                            'promptRevision': CANONICAL_PROMPT_REVISION, 'glossaryIdentity': vocabulary.identity(),
                            'finishReason': 'stop', 'mangaMode': job.comic, 'promptTokens': prompt_tokens,
                            'outputTokenLimit': max_tokens, 'contextTokenLimit': CANONICAL_CONTEXT_TOKENS, **measured}


class Service:
    """Protocol 2. The thread that reads the app's lines hands jobs to four others, one per slot of llama-server."""

    def __init__(self, translator, output, fault=(None, 0)):
        self.translator, self.output, self.fault = translator, output, fault
        self.open, self.translations = set(), 0
        self.writing = threading.Lock()
        self.changed = threading.Condition()  # Guards everything below. Nobody writes a line while holding it.
        self.waiting, self.running = [], []
        self.engine, self.loading, self.closed = None, False, False
        self.threads = [threading.Thread(target=self._work, daemon=True) for _ in range(NativeServer.parallelism)]
        for thread in self.threads:
            thread.start()

    def read(self, line):
        """Take one line of the app. Whatever takes time happens on the other threads, so a cancel is never late."""
        arrived, problem = time.perf_counter(), None
        try:
            request = json.loads(line)
        except (ValueError, RecursionError):
            request = None
        if not isinstance(request, dict):
            request = {}
        current, op, number = request.get('v') == 2, request.get('op'), request.get('id')
        if current and op == 'cancel' and isinstance(request.get('ids'), list):
            return self._cancel(request['ids'])
        if type(number) is not int or number < 1:
            number, problem = 0, 'A line must be a JSON object with a positive id.'
        elif number in self.open:
            problem = 'This id is still open.'
        elif not current or op not in ('start', 'translate'):
            problem = 'This protocol version or operation is unknown.'
        if problem:
            return self._write({'id': number, 'ev': 'error', 'code': 'protocol', 'message': problem})
        self.open.add(number)
        job = Job(request, arrived)
        telemetry('request-start', owner=job.owner, count=int(op == 'translate'))
        try:
            if op == 'translate':
                job.validate()
                self.translations += 1
                job.fault = self.fault[0] if self.translations == self.fault[1] else None
        except InvalidRequest as error:
            return self._end(job, error)
        with self.changed:
            self.waiting.append(job)
            self.changed.notify_all()

    def _cancel(self, numbers):
        with self.changed:
            gone = [job for job in self.waiting if job.owner['id'] in numbers]
            self.waiting = [job for job in self.waiting if job not in gone]
            for job in gone + [job for job in self.running if job.owner['id'] in numbers]:
                job.cancel()
        for job in gone:
            self._end(job)

    def close(self):
        """End of stdin. Perhaps nobody reads the last lines, so this thread writes none and waits a second at most."""
        deadline = time.monotonic() + 1
        with self.changed:
            self.closed = True
            for job in self.waiting + self.running:
                job.cancel()
            self.changed.notify_all()
        self.translator.close()
        for thread in self.threads:
            thread.join(max(0, deadline - time.monotonic()))

    def _write(self, reply):
        with self.writing:
            print(json.dumps(reply, ensure_ascii=False), file=self.output, flush=True)

    def _end(self, job, outcome=None):
        """Write the only last line of a request. The outcome is the fields of its result or what stopped it."""
        if job.canceled:
            event, fields, logged = 'canceled', {}, {'ok': False, 'canceled': True}
        elif isinstance(outcome, Exception):
            event, fields = 'error', {'code': CODES.get(type(outcome), 'failed'), 'message': str(outcome)}
            logged = {'ok': False, 'error': type(outcome).__name__}
        else:
            event, fields, logged = 'result', outcome, {'ok': True}
        # Before the reply, because the app may stop the worker as soon as it reads it.
        telemetry('request-end', job.arrived, job.owner, **logged)
        self.open.discard(job.owner['id'])  # The app may send the same request again.
        self._write({'id': job.owner['id'], 'ev': event, **fields})

    def _ready(self):
        return self.closed or self.waiting and not self.loading and (
            self.engine is None or len(self.running) < self.engine.parallelism)

    def _work(self):
        while True:
            with self.changed:
                self.changed.wait_for(self._ready)
                if self.closed and not self.waiting:
                    return
                engine, job = self.engine, None
                if engine is None and not self.closed:
                    self.loading = True
                else:
                    job = self.waiting.pop(0)
                    self.running.append(job)
            if job is None:
                self._load()
            else:
                self._run(job, engine)

    def _load(self):
        engine, failed = None, []
        try:
            engine = self.translator.load()
        except Exception as error:
            outcome = error
        with self.changed:
            self.engine, self.loading = engine, False
            if engine is None:
                failed, self.waiting = self.waiting, []
            self.changed.notify_all()
        for job in failed:
            self._end(job, outcome)

    def _run(self, job, engine):
        outcome = self._serve(job, engine)
        job.hang_up()
        with self.changed:
            self.running.remove(job)
            again = outcome is None and not job.canceled
            if again:
                bisect.insort(self.waiting, job, key=lambda waiting: waiting.arrived)
                if self.engine is engine:
                    self.engine = None  # The first thread that is free loads another.
            self.changed.notify_all()
        if not again:
            self._end(job, outcome)

    def _serve(self, job, engine):
        """The fields of the result, what stopped the job, or None if its server died and the next engine shall run it."""
        try:
            job.check()
            state = {'parallelism': engine.parallelism, **({'slow': ['translation']} if self.translator.slow else {})}
            if job.request['op'] == 'start':
                return state
            if job.fault == 'exit':
                os._exit(3)
            if job.fault == 'hang':
                threading.Event().wait()
            if job.fault == 'failed':
                raise RuntimeError('This failure was asked for.')
            try:
                translation, proof = self.translator.translate(job, engine)
            except NativeServerError:
                if self.translator.device == 'cuda' or engine.alive(job):
                    raise
                return None
            return {'translation': translation, **state, 'canonical': proof}
        except Exception as error:
            return error


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--model', required=True)
    parser.add_argument('--device', choices=('auto', 'cpu', 'cuda'),
                        default=os.environ.get('LOCAL_TRANSLATOR_DEVICE', 'auto'))
    args = parser.parse_args()
    fault = os.environ.get('TSUZUKI_LLM_FAULT', '')
    kind, _, count = fault.partition('@')
    if fault and not (kind in ('output-limit', 'failed', 'exit', 'hang') and re.fullmatch('[1-9][0-9]*', count)):
        parser.error('TSUZUKI_LLM_FAULT must be output-limit, failed, exit or hang, and @<n> for the translation that ends so.')
    # The Python runtime points the standard output of the process at nothing while it reads a model file, so the replies
    # go through a copy.
    replies = os.fdopen(os.dup(1), 'w', encoding='utf-8', errors='replace')
    # A DLL that loads while a thread waits for a line asks Windows about standard input and hangs until the line comes.
    # So the DLLs of the Python runtime find an empty standard input, and the lines come through a copy of the real one.
    lines = os.fdopen(os.dup(0), 'rb')
    with open(os.devnull, 'rb') as nothing:
        os.dup2(nothing.fileno(), 0)
    telemetry('start', pid=os.getpid())
    translator = Translator(args.model, args.device)
    threading.Thread(target=translator.hash_assets, daemon=True).start()
    service = Service(translator, replies, (kind, int(count or 0)))
    try:
        for line in lines:
            service.read(line)
    finally:
        service.close()
    os._exit(0)  # Threads may still load, hash or generate.


if __name__ == '__main__':
    main()
