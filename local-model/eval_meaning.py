"""Runs whole-passage translation candidates over frozen development passages for blind meaning review.

Input: JSON list of {"id", "blocks": [japanese, ...]}. Output: JSON lines {candidate, id, source, thai, seconds}.
Holdout passages must never be supplied; the caller filters by partition before writing the input.
"""

import argparse
import json
from pathlib import Path
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
import worker  # noqa: E402

LEGACY = worker.Translator._canonical_prompt


def official(source, target, comic, text, balloons=1, use_sheet=True):
    return (f'Translate the following text into {worker.LANGUAGES[target]}. Note that you should only output '
            f'the translated result without any additional explanation:\n\n{text}')


def terminology(source, target, comic, text, balloons=1, use_sheet=True):
    import vocabulary
    pairs = vocabulary.matches(text) if use_sheet else []
    if not pairs:
        return official(source, target, comic, text)
    reference = '\n'.join(f'{name} translates to {thai}' for name, thai in pairs)
    return (f'Reference the following translations:\n{reference}\n\nTranslate the following text into '
            f'{worker.LANGUAGES[target]}. Note that you must ONLY output the translated result without any '
            f'additional explanation:\n\n{text}')


CANDIDATES = {'baseline': staticmethod(LEGACY), 'official-template': staticmethod(official),
              'terminology': staticmethod(terminology)}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--input', required=True)
    parser.add_argument('--output', required=True)
    parser.add_argument('--model', required=True)
    parser.add_argument('--candidates', default=','.join(CANDIDATES))
    args = parser.parse_args()
    passages = json.loads(Path(args.input).read_text(encoding='utf-8'))
    translator = worker.Translator(args.model, 'auto')
    engine = translator.load()
    with open(args.output, 'w', encoding='utf-8') as out:
        for name in args.candidates.split(','):
            worker.Translator._canonical_prompt = CANDIDATES[name]
            for passage in passages:
                blocks = passage['blocks']
                text = '\n'.join(blocks)
                started = time.perf_counter()
                job = worker.Job({'text': text, 'blocks': blocks, 'source': 'ja-comic', 'target': 'th',
                                  'scope': 'independent' if len(blocks) == 1 else f'joined:{len(blocks)}'}, started)
                job.validate()
                thai, _ = translator.translate(job, engine)
                job.hang_up()
                out.write(json.dumps({'candidate': name, 'id': passage['id'], 'source': text, 'thai': thai,
                                      'seconds': round(time.perf_counter() - started, 3)}, ensure_ascii=False) + '\n')
                out.flush()
    translator.close()


if __name__ == '__main__':
    main()
