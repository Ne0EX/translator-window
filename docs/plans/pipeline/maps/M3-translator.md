# M3. Translator: map of how one page is translated today

- Checkout read: `D:\Codingspace\translater-window\.cache\implement-spec\qa\latte-tune-20261123\wt-v24-split`, branch `v24-split`, commit `b1fea0d502eb29ec5b0ab85d28070bc707d3416e` (MEASURED: `git rev-parse HEAD`).
- Files in slice: `src/Translumo/Local/LocalTranslator.cs` (LT), `LocalTranslator.Canonical.cs` (LTC), `CanonicalTranslation.cs` (CT), `ThaiPassageDistribution.cs` (TPD), `local-model/worker.py` (W), `local-model/native_server.py` (NS). Callers read for context only: `LiveTranslationSession.cs` (LTS), `LocalWindow.cs` (LW), `InlineEmphasis.cs` (IE), `SubtitleOverlay.cs` (SO), `local-model/vocabulary.py` (V).
- Paths below are relative to the checkout; `src/Translumo/Local/` is dropped for C# files.
- Labels: MEASURED = read in code; INFERRED = follows from cited code; GUESS = not verified.

## 0. Process model at a glance

```
C# LocalTranslator (one per loaded model; LW:199)
  │  SemaphoreSlim _gate(1,1): one JSON-lines request in flight            LT:21, LT:70
  │  stdin/stdout JSON lines, no request id, replies matched by order      LT:75, LT:86-91
  ▼
python -u local-model/worker.py --model <dir>   (single-threaded serve loop) LT:285-300, W:441-463
  │  Translator.engine = NativeServer (preferred) or llama_cpp.Llama (fallback) W:67-86
  ▼
llama-server.exe  --parallel 4, ctx 2048 per slot, cont-batching, q8 KV,   NS:54-67
  loopback HTTP + bearer key, non-streaming /v1/chat/completions             NS:98-106, NS:166-174
  4-thread ThreadPoolExecutor in the worker feeds the 4 slots                NS:215-216
```

- llama-server is fronted only by the Python worker; C# never talks HTTP to it. MEASURED (LT:285-300 starts Python only; NS:77-82 Python starts llama-server; NS:55 binds 127.0.0.1 on a free port NS:43-47, key in env NS:69).
- Slots: 4. MEASURED (NS:30 `parallelism = 4`, NS:62 `--parallel 4`, NS:128-130 refuses another `total_slots`). The fallback runtime has 1 (W:57-59).
- Python and llama-server are killed as one tree (LT:308-311 `Kill(entireProcessTree: true)`) and the Python process joins the job object (LT:301). MEASURED.

## 1. Units of work

