"""Compares what a replay did with baseline replays, view by view: what it read, sent, cleaned and coloured.

Usage: pipeline-equivalence.py record --out BASELINE.json RUN [RUN ...]
       pipeline-equivalence.py compare --baseline BASELINE.json [--checks E3 ...] RUN
       pipeline-equivalence.py --self-check
RUN is a replay output folder: trial-NN/<view>.json with its *.cleaning-worker.json, and session-*.jsonl.

The checks are those of docs/plans/pipeline/run-structure.md, section 5.1:
  E4  OCR output: the box, text, passage fields, keep-original and title flags of every region
  E3  prompts: how often each pass sent each (revision, noSheet); pass 0 is what was sent outside a pass. What the baseline
      waited for may be cancelled here when it was read anew after it was sent, so that no region has it at the end
  E6  cleaning: the state, missing reason and delivered patch of every region
  E8  emphasis: the coloured words of every region and their place in the Thai text
  E10 styles: what was measured of the lettering of every region
A view passes when it equals at least one baseline run. E3, E6, E8 and E10 follow from what was read, so they use only
the baseline runs with the same OCR output for that view. The Thai wording may differ from run to run: E8 then compares the
coloured words but not their place, and says so.

Exit 0: no difference. 1: a check failed. 2: something is missing, or a check had nothing to compare.
The baseline file holds hashes, numbers and region indexes, never text.
"""
import argparse
import collections
import contextlib
import hashlib
import io
import itertools
import json
import pathlib
import sys
import tempfile

CHECKS = {'E4': ('ocr', 'OCR output', 'regions'), 'E3': ('prompts', 'prompts', 'prompts sent'),
          'E6': ('cleaning', 'cleaning', 'regions with a patch'), 'E8': ('emphasis', 'emphasis', 'regions with coloured words'),
          'E10': ('styles', 'measured styles', 'regions with a style')}
NEEDS = {'prompts': 'finished trial in a session log', 'cleaning': 'cleaning reply for a delivered patch'}
OCR_FIELDS = ('bounds', 'recognizedText', 'passageId', 'passageOrder', 'passageCount', 'textCompleteness',
              'containerCompleteness', 'membershipEvidence', 'membershipConfidence', 'sourceAssociationId',
              'sourceEvidenceBounds', 'latinDisposition', 'titleUnreadable')
COVER_FIELDS = ('patchState', 'failure', 'core', 'lettering', 'cleaningMaskRef', 'cleaning')
# What says which art a patch was made for (InpaintedArt.Accept). Its place, size and pixels are the reply's `inpaint`.
PATCH_FIELDS = ('contextBounds', 'contextSha256', 'maskSha256', 'version')
# Reasons why a coloured word has no place (MapPreparedEmphasisAsync). The first set does not depend on the Thai wording.
# The second is about a second reply, the sentence with marks, and no view JSON holds the wording of that reply.
UNPLACED = {'marker-source-ambiguous', 'marker-unavailable', 'grouped-passage', 'unavailable'}
BAD_REPLY = {'marker-invalid', 'marker-changed-text', 'marker-word-boundary'}


def digests(fields):
    """A short hash per field. A field without a value is left out."""
    return {name: hashlib.sha256(json.dumps(value, sort_keys=True).encode()).hexdigest()[:16]
            for name, value in fields.items() if value is not None}


def passages(regions):
    """The region indexes of every passage, in reading order."""
    groups = collections.defaultdict(list)
    for index, region in enumerate(regions):
        groups[region['passageId'] or index].append(index)
    return [sorted(group, key=lambda index: regions[index]['passageOrder']) for group in groups.values()]


def source_revision(texts):
    """CanonicalSourcePassage.SourceRevision, to find the regions of a prompt."""
    scope = 'independent' if len(texts) == 1 else f'joined:{len(texts)}'
    parts = ''.join(f'{len(part.encode())}:{part}' for part in (scope, *texts))
    return hashlib.sha256(parts.encode()).hexdigest().upper()


def ocr(region):
    title = region['titleSubstitution'] and region['titleSubstitution']['to']
    return digests({name: region[name] for name in OCR_FIELDS} | {'title': title})


def cleaning(region, replies):
    """The cover of a region, or None when a delivered patch is in no cleaning reply."""
    left, top = region['bounds'][:2]
    patches = []
    for part in region['coverParts']:
        if part['patchState'] == 'Delivered':
            x, y, width, height = part['core']
            reply = replies.get((left + x, top + y, width, height))
            if reply is None:
                return None
            patches.append([*reply['inpaint'].values(), *(reply['cleaning'][name] for name in PATCH_FIELDS)])
    return digests({name: [part[name] for part in region['coverParts']] for name in COVER_FIELDS} | {'patch': patches or None})


