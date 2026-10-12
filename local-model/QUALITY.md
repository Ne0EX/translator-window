# Local Japanese-to-Thai comparison

Measured on the same eight real manga text regions on a Ryzen 7 5800H,
RTX 3060 laptop (6 GiB VRAM), and approximately 14 GiB system RAM. This is a
small manual comparison, not a standardized quality score. All inference was
local; downloaded candidates were pinned and separate from the working model.

| Model | Eight-region translation time | Observed result |
| --- | --- | --- |
| M2M100 418M int8 | 0.16–0.32 s | Lost hospital-duty meaning; mistranslated names and graduation. Beam search and English pivot did not fix it. |
| MADLAD400 3B CT2 int8 | 0.50–0.63 s warm | Improved some wording, but omitted duty and invented university names. English pivot also hallucinated content. |
| Existing Qwen3 4B Instruct Q4 | 2.34 s warm | Lost duty meaning and left Japanese inside a Thai name. |
| Hy-MT2 1.8B Q8 | About 1.7 s | Preserved more of the part-time, evening, hospital, and graduation meanings. Chosen for the working app. |
| Hy-MT2 7B Q4, 20 GPU layers | 34 s | Better duty and university wording, but still added an ambiguous subject and mixed scripts in names. Too slow on this laptop. |

The selected prompt explicitly names the source and target languages and requests
natural manga translation. It contains no fixture-specific terms or translations.
Adding every page segment as context caused one response to translate the entire
context instead of its requested segment, so that approach was rejected. Generating
all eight segments as one JSON array took 10–12 seconds and was also rejected.

The selected model can still misread proper names, interpret omitted subjects
incorrectly, or lose details in short fragments. For example, the sample's
hospital-duty phrase became part-time evening work; its exact on-call nuance was
not fully preserved. A sentence with no explicit Japanese subject gained a first-
person pronoun. These are translation limitations, separate from OCR accuracy or
the native pixel checks proving the original page stays covered during scrolling.

