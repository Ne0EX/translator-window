# Local translation runtime

Run `./scripts/setup.ps1 -Cuda` for an NVIDIA GPU, or omit `-Cuda` for CPU.
The standalone `local-model/setup.ps1 -Cuda` installs only translation: a pinned
native llama.cpp CUDA runtime under `.tools/llama-server`, a Python 3.12 `.venv`,
the legacy llama-cpp-python fallback, and the verified Hy-MT2 model under
`models/hy-mt2`. Internet is needed only for setup. Recreate `.venv` with setup if
the project is moved or copied to another machine; virtual environments are not
portable. Rerunning setup without `-Cuda` neither downloads nor removes an installed
native CUDA runtime.

The app launches `.venv/Scripts/python.exe local-model/worker.py --model models/hy-mt2`.
The persistent worker reads JSON lines from stdin and ends each request with one line
on stdout. With CUDA setup it prefers the bundled `llama-server.exe`, started
as a hidden child on a random `127.0.0.1` port with a per-process API key, proxies
disabled, and network downloads disabled. Captured text stays on the computer: it
passes through the worker pipe and authenticated local loopback only. No service or
global `PATH` entry is created. If the native executable is absent or fails in `auto`
mode, the worker uses the embedded Python runtime instead.

On Windows the native child loads the GGUF with `--load-mode none`. The pinned
runtime cannot release offloaded ranges from a memory-mapped file until shutdown.
On the target machine, direct loading reduced the native working set from
1.86-1.90 GiB to about 0.62 GiB and improved startup in both AB/BA orderings. It
increased private commit by about 248 MiB for the host model buffer. GPU allocation,
generation throughput, and effective model settings were unchanged. Automatic
memory fitting remains enabled.

Requests and replies (protocol 2), one JSON object per line:

```json
{"v":2,"id":1,"op":"start"}
{"id":1,"ev":"result","parallelism":4}
{"v":2,"id":2,"op":"translate","text":"Hello.","blocks":["Hello."],"scope":"independent","source":"en","target":"th","suppressSheet":false}
{"id":2,"ev":"result","translation":"สวัสดี","parallelism":4,"canonical":{"sourceRevision":"..."}}
{"v":2,"op":"cancel","ids":[2]}
```

- `start` loads the model without generating text. Without it the first `translate`
  loads it.
- `translate` takes one complete passage. `text` is its `blocks` joined with line
  breaks. The scope `joined:N` marks N connected balloons, translated as one utterance.
  `suppressSheet` leaves the term sheet out. `canonical` is the proof of the result:
  source, configuration, prompt and glossary revisions, token budgets, and the times
  that `llama-server` reports.
- Each `id` is a positive number that is not in use, and ends with `result`, `error` or
  `canceled`. Requests end in the order in which they are ready. The app may send a
  request that ended with `failed` again under its `id`.
- Four passages run at a time, one per slot of the server, and the next one starts when
  one ends. The legacy fallback runs one at a time and reports `"parallelism":1`. When
  something faster failed before, every result also says `"slow":["translation"]`: a new
  process may be faster again.
- `cancel` takes requests back and has no reply of its own. A waiting request ends at
  once. For a running one the worker closes the streamed completion, and the server
  frees the slot at the next token. The legacy fallback stops at its next token too.
- `error` has a `code`: `output_limit` (the translation reached its token limit, with
  `llama-server` also in the stricter second attempt), `invalid` (the request cannot be
  served, or the model has nothing to say to it), `missing` (a file the worker cannot work
  without), `protocol` (an unusable line) or `failed`. Only `failed` may pass when the
  request is sent again. An error costs its own request only.
- The end of stdin cancels everything and ends the server and the worker.

The server's RAM prompt-state cache is disabled because requests do not reuse server
prompts. The worker keeps no translations, the app does.
Stop, worker EOF, and app close release the worker and its native child. Protocol
failures restart the worker.