def emphasis(prepared, groups):
    """Per region its coloured words and where they are in the Thai text; empty for a region without any."""
    found = {}
    for group in groups:
        for index in group:
            words = (prepared['Evidence'][index] or {}).get('Accents') or []
            mapped, spans = prepared['AccentMappings'][index] or [], prepared['Emphasis'][index] or []
            results = [item['Result'] for item in mapped]
            # The place is searched in the text of the whole passage, and for some words with their own translation.
            wording = [[prepared['Targets'][member] for member in group],
                       [item['Translation'] if item['Result'] in ('span-translation', 'unmapped')
                        else item['Result'] if item['Result'] in BAD_REPLY else None for item in mapped]]
            found[index] = digests({
                'accents': [[word['SourceText'], word['Foreground']] for word in words],
                'unplaced': [result if result in UNPLACED else None for result in results],
                'wording': wording if set(results) - UNPLACED else None,
                'place': [results, [[span['SourceText'], span['TargetStart'], len(span['TargetText']), span['Foreground']]
                                    for span in spans]]}) if words or mapped or spans else {}
    return [found[index] for index in sorted(found)]


def prompts(run):
    """Per trial and pass, how often each 'revision noSheet' was answered and how often cancelled. A trial without an end is left out.
    shortcut: a passage that the app's translation cache answers is not sent, so a view also depends on the views before
    it, log the cached passages too when E3 fails for that reason alone."""
    events = []
    for path in run.glob('session-*.jsonl'):
        for line in path.read_bytes().splitlines():
            try:
                event = json.loads(line)
            except ValueError:
                continue  # a killed program leaves half a line, and its trial has no end
            if event['ev'] in ('trial.start', 'trial.end', 'pass.start', 'llm.passages', 'llm.request-canceled'):
                events.append((path.name.split('.')[0], event['t'], event))
    canceled = {(session, event['id']) for session, _, event in events if event['ev'] == 'llm.request-canceled'}
    trials, trial, passes = {}, None, {}
    for session, _, event in sorted(events, key=lambda item: item[:2]):
        data = event.get('data') or {}
        if event['ev'] == 'trial.start':
            trial, passes = data['order'], {}
            trials.pop(trial, None)
        elif event['ev'] == 'trial.end':
            trials[trial] = passes
        else:
            counts = passes.setdefault(event.get('pass', 0), (collections.Counter(), collections.Counter()))
            counts[(session, event.get('id')) in canceled].update(
                f"{passage['revision']} {int(passage['noSheet'])}" for passage in data.get('passages', ()))
    return {trial: [passes.get(number, ({}, {})) for number in sorted({0, *passes})] for trial, passes in trials.items()}


def load(run):
    """What the checks compare, for every finished view of a replay."""
    run, views = pathlib.Path(run), {}
    sent = prompts(run)
    for path in sorted(run.glob('trial-*/*.json')):
        if path.name.endswith(('.cleaning-worker.json', '.style-support.json')):
            continue
        saved = json.loads(path.read_text('utf-8-sig'))
        if 'failureStage' in saved:
            continue  # the replay stopped inside this view
        regions, replies, revisions = saved['regions'], {}, collections.defaultdict(list)
        for reply in sorted(path.parent.glob('*.cleaning-worker.json')):  # the last reply has no number, so it comes last
            replies |= {(item['x'], item['y'], item['width'], item['height']): item
                        for item in json.loads(reply.read_text('utf-8-sig'))['regions'] if item.get('inpaint')}
        groups, covers = passages(regions), [cleaning(region, replies) for region in regions]
        counts = sent.get(int(path.parent.name.removeprefix('trial-')))
        for group in groups:
            revisions[source_revision([regions[index]['recognizedText'] for index in group])] += group
        views[f'{path.parent.name}/{path.stem}'] = {
            'ocr': [ocr(region) for region in regions],
            'prompts': counts and [answered for answered, _ in counts],
            'canceled': counts and [left for _, left in counts],
            'cleaning': None if None in covers else covers,
            'emphasis': emphasis(saved['preparedStyling']['Prepared'], groups),
            'styles': [digests(found or {}) for found in saved['preparedStyling']['Prepared']['Evidence']],
            'revisions': revisions}
    return views