| Unit | In | Out | Type | Lifetime | Cite |
|---|---|---|---|---|---|
| Passage binding | `IReadOnlyList<TextRegion>` of one view, optional retained results | one `CanonicalPassageBinding` per complete passage (source blocks in `PassageOrder`, region indices, source orders, association id) | `CanonicalPassageBinding(CanonicalSourcePassage, ImmutableArray<int>, ImmutableArray<int>, string?)` | per `TranslatePassagesAsync` call | CT:69-70, CT:83-114 (MEASURED) |
| Canonical source passage | 1-16 source blocks + scope (`independent` or `joined:N`), `VerifiedTitle`, `NoSheet` | `SourceText` (blocks joined by `\n`), `SourceRevision` (SHA-256 of length-prefixed scope+blocks) | `CanonicalSourcePassage` record | immutable; key of caches | CT:11-39 (MEASURED) |
| Reuse from previous frame | binding + `retained` (previous frame's `CanonicalPassageResult`s and this page's earlier ones) | re-indexed `CanonicalPassageResult`, no worker call | `CanonicalPassages.Reuse` | per call | CT:75-81, LTC:116-126, LTS:1461 (MEASURED) |
| Batch of canonical work | up to 16 passages per chunk (`CanonicalPendingLimit / 4`) | `ImmutableArray<CanonicalTranslation>` + per-passage staged callback | `CanonicalBatch`, `CanonicalWork` (two `TaskCompletionSource`: `Staged`, `Completion`) | from submit until the worker's final reply | LTC:23, LTC:41-57, LTC:130-139, LTC:145-234 (MEASURED) |
| Worker request (canonical) | JSON line `{texts, source, target, canonical:true, cache:false, progress:true, blocks, scopes, suppressSheet}` | progress lines `{index, translation, canonical:{proof}}` then final `{translations, parallelism, canonical:[proofs], activeConfigurationIdentity}` | `TranslationReply(string[], Exception?, JsonElement[]?, string?)` | one request = one chunk | LT:86-89, W:447-458, LT:343-344 (MEASURED) |
| Worker request (plain) | `{texts, source, target, contexts[, progress]}` | final `{translations, parallelism}` (+ progress lines if asked) | `string[]` | live use is the warmup with empty `texts` only | LT:90-91, LTS:186, LW:204 (MEASURED); no other `src` caller of `TranslateAsync`/`TranslateProgressiveAsync` with text (MEASURED by grep over `src`) |
| Job | `(key, prompt, max_tokens)`; key = `(source, target, comic, suppressSheet, scope, text)` for canonical | `(key, translated)` | tuple | one per distinct key per request (duplicates collapse) | W:328-336, W:337-353 (MEASURED) |
| HTTP completion | chat prompt, `temperature 0, top_p 0.6, top_k 20, repeat_penalty 1.05, max_tokens = min(512, max(128, 3*input+32))`, optional GBNF grammar | full text, `finish_reason`, server `timings` | dict | one HTTP call; second only on `length` | W:344, NS:166-204 (MEASURED) |
| Proof / provenance | per passage: `sourceRevision, configurationIdentity, promptRevision, glossaryIdentity, finishReason, mangaMode, promptTokens, outputTokenLimit, contextTokenLimit[, timing]` | validated into `CanonicalTranslation` | `CanonicalTranslation` record | cached in C# LRU | W:378-386, LTC:277-293, CT:42-48 (MEASURED) |
| Published result | `CanonicalTranslation` + binding | `CanonicalPassageResult` | record | per page list `canonicalPassages` | LTC:132-139, CT:54-67, LTS:1381 (MEASURED) |
| Lobe split | `CanonicalPassageResult` with ≥2 blocks | same with `BlockTexts` (one Thai phrase per lobe) | `ThaiPassageDistribution.Lobes` | per arrival | TPD:124-160, LTS:1484 (MEASURED) |
| Layout distribution (consumer in render) | canonical text + block count + source lobes | ranked span sets (≤64), or a fitted plan | `ImmutableArray<CanonicalTextSpan>[]`, `CanonicalDistribution` | per render | TPD:39-120, TPD:179-214, SO:2277, SO:2576 (MEASURED) |
| Emphasis translations | one sentence with `<em>` markers, or each accent span alone | Thai text | one `TranslateCanonicalAsync` call each (`NoSheet = true`, `independent`) | after the page's translation and inpainting | LTS:76-143, LTS:1735-1737, IE:75-117 (MEASURED) |

## 2. Concurrency today