Model sources: [Hy-MT2 official card](https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF),
[MADLAD official card](https://huggingface.co/google/madlad400-3b-mt),
[Qwen official card](https://huggingface.co/Qwen/Qwen3-4B-Instruct-2507).
Detailed local outputs remain in `artifacts/manga-test/*quality-probe.json` and
`*probe.json`. The rejected large trial weights are not part of the application.

## Manga subject and name prompt trial, 2026-09-30

The ending thought bubble is recognized with Ren marked as the recipient, but
the current translation makes Ren the actor. Local Q8 trials compared the current
prompt, generic particle/omitted-subject hints, and the official default,
personalization and background formats from the
[Hy-MT2 model card](https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF).
No replacement passed the small semantic comparison. A personalization prompt
fixed the thought's speaker, but still translated male friend as boyfriend and
Fudo as an adjective. Other prompts retained the speaker error or translated
the instructions themselves. A Japanese instruction also produced Vietnamese
despite requesting Thai; excluding Japanese lettering does not enforce Thai.
These prompt changes were rejected; the production prompt remains unchanged.

The second background-format run competed with the live app for memory and
timed out; its incomplete results are not quality evidence. Both diagnostic
processes terminated and their servers closed. The completed first trial is
retained privately in `.cache/replay/angled-recovery/subject-prompt.json`.
These results establish that generic prompt wording is insufficient; they do
not establish whole-chapter translation accuracy.

The 2026-10-02 native six-case baseline still omits Ren as a recipient and turns
childhood friend and male friend into romantic partners. Its normalized passive
confession and explicit active control preserve confession direction; the
work/hospital control retains only the meanings its coarse gate checks.
Changing manga/text wording improves one relationship but retains other errors.
Equivalent Thai instructions fix male friend and retain Ren, but damage the
passive and childhood-friend meanings. Explicit Japanese source rewrites improve
roles while adding an unsupported speaker gender; source rewriting is not a
production remedy. No replacement passed or was promoted.

Actual ordered context for the newly recognized offset thought exposes another
failure: the upper block's translation repeats meaning from the lower block.
Correct grouping therefore does not establish block-level translation fidelity.
Private inputs and outputs remain in `.cache/reading-10/semantic-baseline.json`,
`prompt-trial.json`, and `ending-processing/ending-offset-processing.json`.

Further ordered-passage trials rejected explicit delimiters, a two-string JSON
response and a Japanese-to-English-to-Thai path. Delimiters translated the
instructions. JSON responses added a block marker, repeated clauses, or consumed
384 output tokens without completing; raw output includes repeated whitespace
and, in another case, markup inside an unclosed string. An English intermediate
still omitted Ren, translated male friend as boyfriend, reversed a passive
confession, and repeated neighboring meanings. No candidate was promoted.
The ad's substring scope gate cannot establish the relationship between its
listed resources and sixth sense; manual meaning review remains required.
Private evidence: `.cache/reading-10/passage-baseline.json`,
`joint-raw-probe.json`, and `meaning-pivot.json`.

On 2026-10-08 fresh inference reproduces the same upper-block clause leakage.
An isolated fragment removes leakage but changes the recipient meaning. Official
and plain background formats translate background content. Translating the whole
unchanged ending makes Ren the actor and drops sixth sense from the ad. Delimiter
instructions in English, Thai and Japanese, including a bounded two-block grammar,
produce wrong scope, missing meaning, extra instructions, wrong-language text or
an output-limit failure. A bounded HTML trial retains block scope but still
changes Ren into a companion. These were rejected without changing production.
Completed outputs remain in `.cache/reading-10/context-format-trial.json` and
`joint-delimiter-trial.json`. Structural output validity is still insufficient
for translation acceptance.

## Q8 decoding comparison, 2026-10-08

Sixty serial requests compared ten unchanged inputs: the six semantic controls
and four connected-passage blocks. Production prompts, model and token budgets
were held fixed. Removing the Japanese-exclusion grammar changed none of the ten
outputs. Removing the repetition penalty stopped one duplicated clause but kept
the recipient/companion error and lost hospital-duty meaning.

The official sampling settings (temperature 0.7, top-p 0.6, top-k 20, repetition
penalty 1.05) were tested with seeds 11, 23 and 37. Individual facts improved
inconsistently; every seed still translated male friend as boyfriend. No setting
passed all six controls or the ending passage. All responses completed normally;
none was promoted. Raw results and manual review remain in
`.cache/reading-10/translation-next/decoding_trial.json` and `decoding-review.md`.
The next useful model comparison must establish whole-passage meaning on unchanged
sources and held-out controls before adding block-alignment machinery.

The next bounded candidate is [TranslateGemma 4B](https://huggingface.co/google/translategemma-4b-it)
with its prescribed translation template. Japanese and Thai support does not
establish Japanese-to-Thai manga accuracy. A pinned community Q4_K_M conversion
is 2.319 GiB, but the current approximately 1 GiB available host RAM and 3.1 GiB
free VRAM did not establish OCR/model co-residency at proposal time. No download
or model change was made then. Exact artifact metadata, runtime checks, primary
sources and frozen role/negation/relationship holdouts are saved in
`.cache/reading-10/translation-next/candidate-review.md` and
`candidate-holdouts.json`. Establish whole-passage meaning first, then block
scope, protected dense-page meanings, co-residency and matched warm latency.

## TranslateGemma Q4 fidelity trial, 2026-10-08

Improved memory headroom allowed a translation-only test of the pinned 4B
Q4_K_M candidate. Its 2,489,909,760-byte GGUF passed the recorded SHA256 check.
The installed b11146 chat adapter does not preserve the template's nested
language fields, so the private trial rendered the original model template and
sent its verified token sequence to the authenticated local completion endpoint.
The public template differs from the runtime template by one final newline;
separate hashes and identical rendered prompts were checked. All 35 model
layers were offloaded to CUDA, with direct reads, one 2,048-token slot, greedy
generation and no grammar. OCR remained stopped.

Six original semantic controls, two whole connected passages and eight frozen
holdouts produced 16 normal completions. Ordinary friendship, several role
contrasts and negations improved, but the direct Japanese-to-Thai route still
made Ren the actor instead of the recipient, invented a wish to tell Ren in the
connected ending, omitted sixth sense from the ad and lost the part-time detail
of hospital duty. These are meaning failures despite valid output structure.

One further Japanese-to-English-to-Thai pass used only each model-generated
English result as the second input. All 32 stages completed normally. It fixed
some direct-route errors but reversed the bare passive confession in English,
changed part-time work into volunteering, and reversed the hospitalized brother
in Thai. A childhood-friend output also contained an untranslated Cyrillic word.
Neither tested route is accepted; production remains Hy-MT2 Q8.

The book-return holdout has a plausible Japanese attachment ambiguity and is
not counted as an unequivocal recipient failure. No source or expected fact was
rewritten to rescue the trial. Raw prompts, tokens, stage outputs, logs and
independent meaning reviews are in
`.cache/reading-10/translation-next/translategemma-trial-verified/` and
`translategemma-pivot/`. This comparison establishes no block-alignment,
OCR co-residency, matched latency or live-reading acceptance.

## Q4 speed trial, 2026-09-25

The official Hy-MT2 1.8B Q4_K_M candidate used the same pinned revision, prompts,
CUDA settings, and one-region requests as Q8_0. With translation caches cleared,
the eight-region fixture took 1.22 seconds warm versus 1.65 seconds for Q8; the
29-region reader spread took 5.81 seconds versus 7.97 seconds. Model loading took
2.48 versus 4.32 seconds. These are translation-only measurements.

Q4 was rejected despite the speed gain. It lost the hospital-duty meaning,
invented a nursing role, and changed "it is not our fault that we were born from
the same mother" into "not all of us were born from the same mother." Q8 retains
the limitations above, but these additional meaning errors make Q4 a regression.
The candidate and both output sets remain in `.cache/verification/performance/`;
the application continues using Q8_0.

## Ultra-low-bit deployment review, 2026-09-25

The official 1.25-bit GGUF is not a candidate for this Windows RTX system. Its
required [STQ1_0 llama.cpp change](https://github.com/ggml-org/llama.cpp/pull/22836)
is still an open CPU change with an ARM NEON kernel; its documented inference and
benchmarks use `-ngl 0`. It provides no CUDA or Ryzen x86 kernel for the current
runtime. The 2-bit SEQ format is separate from STQ1_0. The official
[AngelSlim deployment instructions](https://huggingface.co/AngelSlim/HY-1.8B-2Bit-GGUF/blob/refs%2Fpr%2F2/README_convert_gguf.md)
require an experimental llama.cpp branch and an SME2-capable ARM device such as an
Apple M4 or vivo x300, so it also has no applicable Windows CUDA path.

The [Hy-MT2 report](https://arxiv.org/pdf/2605.22064) measures the advertised
1.25-bit speedup against a 4-bit Hy-MT1.5 model on Apple A15, not Q8 on NVIDIA.
Its quantization table also reports a larger quality decline for Hy-MT2 2-bit than
for Q4_K_M; no comparable 1.25-bit quality row is reported. Since Q4_K_M already
failed the local meaning checks, neither unsupported ultra-low-bit format warrants
a model trial on this machine.

## Q6 memory trial, 2026-09-25

Measured RAM pressure justified testing the previously deferred official Q6_K
candidate. The 1,474,785,120-byte file at the same pinned revision was verified
against SHA256
`d98fe604dec1f28f58f80d7d560f7177e584d3b8e5835862687660e5ff97cb40`.
Its token embedding is also Q6_K, reducing that host buffer from 250.72 to
193.57 MiB; the CUDA model buffer fell from 1,815.26 to 1,401.61 MiB.

A Q8/Q6 comparison used the current native runtime, four-text waves, identical
prompts, and real OCR resident. After inference, Q6 saved about 49 MiB of native
working set and 394 MiB of whole-device GPU use. Its roughly 466 MiB lower private
commit is not a physical RAM saving. Dense-page translation took 4.75/4.92 seconds
and the warm repeat 5.29/4.93 seconds. Different starting memory pressure prevents
a reliable cold-start speed claim from this pair.

Q6 failed the meaning gate before reverse-order timing runs:

- Hospital duty became generic patient treatment, losing the duty/shift meaning.
- The shared-mother sentence lost its premise or corrupted the relationship
  between birth and fault in both dense-page passes.
- Eldest brother became younger royal brother in both passes.

Names, transliteration, and prose style were not rejection criteria. Q6 corrected
one Q8 father-to-student error to father-to-child, while another maternity error
was shared by both models; those were not counted as Q6 regressions. The protected
meaning losses still rule out promotion. Production remains Q8_0. Verified weights,
full outputs, memory samples, and `semantic-review.json` remain in
`.cache/verification/native-q6/`.

## Q8 KV-cache trial, 2026-09-25

The selected Q8_0 model weights and four 2,048-token slots were unchanged. This
trial quantized only the generated key and value activation caches from F16 to
Q8_0. The pinned CUDA runtime kept Flash Attention enabled and reported the KV
allocation falling from 512 to 272 MiB. Two real-motion runs per mode measured a
repeatable 224–226 MiB reduction in the native process's dedicated GPU memory.

The isolated eight-region and 29-region comparison preserved the hospital-duty,
shared-mother and fault, and eldest-brother meanings. Differences in names and
wording were accepted. Two apparent errors in one Q8-cache pass were already
present in earlier F16 runs, while father-to-child and crown-prince wording
improved in some Q8-cache outputs; the trial therefore found no new material
meaning regression.

Latency was mixed. The isolated dense pass was neutral, while the short and warm
passes varied by several hundred milliseconds. In the less-confounded real-motion
pair, Q8 cache reduced hide and settle delays but added about 0.47 seconds to the
first cold caption. Large source stalls still occurred under severe host-memory
pressure, so this is a verified GPU-memory saving rather than proof of smooth
animation. Full evidence remains in
`.cache/verification/native-q8-kv/results-f16-q8kv.json` and
`.cache/verification/real-model-motion/kv-motion-summary.json`.

## Ordered passage context, 2026-10-02

Auto now supplies only the related visual blocks in a confirmed passage, in
reading order, with the current block identified. Each response still contains
one block's translation. Ordered context is part of both worker cache and live
reuse keys. Independent and incomplete groups receive no invented neighboring
context; oversized context fails explicitly instead of being truncated.

In the saved ad capture, both Japanese clauses are recognized separately and
exactly. The upper translation retains sixth sense and the lower translation
returns only the determination to use everything. This limited comparison does
not establish semantic accuracy elsewhere: passive confession wording, names,
relationships and the ending thought still need independent review. The broad
page-context prompt trials above remain rejected.
