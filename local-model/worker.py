"""Offline JSON-lines translation worker. stdout is reserved for protocol replies."""

import argparse
import hashlib
from collections import OrderedDict
import json
import os
import re
from pathlib import Path
import sys
import time

from native_server import NativeServer, NativeServerError, OutputLimitError, notice, request_owner, telemetry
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


class Translator:
    def __init__(self, model_path, device, native_path=None):
        self.model_path = Path(model_path).resolve()
        self.device = device
        self.native_path = (Path(native_path).resolve() if native_path is not None else
                            Path(__file__).resolve().parent.parent / '.tools/llama-server/llama-server.exe')
        self.engine = None
        self.using_cuda = False
        self.using_native = False
        self.native_failed = False
        self.cache = OrderedDict()
        self.cache_bytes = 0
        self.cache_entry_limit = 2048
        self.cache_byte_limit = 2 * 1024 * 1024
        self.reply_metadata = None
        self.asset_hashes = {}
        self.dll_directories = []

    @property
    def parallelism(self):
        return 4 if self.using_native else 1

    def _model_file(self):
        models = list(self.model_path.glob('*.gguf'))
        if len(models) != 1:
            raise ValueError('Local model is missing or ambiguous. Run local-model/setup.ps1; the model folder must contain exactly one GGUF file.')
        return models[0]

    def load(self):
        if self.engine is not None:
            return
        model = self._model_file()
        if self.device != 'cpu' and not self.native_failed and self.native_path.is_file():
            native = NativeServer(self.native_path, model)
            try:
                native.start()
                self.engine = native
                self.using_cuda = True
                self.using_native = True
                return
            except Exception:
                native.close()
                self.native_failed = True
                if self.device != 'auto':
                    raise
                notice('Native CUDA translation unavailable; using the local Python runtime.')
        self._load_legacy(model)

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
            self.engine = Llama(model_path=str(model), n_ctx=2048,
                                n_gpu_layers=-1 if use_cuda else 0, n_threads=4,
                                n_batch=128, n_ubatch=64, flash_attn=use_cuda,
                                verbose=False)
            self.using_cuda = use_cuda
            self.using_native = False
        except (RuntimeError, ValueError, OSError):
            if self.device != 'auto' or not use_cuda:
                raise
            notice('CUDA unavailable; using local CPU translation.')
            self.device = 'cpu'
            self.engine = None
            self._load_legacy(model)

    def close(self):
        engine, self.engine = self.engine, None
        self.using_cuda = False
        self.using_native = False
        if engine is not None:
            engine.close()

    def complete(self, prompt, max_tokens=512, grammar=None):
        options = {}
        if grammar:
            from llama_cpp import LlamaGrammar
            options['grammar'] = LlamaGrammar.from_string(grammar, verbose=False)
        try:
            return self.engine.create_chat_completion(
                messages=[{'role': 'user', 'content': prompt}], temperature=0, top_p=0.6,
                top_k=20, repeat_penalty=1.05, max_tokens=max_tokens,
                **options,
            )
        except (RuntimeError, ValueError, OSError):
            if self.device != 'auto' or not self.using_cuda:
                raise
            notice('CUDA inference unavailable; using local CPU translation.')
            self.engine.close()
            self.device, self.engine, self.using_cuda = 'cpu', None, False
            self.load()
            return self.complete(prompt, max_tokens, grammar)

    @staticmethod
    def _prompt(source, target, comic, text, context=''):
        if context:
            # Hy-MT2's documented contextual template: the passage informs the block, but only the block is translated.
            pairs = dict(vocabulary.matches(text, context) if source == 'ja' else [])
            reference = ''.join(f'{name} translates to {thai}\n' for name, thai in pairs.items())
            prefix = f'Reference the following translations:\n{reference}\n' if reference else ''
            return (f'{prefix}{context}\nReference the above information and translate the following text into '
                    f'{LANGUAGES[target]}. Do not translate the above information, and ONLY output the translated result '
                    f'without any additional explanation:\n\n{text}')
        kind = 'manga text' if comic else 'text'
        shared = (f'The following source passage is context only. Preserve its subjects and relationships. '
                  f'Translate only the current block below; do not repeat neighboring blocks.\n{context}\n'
                  if context else '')
        return (f'Translate the following {LANGUAGES[source]} {kind} into natural {LANGUAGES[target]}. '
                f'Preserve meaning, tone, names and numbers. Transliterate {LANGUAGES[source]} proper names '
                f'into {LANGUAGES[target]}. {shared}Only output the current block translation:\n{text}')

    def _tokens(self, text):
        if self.using_native:
            return self.engine.tokenize(text)
        return self.engine.tokenize(text.encode('utf-8'))

    @staticmethod
    def _legacy_result(response):
        try:
            choice = response['choices'][0]
            if choice.get('finish_reason') == 'length':
                raise OutputLimitError('Translation reached its output limit; select a smaller text region.')
            if choice.get('finish_reason') != 'stop':
                raise ValueError('The local model returned an invalid finish reason.')
            translated = choice['message']['content'].strip()
        except (KeyError, IndexError, TypeError, AttributeError) as error:
            raise ValueError('The local model returned an invalid translation.') from error
        if not translated:
            raise ValueError('The local model returned an empty translation.')
        return translated

    def _fallback_from_native(self):
        self.close()
        self.native_failed = True
        self.load()

    @staticmethod
    def source_revision(scope, blocks):
        data = ''.join(f'{len(value.encode("utf-8"))}:{value}' for value in [scope, *blocks])
        return hashlib.sha256(data.encode('utf-8')).hexdigest().upper()

    def _configuration_identity(self):
        def asset(path):
            path = Path(path).resolve()
            if path not in self.asset_hashes:
                digest = hashlib.sha256()
                with path.open('rb') as stream:
                    for chunk in iter(lambda: stream.read(1024 * 1024), b''):
                        digest.update(chunk)
                self.asset_hashes[path] = digest.hexdigest()
            return self.asset_hashes[path]
        assets = [self._model_file(), Path(__file__), Path(__file__).with_name('native_server.py'), Path(sys.executable)]
        if self.using_native:
            assets.append(self.native_path)
        else:
            import llama_cpp
            from llama_cpp import llama_cpp as runtime
            assets.extend([Path(llama_cpp.__file__), Path(runtime._lib._name)])
        started, known = time.perf_counter(), len(self.asset_hashes)
        hashes = [asset(path) for path in assets]
        if len(self.asset_hashes) > known:
            telemetry('hash', started)
        configuration = {'assets': hashes,
                         'backend': 'native' if self.using_native else 'compatibility',
                         'cuda': self.using_cuda, 'context': CANONICAL_CONTEXT_TOKENS,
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

    def _legacy_chat_tokens(self, prompt):
        from llama_cpp.llama_chat_format import Jinja2ChatFormatter
        template = self.engine.metadata.get('tokenizer.chat_template')
        if not isinstance(template, str) or not template:
            raise ValueError('The compatibility runtime has no qualified chat template; no passage was dispatched.')
        formatter = Jinja2ChatFormatter(template=template,
            eos_token=self.engine._model.token_get_text(self.engine.token_eos()),
            bos_token=self.engine._model.token_get_text(self.engine.token_bos()),
            stop_token_ids=[self.engine.token_eos()])
        formatted = formatter(messages=[{'role': 'user', 'content': prompt}])
        tokens = self.engine.tokenize(formatted.prompt.encode('utf-8'),
                                      add_bos=not formatted.added_special, special=True)
        return tokens, formatted

    def _canonical_complete(self, prompt, max_tokens, grammar):
        tokens, formatted = self._legacy_chat_tokens(prompt)
        if len(tokens) + max_tokens > CANONICAL_CONTEXT_TOKENS:
            raise ValueError('The complete prompt and requested output exceed the pinned runtime context.')
        options = {}
        if grammar:
            from llama_cpp import LlamaGrammar
            options['grammar'] = LlamaGrammar.from_string(grammar, verbose=False)
        # Dispatch exactly the tokenized template used for capacity checking.
        response = self.engine.create_completion(prompt=tokens, stop=formatted.stop,
            stopping_criteria=formatted.stopping_criteria, temperature=0, top_p=0.6, top_k=20,
            repeat_penalty=1.05, max_tokens=max_tokens, **options)
        try:
            choice = response['choices'][0]
            return {'choices': [{'finish_reason': choice['finish_reason'], 'message': {'content': choice['text']}}]}
        except (KeyError, IndexError, TypeError) as error:
            raise ValueError('Invalid complete-passage response.') from error

    def _remember(self, key, text):
        def retained(item, value):
            return len(json.dumps(item, ensure_ascii=False).encode('utf-8')) + len(value.encode('utf-8'))
        previous = self.cache.pop(key, None)
        if previous is not None:
            self.cache_bytes -= retained(key, previous)
        size = retained(key, text)
        if size > self.cache_byte_limit:
            return
        while self.cache and (len(self.cache) >= self.cache_entry_limit or self.cache_bytes + size > self.cache_byte_limit):
            old_key, old_text = self.cache.popitem(last=False)
            self.cache_bytes -= retained(old_key, old_text)
        self.cache[key] = text
        self.cache_bytes += size

    def translate(self, request, progress_callback=None):
        if not isinstance(request, dict):
            raise ValueError('Request must be a JSON object.')
        texts, source, target = request.get('texts'), request.get('source'), request.get('target')
        canonical = request.get('canonical', False)
        if not isinstance(canonical, bool):
            raise ValueError('canonical must be true or false.')
        self.reply_metadata = None
        progress = request.get('progress', False)
        if not isinstance(progress, bool):
            raise ValueError('progress must be true or false.')
        if not isinstance(texts, list) or len(texts) > 64 or any(
            not isinstance(text, str) or len(text) > 4000 for text in texts
        ):
            raise ValueError('texts must contain at most 64 strings, each at most 4000 characters.')
        contexts = request.get('contexts')
        if contexts is None:
            contexts = [''] * len(texts)
        if (not isinstance(contexts, list) or len(contexts) != len(texts)
                or any(not isinstance(context, str) or len(context) > 16000 for context in contexts)):
            raise ValueError('contexts must contain one bounded string per text.')
        if not isinstance(source, str) or not isinstance(target, str):
            raise ValueError('source and target must be language codes.')
        comic = source.lower().endswith(('-comic', '-vert'))
        source, target = source.split('-', 1)[0].lower(), target.split('-', 1)[0].lower()
        if source not in LANGUAGES or target not in LANGUAGES:
            raise ValueError('Supported language codes: ja, ko, en, th.')
        blocks, scopes = request.get('blocks'), request.get('scopes')
        suppress_sheet = request.get('suppressSheet', [False] * len(texts))
        if (not isinstance(suppress_sheet, list) or len(suppress_sheet) != len(texts)
                or any(not isinstance(value, bool) for value in suppress_sheet)
                or not canonical and any(suppress_sheet)):
            raise ValueError('suppressSheet must contain one boolean per canonical passage.')
        if canonical:
            if (any(contexts) or request.get('cache') is not False or not isinstance(blocks, list)
                    or not isinstance(scopes, list) or len(blocks) != len(texts) or len(scopes) != len(texts)):
                raise ValueError('Canonical jobs require unchanged ordered blocks, scopes, no contextual neighbors and caller-owned cancellation-safe caching.')
            for text, passage, scope in zip(texts, blocks, scopes):
                if (not isinstance(passage, list) or not 1 <= len(passage) <= 16
                        or any(not isinstance(block, str) or not block.strip() or len(block) > 4000 for block in passage)
                        or '\n'.join(passage) != text or not isinstance(scope, str) or not scope or len(scope) > 64):
                    raise ValueError('Invalid complete canonical passage; source blocks must remain unchanged and ordered.')
        # The overlay removes Japanese lettering; constrain generation before it can lose words.
        grammar = THAI_MANGA_GRAMMAR if comic and source == 'ja' and target == 'th' else None
        self.load()

        keys = [(source, target, comic, False, context, text) for text, context in zip(texts, contexts)]
        capacities = {}
        if canonical:
            if source == target:
                raise ValueError('Canonical model completion requires different source and target languages; source passthrough is not a generated stop result.')
            keys = [(source, target, comic, suppress_sheet[index], scopes[index], text) for index, text in enumerate(texts)]
            self.reply_metadata = [None] * len(texts)
        missing = list(dict.fromkeys(
            key for key, text in zip(keys, texts) if text.strip() and source != target and (canonical or key not in self.cache)))
        def prepare_jobs():
            started, prepared = time.perf_counter(), []
            for key in missing:
                context, text = key[-2:]
                input_tokens = len(self._tokens(text))
                if (input_tokens if canonical else len(self._tokens(text + '\n' + context))) > 512:
                    raise ValueError('A text region and its passage context exceed 512 model tokens.')
                max_tokens = min(512, max(128, input_tokens * 3 + 32))
                prompt = (self._canonical_prompt(source, target, comic, text, self._balloon_count(context, text), not key[-3])
                          if canonical else self._prompt(source, target, comic, text, context))
                if canonical:
                    tokens = self.engine.chat_prompt_tokens(prompt) if self.using_native else self._legacy_chat_tokens(prompt)[0]
                    if len(tokens) + max_tokens > CANONICAL_CONTEXT_TOKENS:
                        raise ValueError('The complete prompt and requested output exceed the pinned runtime context; no passage was dispatched.')
                    capacities[key] = {'promptTokens': len(tokens), 'outputTokenLimit': max_tokens, 'contextTokenLimit': CANONICAL_CONTEXT_TOKENS}
                prepared.append((key, prompt, max_tokens))
            telemetry('tokenize', started, count=len(prepared))
            return prepared

        try:
            jobs = prepare_jobs()
        except NativeServerError:
            if self.device != 'auto' or not self.using_native:
                raise
            notice('Native CUDA tokenization unavailable; using the local Python runtime.')
            self._fallback_from_native()
            jobs = prepare_jobs()

        output = [None] * len(texts)
        emitted = set()

        def publish_key(key, translated):
            if isinstance(translated, str) and source != target:
                translated = normalize_emphasis(translated, key[-1])
            if isinstance(translated, str) and target == 'th' and not key[-3]:
                translated = vocabulary.edit(translated, key[-1] if source == 'ja' else '', key[-2] if source == 'ja' else '')
            if canonical and (not isinstance(translated, str) or not translated.strip() or len(translated) > 16000):
                raise ValueError('Invalid or over-budget canonical output.')
            for index, item_key in enumerate(keys):
                if item_key == key:
                    output[index] = translated
                    if canonical:
                        metadata = {'sourceRevision': self.source_revision(scopes[index], blocks[index]),
                                    'configurationIdentity': self._configuration_identity(),
                                    'promptRevision': CANONICAL_PROMPT_REVISION, 'glossaryIdentity': vocabulary.identity(),
                                    'finishReason': 'stop', 'mangaMode': comic, **capacities[key]}
                        timing = getattr(self.engine, 'job_timings', {}).get(key) if self.using_native else None
                        if timing is not None:
                            metadata['timing'] = dict(timing)
                        self.reply_metadata[index] = metadata
                    if progress and progress_callback is not None and index not in emitted:
                        progress_callback(index, translated, metadata) if canonical else progress_callback(index, translated)
                        emitted.add(index)

        for key, text in zip(keys, texts):
            if not text.strip() or source == target:
                publish_key(key, text)
            elif not canonical and key in self.cache:
                publish_key(key, self.cache[key])

        def generated(key, timing):
            index = keys.index(key)
            passage = {'passage': self.source_revision(scopes[index], blocks[index])} if canonical else {}
            telemetry('generate', ms=timing['httpMs'], **passage,
                      **{name: timing[name] for name in ('queueMs', 'promptMs', 'predictedMs', 'attempts')})

        completed = set()
        if self.using_native and jobs:
            try:
                for key, translated in self.engine.complete_many(jobs, grammar=grammar, finished=generated,
                        **({'strict_completion': True} if canonical else {})):
                    if key in completed or key not in missing:
                        raise ValueError('Native translation returned an unexpected or duplicate job completion.')
                    if not canonical:
                        self._remember(key, translated)
                    completed.add(key)
                    publish_key(key, translated)
            except NativeServerError:
                if self.device != 'auto':
                    raise
                notice('Native CUDA inference unavailable; using the local Python runtime.')
                self._fallback_from_native()

        for key, prompt, max_tokens in jobs:
            if key in completed:
                continue
            if canonical:
                # A native fallback needs a fresh check against the effective compatibility template.
                prompt_tokens, _ = self._legacy_chat_tokens(prompt)
                if len(self._tokens(key[-1])) > 512 or len(prompt_tokens) + max_tokens > CANONICAL_CONTEXT_TOKENS:
                    raise ValueError('The complete passage exceeds the effective fallback runtime capacity.')
                capacities[key] = {'promptTokens': len(prompt_tokens), 'outputTokenLimit': max_tokens,
                                   'contextTokenLimit': CANONICAL_CONTEXT_TOKENS}
                response = self._canonical_complete(prompt, max_tokens, grammar)
            else:
                response = self.complete(prompt, max_tokens, grammar)
            translated = self._legacy_result(response)
            if not canonical:
                self._remember(key, translated)
            publish_key(key, translated)

        for key in keys:
            if key in self.cache:
                self.cache.move_to_end(key)
        if any(value is None for value in output):
            raise RuntimeError('Translation did not produce every requested result.')
        return output


def serve(translator, input_stream, output_stream):
    try:
        for line in input_stream:
            started, outcome = time.perf_counter(), {'ok': True}
            request_owner.clear()
            try:
                request = json.loads(line)
                fields = request if isinstance(request, dict) else {}
                request_owner.update({name: fields[name] for name in ('id', 'gen', 'pass') if type(fields.get(name)) is int})
                texts = fields.get('texts')
                telemetry('request-start', count=len(texts) if isinstance(texts, list) else 0)

                def progress(index, translation, canonical=None):
                    value = {'index': index, 'translation': translation}
                    if canonical is not None:
                        value['canonical'] = canonical
                    print(json.dumps(value, ensure_ascii=False),
                          file=output_stream, flush=True)

                translations = translator.translate(request, progress)
                reply = {'translations': translations, 'parallelism': translator.parallelism}
                if request.get('canonical') is True:
                    reply['canonical'] = translator.reply_metadata
                    reply['activeConfigurationIdentity'] = translator._configuration_identity()
            except Exception as error:
                outcome = {'ok': False, 'error': type(error).__name__}
                reply = {'error': str(error)}
                if isinstance(error, OutputLimitError):
                    reply['errorCode'] = 'output_limit'
            # Before the reply, because the app stops the worker as soon as it reads an error.
            telemetry('request-end', started, **outcome)
            print(json.dumps(reply, ensure_ascii=False), file=output_stream, flush=True)
    finally:
        translator.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--model', required=True)
    parser.add_argument('--device', choices=('auto', 'cpu', 'cuda'),
                        default=os.environ.get('LOCAL_TRANSLATOR_DEVICE', 'auto'))
    args = parser.parse_args()
    sys.stdin.reconfigure(encoding='utf-8')
    sys.stdout.reconfigure(encoding='utf-8')
    telemetry('start', pid=os.getpid())
    serve(Translator(args.model, args.device), sys.stdin, sys.stdout)


if __name__ == '__main__':
    main()