def size(field, found):
    """How much there is to compare, so that an empty comparison can be seen."""
    if field == 'prompts':
        return sum(sum(sent.values()) for sent in found)
    return sum('patch' in region if field == 'cleaning' else bool(region) for region in found)


def comparable(field, view, olds):
    """What the baseline has for this view and check, or the reason why nothing can be compared."""
    if view is None:
        return [], 'this run has no finished view'
    if not olds:
        return [], 'the baseline has no finished view'
    if field != 'ocr':
        olds = [old for old in olds if old['ocr'] == view['ocr']]
        if not olds:
            return [], 'no baseline run has the same OCR output'
    if view[field] is None:
        return [], f'this run has no {NEEDS[field]}'
    olds = [old[field] for old in olds if old[field] is not None]
    return olds, None if olds else f'the baseline has no {NEEDS[field]}'


def changed(now, old):
    return ', '.join(sorted(name for name in now.keys() | old.keys() if now.get(name) != old.get(name)))


def region_differences(now, old):
    return [(f'region {index}', 'only in the baseline' if a is None else 'only in this run' if b is None else changed(a, b))
            for index, (a, b) in enumerate(itertools.zip_longest(now, old)) if a != b]


def emphasis_differences(now, olds):
    """The regions that differ, and the regions whose Thai wording is in no baseline run."""
    found, reworded = [], []
    for index, region in enumerate(now):
        before = [old[index] for old in olds]
        if region in before:
            continue
        alike = [old for old in before if all(old.get(name) == region.get(name) for name in ('accents', 'unplaced'))]
        worded = [old for old in alike if old.get('wording') == region.get('wording')]
        if alike and not worded:
            reworded.append(index)
        else:
            found.append((f'region {index}', min((changed(region, old) for old in worded or before), key=len)))
    return found, reworded


def regions_of(view, revision):
    """The regions behind a prompt. A sentence with marks, or a text that was read again later, has none."""
    regions = view['revisions'].get(revision)
    return 'region ' + ' '.join(map(str, regions)) if regions else 'no region'


def prompt_differences(view, old):
    found = []
    for number, (sent, before, left) in enumerate(itertools.zip_longest(view['prompts'], old, view['canceled'], fillvalue={})):
        for revision in sorted({key.split()[0] for key in sent.keys() | before.keys()}):
            times = [counts.get(f'{revision} {no_sheet}', 0) for counts in (sent, before, left) for no_sheet in (0, 1)]
            if times[:2] == times[2:4] or revision not in view['revisions'] and all(
                    now <= then <= now + gone for now, then, gone in zip(times[:2], times[2:4], times[4:])):
                continue
            found.append((regions_of(view, revision), 'pass {} sent {} {} times with the sheet and {} without, '
                          'baseline {} and {}, cancelled here {} and {}'.format(number, revision[:12], *times)))
    return found


def twice(sent):
    """The revisions that one pass sent more than once, whatever noSheet was."""
    times = collections.Counter()
    for key, count in sent.items():
        times[key.split()[0]] += count
    return [revision for revision, count in times.items() if count > 1]


def record(out, runs):
    """Writes the different results of every view. A run that repeats a result adds nothing to "equals at least one"."""
    results = collections.defaultdict(list)
    for number, run in enumerate(runs, 1):
        views = load(run)
        if not views:
            raise ValueError(f'run {number} has no finished view')
        for name, view in views.items():
            del view['revisions'], view['canceled']
            if view not in results[name]:
                results[name].append(view)
        print(f"run {number}: {len(views)} views, {sum(view['prompts'] is not None for view in views.values())} with a log")
    with open(out, 'x', encoding='utf-8') as file:  # never over an older baseline
        json.dump(results, file, separators=(',', ':'))
    for check, (field, title, unit) in CHECKS.items():
        held = [[old[field] for old in olds if old[field] is not None] for olds in results.values()]
        print(f'{check} {title}: in {sum(map(bool, held))} of {len(results)} views, '
              f'{sum(any(found != same[0] for found in same) for same in held)} vary between the runs '
              f'({sum(size(field, same[0]) for same in held if same)} {unit})')
    return 0