- **One request in flight per translator.** `_gate = new SemaphoreSlim(1, 1)` taken around dispatch and the whole reply read (LT:21, LT:70, LT:140). MEASURED. No code comment explains why; the comment at LT:75 says the JSON-lines protocol must stay aligned ("a canceled caller leaves its remaining replies to drain"). INFERRED: replies have no request id (LT:86-91, W:447-463), so a second request would be indistinguishable.
- **Python worker is single-threaded per request.** `for line in input_stream: ... translator.translate(request, progress)` (W:443-454). MEASURED. A request is read only after the previous reply is written (W:463).
- **Inside one request, 4-way parallel generation on the native runtime.** `ThreadPoolExecutor(max_workers=self.parallelism)` submits every job at once (NS:215-216); results are yielded in completion order by `as_completed` (NS:219-221); llama-server runs them on 4 slots with `--cont-batching` (NS:62-63). MEASURED. Comment NS:61: "Q8 KV reduces GPU allocation for the four 2048-token slots."
- **Job preparation is serial and precedes all dispatch.** `prepare_jobs()` loops over every missing key, calling `self._tokens(text)` (one `/tokenize`) and, for canonical, `engine.chat_prompt_tokens(prompt)` (`/apply-template` + `/tokenize`) per job (W:337-353, NS:137-164), before `complete_many` starts (W:356, W:398-400). MEASURED. INFERRED: 3 serial loopback HTTP calls per passage before the first generation starts; cost per call not measured (GUESS: a few ms each).
- **Fallback runtime is fully serial.** `for key, prompt, max_tokens in jobs: ... self._canonical_complete(...)` one at a time (W:415-431); `parallelism` reports 1 (W:57-59). MEASURED.
- **Chunks of one page are serialized.** `foreach (var batch in group.Chunk(CanonicalPendingLimit / 4)) await TranslateCanonicalBatchAsync(...)` (LTC:130-139) with `CanonicalPendingLimit = 64` so chunks of 16 (LTC:23). Comment LTC:128-129: "One request per group lets the worker refill its slots as passages finish, and each passage is published as it arrives instead of waiting for the slowest of its group. Groups stay well under the shared inflight limit." `EffectiveSeries` always returns null (LTC:113), so there is one group. MEASURED.
- **A chunk returns only when all its passages complete.** After the staged loop, `await Task.WhenAll(work.Select(item => item.Completion.Task))` (LTC:217); `Completion` is set only in `RunCanonicalBatchAsync` after the worker's final reply (LTC:241-258). Comment LTC:216: "The whole request must still finish and validate; a late failure ends the session as before." MEASURED.
- **Batch execution is fire-and-forget behind the caller.** `_ = RunCanonicalBatchAsync(batch, ...)` (LTC:200), using its own `CancellationTokenSource` (LTC:43), not the caller's token. MEASURED.
- **In-flight dedupe across callers.** `_canonicalPending` keyed by `CanonicalKey`; a caller that asks for a passage already pending joins it (`Waiters++`) instead of resubmitting (LTC:191-197). MEASURED. INFERRED: because of the gate (LT:70) a second caller can only join, never add parallel work, while the first request runs.
- **Locks.** `_processLock` around worker start/stop and runtime identity check (LT:278, LT:317, LTC:95); `_canonicalLock` around pending/cache dictionaries (LTC:16, LTC:157, LTC:167, LTC:223, LTC:248, LTC:264). MEASURED. `CheckCanonicalRuntime` computes `RuntimeLaunchIdentity()` under `_processLock` on every batch call (LTC:93-97, LTC:151); it stats the Python exe, worker, `native_server.py`, `llama-server.exe`, the GGUF files and every `.dll`/`.py` under `Lib/site-packages/llama_cpp` (LTC:80-91). MEASURED. Cost not measured (GUESS: tens of file stats, low ms).
- **Where callers run (live).** `TranslatePassagesAsync` is the producer inside `PumpProgressAsync` (LTS:1464-1467), which runs the consumer on `Task.Run` (LTS:60). The consumer batches arrivals at a 100 ms render cadence (LTS:1472-1477), takes `captionPreparationGate` (LTS:1478), runs `Lobes` on the thread pool (LTS:1484), hops to the UI `Dispatcher` to record passages (LTS:1489-1499), runs `PrepareCaptionStylesAsync` (LTS:1503-1508), then hops again to render (LTS:1510-1521). MEASURED.
- **Progress delivery is per passage, not per token.** Requests use `"stream": False` (NS:172); a passage is published when its whole completion returns (W:400-407 → W:387-389 → W:447-452). MEASURED. C# invokes `passageReady` as soon as that line's proof validates (LT:218-229; comment LT:223: "Each passage is shown once its own proof validates; caching still waits for the final reply"). MEASURED.

## 3. Waits that are not data dependencies (overlap candidates)