A request may carry the whole numbers `gen` and `pass`. They change no reply and no
prompt. With `TSUZUKI_EVENT_LOG=1` in its environment the worker names them and the
`id` in one JSON line per stage on stderr, and forwards the lines of `llama-server`. The
app writes both to its event log. A stage line holds numbers, hashes and fixed names,
never text. Set the variable only for a process that reads this stderr.

For checks of the app, `TSUZUKI_LLM_FAULT=<kind>@<n>` spoils the n-th `translate` request:
`output-limit` ends it as a second output limit would, `failed` with that code, `exit`
takes the whole worker along, and `hang` keeps its slot and never answers. With any other
value the worker does not start.

Supported UI codes are `ja`, `ko`, `en`, and `th`; tags such as `ja-vert`,
`en-US`, and `th-TH` normalize to their language prefix. A passage is limited to
16 blocks, 4,000 characters and 512 model tokens.
The model folder must contain exactly one `.gguf` file.

The prompts are the model's documented templates. A Japanese passage names the terms of
`vocabulary-ja-th.tsv` that occur in it; there is no page-specific glossary. With a
source tag that ends in `-comic` or `-vert`, Japanese to Thai is generated without source
script and accented Latin letters. Full-page context and JSON generation
were slower or less reliable in the local comparison and are not used.

In `auto` mode a server that does not start, or that no longer answers, is replaced by
the legacy runtime on the GPU or else the CPU, and the passages it held run again.
Set `LOCAL_TRANSLATOR_DEVICE=cpu` to force the embedded CPU
runtime, or `cuda` to require GPU acceleration and surface an error if it is
unavailable. The prompts and output limits are the
same on both paths. The approved four-slot native trial reduced dense translation
time, but one saved phrase meaning "father to child" changed to "father to student."
This is a known fidelity tradeoff, and no one-second end-to-end result is claimed.
OCR, capture, and rendering add their own latency. Cached regions return immediately.
See [the measured comparison](QUALITY.md).

Checks:

```powershell
.venv/Scripts/python.exe local-model/check.py --model models/hy-mt2
.tools/dotnet/dotnet.exe run --project local-model/check/BridgeCheck.csproj -- .venv/Scripts/python.exe
.tools/dotnet/dotnet.exe run --project tests/integration/IntegrationCheck.csproj -- .
.tools/dotnet/dotnet.exe run --project tests/manga/MangaCheck.csproj -- . artifacts/manga-test/page12.png
```

The Python worker rejects non-loopback connections, and the native child is launched
with its web UI, proxies, and network downloads disabled. Without `--model` the check
needs no model: a stand-in plays `llama-server`. It covers replies out of order, the
four slots, a cancel at every step, failing and dying servers, simulated CUDA failure,
output truncation, malformed lines and requests, missing files and the end of stdin.
`--model` adds all twelve directions between the four UI languages and a real cancel.
The bridge check verifies prewarming, in-flight cancellation, worker reuse,
response isolation, and process cleanup on disposal. The WPF manga check needs an unscaled local page fitting
within 1300 by 1800 pixels and an unobstructed desktop. Its captures verify
cold-start page visibility, translated captions, live scrolling, a new translated view,
blank-page visibility, and clearing on minimize and stop. These are rendering
and lifecycle assertions, not a claim of human-quality translation.

The model is [Tencent Hy-MT2-1.8B-GGUF](https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF)
Q8_0, Apache 2.0, revision `a0c709d9fac510f2c807aa3af52872340dc37a4a`.
Provisioning verifies its SHA256. Exact source card, copyright, license, file hash,
and pinned runtime wheel hashes are retained in [attribution](attribution/ATTRIBUTION.md)
and copied into the model folder. The runtime is llama-cpp-python 0.3.35, using
an official Windows CPU or CUDA 12.5 wheel whose SHA256 setup verifies.
The preferred CUDA server is official llama.cpp build `b11146`, commit
`7fe450e19305b828c199d602c23a8337aaa1f03b`. Setup verifies both release archives
before staged extraction and retains their licenses and
[native runtime provenance](attribution/NATIVE-RUNTIME.md) beside the installed files.