def compare(baseline, run, checks=CHECKS):
    results, now = json.loads(pathlib.Path(baseline).read_text('utf-8')), load(run)
    names = sorted(now.keys() | results.keys())
    repeated = {revision for olds in results.values() for old in olds for sent in old['prompts'] or ()
                for revision in twice(sent)}
    failed = unknown = False
    for check, (field, title, unit) in CHECKS.items():
        if check not in checks:
            continue
        equal = different = seen = 0
        lines, skipped = [], collections.defaultdict(list)
        for name in names:
            view = now.get(name)
            olds, reason = comparable(field, view, results.get(name))
            found, reworded, tolerated = [], [], []
            if olds and field == 'emphasis':
                found, reworded = emphasis_differences(view[field], olds)
            elif olds and field == 'prompts':
                found = min((prompt_differences(view, old) for old in olds), key=len)
            elif olds:
                found = min((region_differences(view[field], old) for old in olds), key=len)
            if view and field == 'prompts':
                for number, sent in enumerate(view[field] or ()):
                    for revision in twice(sent):
                        what = f'pass {number} sent {revision[:12]} more than once, '
                        if revision in repeated:
                            tolerated.append((regions_of(view, revision), what + 'as a baseline run did'))
                        else:
                            found.append((regions_of(view, revision), what + 'which no baseline run did'))
            lines += [f'{name} {where}: {what}' for where, what in found + tolerated]
            failed |= bool(found)
            if olds:
                seen += size(field, view[field]) - len(reworded)
                different += bool(found)
                equal += not found and not reworded
            if reason:
                skipped[reason].append(name)
                unknown = True
            if reworded:
                skipped['no baseline run has the same Thai wording'].append(f"{name} region {' '.join(map(str, reworded))}")
        print(f'{check} {title}: {equal + different} of {len(names)} views compared, {equal} equal, {different} different '
              f'({seen} {unit})')
        for line in lines:
            print('  ' + line)
        for reason, places in skipped.items():
            print(f"  not compared, {reason}: {', '.join(places)}")
        # Views without coloured words are equal but prove nothing, and a replay always sends prompts: when a whole run
        # has none of either, the check has seen nothing.
        unknown |= not (equal + different) or not seen and (bool(skipped) or field in ('prompts', 'emphasis'))
    return 1 if failed else 2 if unknown else 0