1. **Chunk N+1 waits for the slowest passage of chunk N.** LTC:130-139 awaits each chunk; LTC:217 waits for every `Completion`, which waits for the worker's final line (LTC:241-258). Chunk N+1's passages do not consume chunk N's output (no cross-passage context; see §8). INFERRED. Slots idle during each chunk's tail. Only matters above 16 new passages on one page.
2. **A newly ready passage waits for the whole in-flight request.** The gate admits one request (LT:70). In live progressive OCR, `RecognizedProgressAsync` awaits `TranslateAvailableAsync` to completion before reading the next OCR snapshot (LTS:1599-1600, LTS:1582-1583). Passages that become ready in a later snapshot are therefore not even submitted until the current request ends. INFERRED. Real dependency: only on their own OCR text.
3. **The new page waits for the stale page's request to drain.** On cancel the reply task stays in `_pendingResponse` (LT:117-120, LT:127-131 do not stop the worker); the next request first awaits it (LT:76-81). There is no cancel message in the protocol (W:441-463 reads only requests). INFERRED: a scroll or page change pays the remaining generation time of every job still in the old request (up to 16 passages on 4 slots) before its first translation starts.
4. **Serial tokenization before any generation.** W:337-356 prepares every job (3 HTTP calls each on native) before W:398 submits any. Generation of job 1 does not need job 2's token count, except as all-or-nothing admission ("no passage was dispatched", W:350). INFERRED.
5. **First canonical publish hashes the runtime assets.** `publish_key` calls `self._configuration_identity()` for each passage (W:380); the first call SHA-256s the GGUF model, `worker.py`, `native_server.py`, `python.exe` and `llama-server.exe` in 1 MiB chunks (W:190-213), memoised per worker process in `asset_hashes` (W:193-198). INFERRED: the first caption after each worker start waits for a full read of the model file on the main worker thread (the other 3 slots keep generating in executor threads, NS:215). Size and time not measured (GUESS: a multi-GB GGUF at disk speed, around a second or more). The warmup request does not compute it (plain request, W:454-458 adds identity only when `canonical`).
6. **Inpainting waits for the final translation pass.** `await TranslateAvailableAsync(regions, translations, true, token)` (LTS:1715) precedes `UnusedInpainting` and `InpaintFrameAsync` (LTS:1718-1723). `UnusedInpainting` takes `preparedCaptions` (LTS:1721), which carry caption targets. INFERRED: a partial dependency only (which regions' covers are used). M4 must settle the exact input. Comment LTS:1720: "Complete captions already use the Fast cover while optional reconstruction runs."
7. **Emphasis translations wait for inpainting and run one by one.** `MapPreparedEmphasisAsync` runs after the inpainting block (LTS:1718-1737). Each accent issues its own `TranslateCanonicalAsync` (one passage per request, so 1 of 4 slots) awaited in a `foreach` (LTS:76-91, LTS:115-133, IE:102-108). INFERRED: they need only the canonical translation and accents, not the cleaned image. They also hold the gate, so they serialize behind and in front of any other translation.
8. **The first translation waits for the warmup request.** `TranslateAvailableAsync` awaits `translatorReady` (the warmup task) once (LTS:1455-1460). This is a real dependency: the worker must be up. The warmup itself goes through the same gate (LTS:186, LT:70). MEASURED.

## 4. Shared resources

- **GPU.** llama-server offloads all layers (`--n-gpu-layers 99`, NS:56) with 4×2048-token q8 KV slots (NS:61-63). The OCR/LaMa worker is a separate process on the same GPU (assignment brief). No code in this slice arbitrates GPU use between the two processes. MEASURED absence in LT, LTC, W, NS. The fallback runtime loads `llama_cpp` with full offload when CUDA is available (W:97-104) and registers Torch's CUDA DLL folder without importing Torch (W:89-94).
- **The worker process.** One Python process per `LocalTranslator`, one request at a time (LT:21, W:443). Shared by: the page's progressive and final passes, the emphasis calls, and the warmup (LTS:1466, LTS:89, LTS:131, LTS:186). MEASURED.
- **llama-server slots.** 4 slots, used only within one request (NS:215-216). MEASURED.
- **C# canonical cache** (LTC:17-22): LRU, 128 entries and 2 MiB of accounted bytes by default (LTC:22). Stored key = `CanonicalKey` JSON + worker `configurationIdentity` (LTC:301). `CanonicalKey` holds `SourceRevision, VerifiedTitle, NoSheet`, base languages, the comic flag, model/worker/python paths, the `LOCAL_TRANSLATOR_DEVICE` env, the prompt revision, the constant `glossary = "general-terms"` and series (LTC:73-78). A hit needs `_canonicalConfiguration` set, which happens only after a batch completes since the last clear (LTC:172, LTC:179, LTC:250). Exact-title reuse scans the cache values (LTC:59-71, LTC:185-190). In-flight limits: 64 passages and 1 MiB (LTC:23, LTC:174-175, which throws when exceeded). MEASURED.
- **Python plain-text cache.** `OrderedDict`, 2048 entries, 2 MiB (W:49-52, W:267-280); canonical requests bypass it (`cache:false` required, W:316; no `_remember` for canonical, W:404-405, W:429-430). MEASURED.
- **Per-frame reuse.** The previous `TranslatedFrame.CanonicalPassages` plus this page's results are passed as `retained` (LTS:1461), and matched by `Source` equality, `AssociationId`, languages and series (CT:75-81). MEASURED.
- **`StageTrace` property.** A single mutable delegate overwritten per page (LTS:1349). It is captured per request at entry (LT:67). MEASURED. INFERRED: a request that started for page N traces under page N's `version`.
- **Worker stderr.** Read to end into one in-memory string for the process lifetime (LT:303). MEASURED.

## 5. Cancellation and staleness

- **Caller token.** It ends waits on the gate, the drain and the reply (LT:70, LT:79, LT:119). On cancel the worker is not stopped (LT:127-131); its reply keeps draining into `_pendingResponse` (LT:117-118). MEASURED.
- **No in-worker or in-server cancellation.** The protocol has no cancel message (W:441-463). `complete_many` cancels futures only on an error (NS:222-231). MEASURED. INFERRED: abandoned jobs run to completion on the GPU.
- **Batch cancellation.** `CanonicalBatch.Cancellation` is canceled only when every waiter of every item in that batch has left (LTC:226-231). It is then passed as the token to `TranslateRequestAsync` (LTC:242). MEASURED.
- **A canceled batch wipes the whole canonical cache.** The OCE surfaces in `RunCanonicalBatchAsync`'s `catch (Exception)`, which calls `InvalidateCanonicalCache()` (LTC:261-263). That clears all entries and `_canonicalConfiguration` (LTC:38-40). MEASURED. INFERRED: after a page change mid-translation, older pages' passages can only come back through per-frame `retained` reuse, not the cache. Also canceled waiters remove their own cache keys (LTC:227-229).
- **Results of a canceled batch are not cached.** `RememberCanonical` only `if (item.Waiters > 0 && !batch.Cancellation.IsCancellationRequested)` (LTC:256). MEASURED. INFERRED together with §3.3: the stale request's GPU work is both waited for and thrown away. A new page asking for the same passage waits for the retiring item (LTC:154-164), then submits it again behind the drain (LT:76-81).
- **Retiring loop.** Before admission, keys pending in a canceled batch are awaited (LTC:154-164). MEASURED.
- **Per-passage staleness in the session.** The progress callback throws on cancel (LTC:134). The consumer drops a batch if `version != _version` or the token is canceled (LTS:1491, LTS:1500, LTS:1512). Reused or duplicate passages are skipped (LTS:1485). MEASURED.
- **Runtime change.** If any runtime file's size or mtime changed, or the process exited, `CheckCanonicalRuntime` stops the worker, which clears the cache (LTC:93-97, LT:314-316). MEASURED.
- **Plain request with text invalidates the canonical cache** (LT:66). MEASURED. The live warmup sends no text, so it does not (LTS:186).

## 6. Failure modes

| Failure | Raised at | Retry / restart | Reader sees | Recorded |
|---|---|---|---|---|
| Runtime files missing | LT:283-284 `FileNotFoundException` | none | model preparation sets `status.Text = error.Message` (LW:209-215) | status text only |
| GGUF missing or ambiguous | W:61-65 `ValueError` | error reply → C# kills the worker (LT:134-139) | page fails; see the last row | `{error}` reply line (W:459-460) |
| Native server fails to start | NS:108-135 `NativeServerError`, or other | `device=auto`: sticky fallback to the one-slot runtime (`native_failed = True`, W:79-86). `cuda`: raise | slower captions; no visible notice | stderr line W:84-85, only surfaced if the worker dies (LT:270-273) |
| Native tokenization fails | NS:142-147, NS:163-164 | auto: `_fallback_from_native` then re-prepare (W:357-363) | slower captions | stderr W:360-361 |
| Native inference fails (HTTP, timeout 180 s NS:98, invalid response) | NS:200-201; NS:222-229 closes the server, cancels futures, raises `NativeServerError` | auto: the remaining jobs run on the fallback in the same request (W:408-417), and the fallback stays for the worker's life (W:71, W:182) | slower captions; `parallelism` reply becomes 1 (W:455) | stderr W:411-412; C# stores `_parallelism` (LT:193) but no `src` code reads `Parallelism` (MEASURED by grep) |
| Generation hits `max_tokens` | NS:192-196 | native: one retry with `repeat_penalty 1.3` (NS:19, NS:192-194; comment: "A greedy decode that hits the cap is almost always looping; one stricter retry ends most loops."); fallback: no retry (W:169-170) | `OutputLimitError` → reply `errorCode: output_limit` (W:461-462) → `OutputLimitException` (LT:163-165) → worker killed (LT:136) → session clears captions and blocks this source until it changes (LTS:660-675) | status text LTS:674; trace `translation-output-limit` LTS:673 |
| Empty output or invalid finish reason (canonical) | NS:197-203, W:373-374 | strict canonical re-raises `ValueError` (NS:227-228) → error reply → worker killed | the exception leaves `RunAsync` (LTS:655-660 catch only OCE and output limit), and `LocalWindow` shows the message (LW:330). The session ends | status text |
| Input over 512 tokens or prompt+output over 2048 | W:342-343, W:349-350, W:421-422 | error reply → worker killed | session ends as above | status text |
| Malformed or mismatched reply, proof or progress | LT:158-159, LT:172-179, LT:184-191, LT:212-215, LTC:244, LTC:277-293 | worker killed (LT:134-139); canonical cache cleared (LT:316, LTC:263) | session ends as above | exception message |
| Worker process exits | LT:155, LT:270-273 (first 1000 chars of stderr) | restarted lazily on the next request (LT:281) | session ends as above | message in status |
| Over the in-flight budget (more than 64 pending or 1 MiB) | LTC:174-175 | none | session ends | status text |
| Emphasis translation fails | IE / `TranslateCanonicalAsync` | swallowed | no accent colouring for that passage | `Trace.TraceWarning` (LTS:94, LTS:136) |
| Stage trace sink throws | LT:244-245 | swallowed | none | `Debug.WriteLine` |

- INFERRED from LT:134-139: every error reply, not only crashes, kills Python and llama-server. The next request then cold-starts the model (W:67-86; readiness wait up to 120 s, NS:109). Load time was not measured (GUESS: seconds).
- INFERRED from W:182 and W:67-69: once the worker falls back, it stays on one slot until C# restarts it. Nothing in C# reacts to `parallelism == 1`.
- INFERRED: a mid-request fallback mixes native and compatibility proofs. Cache entries keyed with the native `configurationIdentity` (LTC:301) never hit again, because lookups use `activeConfigurationIdentity` (LTC:250, LTC:179).

## 7. Logging and telemetry today

- **Stage events from the translator** (through `StageTrace`): `translation-request-enqueued {requestId, count, canonical}` (LT:69); `translation-request-dispatched {requestId, count, queueMilliseconds, preparationMilliseconds}` (LT:95-97); `translation-passage-received {requestId, index, sourceRevision, nativeTiming, elapsedMilliseconds, canceled}` (LT:225-228); `translation-request-complete {requestId, count, elapsedMilliseconds}` (LT:113-114); `translation-request-canceled {requestId, elapsedMilliseconds}` (LT:129-130). MEASURED.
- **Native per-job timing** inside each proof: `{queueMs, httpMs, promptMs, predictedMs, attempts}` (NS:209-214, NS:175-189). It is validated in C# (LT:248-268). Here `queueMs` is executor queueing only, and llama-server's own slot queueing is inside `httpMs` (INFERRED from NS:167-176). There is no timing on the fallback runtime (W:383). MEASURED.
- **Sink.** In live, `StageTrace = Stage` (LTS:1349) wraps each event as `pipeline-<stage>` with `{version, utc, elapsedMs (since frame start), detail}` (LTS:1339-1340). It then goes to `TraceFlicker`, which appends JSON lines to `<diagnostics>/flicker-trace-<utc>.jsonl` only when a `trace-request` or `progress-request` file exists, and stops after 512 events unless progress is requested (LTS:251-268). It is marshalled to the UI thread first (LTS:257-260). MEASURED.
- **Ids.** `requestId` is a per-translator sequence (LT:68). Page linkage comes from the `version` the session wrapper adds (LTS:1339-1340). Passages are tied by `index` within a request and by `sourceRevision`. There is no request id on the wire (LT:86-91), and the worker logs nothing with an id (W:441-463). MEASURED.
- **stderr.** Python fallback notices go to stderr (W:84, W:110, W:136, W:360, W:411). C# buffers all stderr (LT:303) and shows it only in the "worker stopped" exception (LT:272-273). llama-server stderr is kept in the last 100 lines (NS:38, NS:92-96) and reported only on a startup failure (NS:111-113). MEASURED. No log file is written by W or NS (MEASURED: no file writes except reading assets, W:195).
- **Status line.** Translation progress text comes from the session (LTS:1514, LTS:1578, LTS:1714). MEASURED.

## 8. Quality-critical ordering

Orderings that change the output:

- **A passage is translated only when complete.** All its blocks must be `TranslationReady`, with orders `0..count-1` present (CT:92-96). Otherwise the passage is skipped. A retained exact match can stand in (CT:100-107; CT:108 comment: "No parsing or guessed reconstruction of an unseen continuation."). MEASURED. The quality reason: joined balloons are one utterance translated whole (LTC:120-121, W:221-225).
- **Block order inside a passage.** Blocks are ordered by `PassageOrder` (CT:91). The worker joins `joined:N` blocks with spaces into one line (W:221-225, W:230-233). `SourceRevision` hashes them in order (CT:17-25). MEASURED. The lobe split assumes source order (TPD:124-160; TPD:186 passes `Source.Blocks` as lobe sources).
- **The lobe split needs the whole Thai text.** It uses model line breaks if they equal the lobe count (TPD:128-130). Otherwise it uses ICU word cuts, ranked by kind and by each lobe's source-letter share (TPD:39-120, TPD:154-157). MEASURED. INFERRED: per-lobe output cannot be streamed before the passage completes.
- **Worker post-edit before publication.** `normalize_emphasis` and `vocabulary.edit` run per passage in `publish_key` (W:369-372; V:65-91: term-sheet enforcement, gendered particle removal, period and spacing rules). The term sheet goes into the prompt unless `suppressSheet` is set (W:218-220, W:345). MEASURED.
- **The instance first shown is the one cached.** "Keep the instance already shown on arrival, so later reuse returns the very translation on screen." (LTC:245-247). MEASURED.
- **Deterministic sampling.** `temperature 0`, fixed `top_p`/`top_k`/`repeat_penalty` (NS:170-171, W:259-260). The retry changes `repeat_penalty` for that passage only (NS:192-194). MEASURED. GUESS: llama.cpp continuous batching over 4 slots can change floating-point results with the batch makeup, so the same passage may decode differently depending on its neighbours in the batch. Not verified in code.

Orderings that exist by habit (the output does not depend on them):

- **Order between passages.** Canonical requests forbid contexts (W:316-318: "no contextual neighbors"). Each prompt holds only its own passage (W:216-227). INFERRED: passages are independent, so any order or any parallelism gives the same text (subject to the batching GUESS above). The final result list is re-sorted into view order anyway (LTC:140-142). The Hy-MT2 context template exists only on the plain path (W:143-151), which live does not use with text (§1).
- **Chunks of 16 in sequence** (LTC:130-139), **one request at a time** (LT:70), and **tokenize-all-then-dispatch** (W:356-400). INFERRED, per §3.
- **Reused passages are published before any worker call** (LTC:116-126). MEASURED. Harmless.
- **Emphasis after inpainting** (LTS:1718-1737) and **inpainting after translation** (LTS:1715-1723). INFERRED: these order steps, not data, except the `preparedCaptions` input noted in §3.6.
- **100 ms render cadence** for arrivals (LTS:1472-1477). This is presentation pacing, not translation quality. MEASURED.

## 9. What blocks overlap here

1. One request in flight per translator (LT:21/70), a single-threaded worker loop (W:443), and replies matched by order with no id (LT:75). New passages, emphasis calls and the next page cannot use idle slots while a request runs.
2. No cancel in the protocol or the server (W:441-463, NS:222-231). A stale request must drain on the GPU before the next page's first request (LT:76-81), and its results are discarded (LTC:256).
3. A canceled batch clears the whole C# canonical cache (LTC:261-263), so overlap-then-cancel patterns lose cached work.
4. A chunk waits for its slowest passage (LTC:217), and chunks run in sequence (LTC:130-139).
5. Serial tokenization of all jobs before generation (W:337-356), and a one-time asset hash on the first canonical publish (W:190-213, W:380).
6. Progressive OCR snapshots are not consumed while a translation request runs (LTS:1599-1600, LTS:1583). This is M1 territory; it is noted because it gates when passages reach the translator.
7. Any error reply kills and cold-restarts the worker and llama-server (LT:134-139), and a native failure silently drops to one slot for the worker's life (W:182, W:455; no C# consumer of `Parallelism`).
8. The GPU is shared with the OCR/LaMa process, with no arbitration in this slice (NS:56-63). Overlapping translation with OCR or inpainting competes for the same 6 GB.