def self_check():
    """Made-up replays in a temporary folder: every check equal, different and not comparable."""
    def replay(folder, *, text='red door', thai='pratu si daeng', colour='#FFFF0000', start=9, result='sentence-markers',
               height=30.0, missing=None, mask='m1', png='p1', reply=True, sent=(0, 1), no_sheet=False, log=True, first_pass=1, trial=1,
               coloured=True, extra=None, canceled=False, **failure):
        texts, placed = ['old lamp', text], result == 'sentence-markers'
        flags = dict.fromkeys(OCR_FIELDS) | {'passageOrder': 0, 'passageCount': 1, 'titleSubstitution': None}
        cover = {'patchState': 'Missing' if missing else 'Delivered', 'failure': missing, 'core': [1, 2, 30, 40],
                 'lettering': [0, 0, 32, 44], 'cleaningMaskRef': 'r1', 'cleaning': None}
        view = {'regions': [flags | {'bounds': [100 * index, 10, 32, 44], 'recognizedText': words,
                                     'coverParts': [cover] if index == 0 else []} for index, words in enumerate(texts)],
                'preparedStyling': {'Prepared': {
                    'Targets': ['khom kao', thai],
                    'Evidence': [None, {'LetterHeight': height, 'Accents': [{'SourceText': 'red', 'Foreground': colour}] if coloured else []}],
                    'AccentMappings': [[], [{'SourceText': 'red', 'Translation': 'daeng' if placed else None,
                                             'Result': result}] if coloured else []],
                    'Emphasis': [None, [{'SourceText': 'red', 'TargetText': 'daeng', 'TargetStart': start,
                                         'Foreground': colour}] if coloured and placed else None]}}}
        cleaned = {'x': 1, 'y': 12, 'width': 30, 'height': 40, 'inpaint': {'x': 0, 'y': 10, 'png': png},
                   'cleaning': dict.fromkeys(PATCH_FIELDS) | {'maskSha256': mask}}
        saved = folder / f'trial-{trial:02}'
        saved.mkdir(parents=True)
        (saved / 'view-00.json').write_text(json.dumps(view | failure), 'utf-8-sig')
        if reply:
            (saved / 'view-00.cleaning-worker.json').write_text(json.dumps({'regions': [cleaned]}))
        if log:
            page = [{'revision': source_revision([texts[index]]), 'noSheet': no_sheet} for index in sent or ()]
            marked = [{'revision': 'C' * 64, 'noSheet': True}] if sent else []
            events = [{'ev': 'trial.start', 'data': {'order': trial}}, {'ev': 'pass.start', 'pass': first_pass},
                      {'ev': 'llm.passages', 'pass': first_pass, 'data': {'passages': page}},
                      {'ev': 'llm.passages', 'data': {'passages': marked}}, {'ev': 'trial.end', 'data': {'succeeded': True}}]
            if extra is not None:   # a text that no region has at the end, or the text of a region
                asked = {'revision': source_revision([texts[extra - 1]]) if extra else 'D' * 64, 'noSheet': False}
                events[2:2] = [{'ev': 'llm.passages', 'pass': first_pass, 'id': 5, 'data': {'passages': [asked]}},
                               {'ev': 'llm.request-canceled' if canceled else 'llm.request-complete', 'id': 5}]
            if log == 'cut':
                del events[-1]
            written = [json.dumps({'t': t} | event) for t, event in enumerate(events)][::-1]  # 't' gives the order
            (folder / f'session-{trial}.jsonl').write_text('\n'.join(written[:2]))
            (folder / f'session-{trial}.2.jsonl').write_text('\n'.join(written[2:]) + '\n{"t": 9, "ev": "llm.pas')

    def run(*arguments):
        with contextlib.redirect_stdout(io.StringIO()) as output:
            code = main([str(argument) for argument in arguments])
        return code, output.getvalue()

    def case(expected, *parts, base=({},), also=None, **change):
        """Compares a changed replay with baseline replays. `also` is a second view that all of them have."""
        folder = pathlib.Path(tempfile.mkdtemp(dir=temporary))
        baseline, runs = folder / 'baseline.json', [folder / f'run-{number}' for number in range(len(base) + 1)]
        for saved, options in zip(runs, (*base, change)):
            replay(saved, **options)
            if also is not None:
                replay(saved, trial=2, **also)
        recorded, summary = run('record', '--out', baseline, *runs[:-1])
        code, output = run('compare', '--baseline', baseline, runs[-1])
        assert recorded == 0 and code == expected and all(part in summary + output for part in parts), (change, code, summary, output)
        return baseline

    same, other, none = ('1 of 1 views compared, 1 equal, 0 different', '1 of 1 views compared, 0 equal, 1 different',
                         '0 of 1 views compared, 0 equal, 0 different')
    with tempfile.TemporaryDirectory() as temporary:
        # The number of a pass counts from the start of the program, so it differs between equal runs.
        baseline = case(0, f'E4 OCR output: {same} (2 regions)', f'E3 prompts: {same} (3 prompts', f'E6 cleaning: {same} (1 regions',
                        f'E8 emphasis: {same} (1 regions', f'E10 measured styles: {same} (1 regions', first_pass=7)
        assert not any(word in baseline.read_text() for word in ('lamp', 'door', 'red', 'khom', 'pratu', 'daeng', '#FF'))
        assert run('record', '--out', baseline, baseline.parent / 'run-0')[0] == 2, 'a baseline is never overwritten'
        code, output = run('compare', '--baseline', baseline, baseline.parent / 'run-1', '--checks', 'E4', 'E6')
        assert code == 0 and [line[:2] for line in output.splitlines()] == ['E4', 'E6'], output

        case(1, 'E4 OCR output: ' + other, 'trial-01/view-00 region 1: recognizedText', 'E3 prompts: ' + none, 'E6 cleaning: ' + none,
             'E8 emphasis: ' + none, 'E10 measured styles: ' + none, 'no baseline run has the same OCR output: trial-01/view-00', text='blue door')
        case(0, 'E4 OCR output: ' + same, base=({}, {'text': 'blue door'}), text='blue door')
        case(2, 'E4 OCR output: ' + none, 'this run has no finished view: trial-01/view-00', failureStage='translation')
        case(2, 'E4 OCR output: 0 of 2 views compared', 'the baseline has no finished view: trial-02/view-00', trial=2)
        case(2, 'E4 OCR output: 1 of 2 views compared, 1 equal', 'no finished view: trial-02/view-00', base=({}, {'trial': 2}))

        case(1, 'E3 prompts: ' + other, 'region 1: pass 1 sent', '0 times with the sheet and 0 without, baseline 1 and 0', sent=(0,))
        case(1, 'E3 prompts: ' + other, '0 times with the sheet and 1 without, baseline 1 and 0', no_sheet=True)
        case(1, 'E3 prompts: ' + other, 'region 1: pass 1 sent', 'more than once, which no baseline run did', sent=(0, 1, 1))
        case(1, 'E3 prompts: ' + none, 'more than once, which no baseline run did', sent=(0, 1, 1), text='blue door')
        case(0, 'E3 prompts: ' + same, 'more than once, as a baseline run did', base=({}, {'sent': (0, 1, 1)}), sent=(0, 1, 1))
        for change in {}, {'extra': 0}, {'extra': 0, 'canceled': True}:
            for before in {}, {'extra': 0}, {'extra': 0, 'canceled': True}:
                answered = [options.get('extra') == 0 and not options.get('canceled') for options in (change, before)]
                fine = answered[0] == answered[1] or answered[1] and bool(change)
                case(0 if fine else 1, 'E3 prompts: ' + (same if fine else other), base=(before,), **change)
        case(1, 'E3 prompts: ' + other, 'region 1: pass 1 sent', 'baseline 1 and 0, cancelled here 1 and 0', sent=(0,), extra=2, canceled=True)
        for log in False, 'cut':
            case(2, 'E3 prompts: ' + none, 'this run has no finished trial', 'E6 cleaning: ' + same, log=log)
        case(2, 'E3 prompts: ' + none, 'the baseline has no finished trial', base=({'log': False},))
        case(2, f'E3 prompts: {same} (0 prompts', base=({'sent': None},), sent=None)

        case(1, 'E6 cleaning: ' + other, 'region 0: failure, patch, patchState', missing='Disabled')
        case(1, 'E6 cleaning: ' + other, 'region 0: patch\n', mask='m2')
        case(1, 'E6 cleaning: ' + other, 'region 0: patch\n', png='p2')
        case(0, 'E6 cleaning: ' + same, 'E6 cleaning: in 1 of 1 views, 1 vary between the runs', base=({}, {'mask': 'm2'}), mask='m2')
        case(2, 'E6 cleaning: ' + none, 'this run has no cleaning reply', 'E8 emphasis: ' + same, reply=False)

        case(1, 'E8 emphasis: ' + other, 'region 1: accents, place', 'E10 measured styles: ' + other, 'region 1: Accents', colour='#FF0000FF')
        case(1, 'E10 measured styles: ' + other, 'region 1: LetterHeight\n', 'E8 emphasis: ' + same, height=31.5)
        case(0, 'E10 measured styles: ' + same, base=({}, {'height': None}), height=None)
        case(1, 'E8 emphasis: ' + other, 'region 1: place\n', start=0)
        case(1, 'E8 emphasis: ' + other, 'region 1: place, unplaced', result='marker-unavailable', thai='pratu daeng')
        for change in {'thai': 'pratu daeng', 'start': 6}, {'result': 'marker-changed-text'}:
            case(2, 'E8 emphasis: ' + none, 'the same Thai wording: trial-01/view-00 region 1', **change)
            case(0, 'E8 emphasis: ' + same, base=({}, change), **change)
        case(2, 'E8 emphasis: 1 of 2 views compared, 1 equal, 0 different (0 regions', also={'coloured': False}, thai='pratu daeng')
        case(2, f'E8 emphasis: {same} (0 regions', base=({'coloured': False},), coloured=False)
        case(0, 'E8 emphasis: 1 of 2 views compared, 1 equal, 0 different (1 regions', also={}, thai='pratu daeng')
    print('pipeline-equivalence self-check passed')


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--self-check', action='store_true')
    modes = parser.add_subparsers(dest='mode')
    recording = modes.add_parser('record')
    recording.add_argument('--out', required=True)
    recording.add_argument('runs', nargs='+', metavar='RUN')
    comparing = modes.add_parser('compare')
    comparing.add_argument('--baseline', required=True)
    comparing.add_argument('--checks', nargs='+', choices=CHECKS, default=CHECKS, help='all of them when left out')
    comparing.add_argument('run', metavar='RUN')
    args = parser.parse_args(arguments)
    if args.self_check:
        self_check()
        return 0
    try:
        if args.mode == 'record':
            return record(args.out, args.runs)
        if args.mode == 'compare':
            return compare(args.baseline, args.run, args.checks)
    except (OSError, ValueError, LookupError, TypeError) as error:  # a file that is missing, cut or of another format
        print(f'could not {args.mode}, {type(error).__name__}: {error}')
        return 2
    parser.error('a mode or --self-check is required')


if __name__ == '__main__':
    sys.exit(main())
