"""Fold the event log of a replay or a live session into one table: how each pass spent its time.

Usage: pipeline-timeline.py RUN [RUN ...] [--against RUN [RUN ...]] [--json FILE]
       pipeline-timeline.py --order RUN [RUN ...]
       pipeline-timeline.py --self-check

RUN is a folder that holds session-*.jsonl, or one such file. Every part of that session is read.
One RUN prints each pass. Several RUNs, or --against, print per metric the median over all passes of all runs and the
range of the runs' own medians. "worse" is the rule of docs/plans/pipeline/run-structure.md, section 5.2: the median is
above the other side's median by more than the spread of that side's run medians. A metric that is missing in a larger
share of the passes on one side gets no verdict, because its median then covers other pages. The time on the UI thread is
compared by "UI busy", which every build writes.

--order prints no table. It names each place where a pass broke the order of section 3 of the plan (Q1 to Q5, as far as events
tell) and each pass or request without one start and one end. Exit 1 if there is one.

Milestones are ms after pass.start and mean the same as in section 2.2 of the plan. Its "cleaning step" is the event
pass.inpainting-gate, about 30 ms before the request itself. The first pass of a reading session is cold: it stays out of
the median, and a comparison gives the cold passes their own table. What follows a page turn is told per moment of the turn.
The slot numbers cover the first generation of each passage that passage.read or passage.offered lists. An accent span is
translated after the page: it counts under "other generations".
A translation request holds one passage, and up to 16 in a log from before worker protocol 2. Only "requests cancelled" shows it.
Prints counts, times, ids, event and file names only.
"""
import argparse
import collections
import contextlib
import io
import itertools
import json
import math
import statistics
import subprocess
import sys
import tempfile
from datetime import datetime, timezone
from pathlib import Path

SLOTS = 4
COLUMNS = 14  # shortcut: later passes do not fit one table line, read them from --json
READER_STAGES = ('detect-load', 'detect-model', 'detect-post', 'read-crop', 'read-model', 'read-ownership')
# Higher is better, or neither is. A difference in these is printed without a verdict.
NO_VERDICT = {'reader: model share %', 'passages generated', 'other generations', 'generation window', 'slot occupancy %',
              'renders', 'lowest free GPU MB', 'requests cancelled'}
LOOKS = ('progress', 'final', 'recovery')  # the region lists that follow a reading; rebuilt art changes no text


def data(event):
    return event.get('data') or {}


def utc_ms(text):
    return datetime.fromisoformat(text).timestamp() * 1000


def lost(events):
    """How many events are gone. Every written one has the next number, dropped ones have none."""
    return max(0, max((event['seq'] for event in events), default=0) - len(events))


def load(path):
    """Session name, folder, number of files, events ordered by t, and what the reader must know about them."""
    path, notes = Path(path), []
    if path.is_dir():
        names = sorted({file.name.split('.')[0] for file in path.glob('session-*.jsonl')})
        if not names:
            raise SystemExit(f'{path}: no session-*.jsonl in this folder')
        folder, name = path, names[-1]  # a name starts with the time its log was opened
        if len(names) > 1:
            notes.append(f'the folder holds {len(names)} sessions, only the newest is read')
    elif path.is_file():
        folder, name = path.parent, path.name.split('.')[0]
    else:
        raise SystemExit(f'{path}: not found')
    events, unreadable = [], 0
    files = list(folder.glob(name + '.*jsonl'))  # name.jsonl, name.2.jsonl, ...
    for file in files:
        for line in file.read_bytes().splitlines():
            try:
                events.append(json.loads(line))
            except ValueError:
                unreadable += 1
    if unreadable:
        notes.append(f'{unreadable} cut or unreadable line(s) left out')
    if lost(events):
        notes.append(f'{lost(events)} event(s) are missing from the files of this session, the numbers may be incomplete')
    events.sort(key=lambda event: (event['t'], event['seq']))
    return name, folder, len(files), events, notes


def replay_renders(folder, notes):
    """The harness notes its final render only in report.json, by the wall clock."""
    report = folder / 'report.json'
    if not report.is_file():
        return []
    try:
        return [utc_ms(event['observedUtc']) for event in json.loads(report.read_text(encoding='utf-8-sig'))['events']
                if event['stage'] == 'render-final']
    except (ValueError, KeyError, TypeError):
        notes.append('report.json beside the log cannot be read, so a replay has no final render here')
        return []


def slots(calls, ready, every_call, beside=SLOTS, reading=0):
    """The span from the first generation to the last, and the time in it when a slot was free while a passage waited.
    While the page is still being read, until `reading`, only `beside` slots may be used."""
    begin, end = min(call[0] for call in calls.values()), max(call[1] for call in calls.values())
    waits = [(ready[passage], started) for passage, (started, _) in calls.items()]
    running = [call for call in every_call if call[0] < end and call[1] > begin]
    edges = sorted({min(max(moment, begin), end) for span in running + waits + [(reading, reading)] for moment in span})
    free = sum(b - a for a, b in itertools.pairwise(edges)
               if sum(started <= a and b <= ended for started, ended in running) < (beside if a < reading else SLOTS)
               and any(since <= a and b <= started for since, started in waits))
    return end - begin, free


def fold(start, events, every_call, final, turn):
    """The metrics of one pass, and its requests that the app or the worker does not show: [worker, id, the absent sides].
    `events` are the pass's own. `every_call` holds the generations of all passes, because they share the slots. `turn` is
    the event of a replay that left another page for this one."""
    t0, by = start['t'], collections.defaultdict(list)
    for event in events:
        by[event['ev']].append(event)
    first = lambda found: found[0]['t'] - t0 if found else None
    last = lambda found: found[-1]['t'] - t0 if found else None
    total = lambda found: sum(event['ms'] for event in found) if found else None
    share = lambda part, whole: 100 * part / whole if part is not None and whole else None

    ready = {}
    for name in ('passage.offered', 'passage.read'):  # a read replaces the offer of the same passage
        listed = {}
        for event in by[name]:
            for revision in data(event).get('passages', ()):
                listed.setdefault(revision, event['t'])
        ready |= listed
    asked = {event['id']: [passage['revision'] for passage in data(event).get('passages', ()) if not passage.get('accent')]
             for event in by['llm.passages']}
    page_requests = lambda name: [event for event in by[name] if data(event).get('count')
                                  and (event['id'] not in asked or any(revision in ready for revision in asked[event['id']]))]
    calls = {}
    for event in by['worker.generate']:
        if event.get('passage') in ready:
            calls.setdefault(event['passage'], (event['t'] - event['ms'], event['t']))
    beside = data(start).get('llmJobsWhileOcrActive', SLOTS)
    window, free = slots(calls, ready, every_call, beside, max((event['t'] for event in by['passage.offered']), default=0)) if calls else (None, None)

    # Both workers count their requests from 1, so an id is unique only together with src.
    reader = by['ocr.dispatched'][0]['id'] if by['ocr.dispatched'] else None
    spent = {stage: total([event for event in by['worker.' + stage] if event['src'] == 'ocr' and event.get('id') == reader])
             for stage in (*READER_STAGES, 'request-end')}
    own_time = spent.pop('request-end')
    known = [ms for ms in spent.values() if ms is not None]
    model = [spent[stage] for stage in ('detect-model', 'read-model') if spent[stage] is not None]

    captions = [event for event in by['session.render-progressive'] if data(event).get('newCaptions')]
    # A turn inside detection costs something else than one inside recognition, so one median over both would be neither.
    turned = {f'turn at {data(turn)["afterMs"]} ms: {name}': None if moment is None else t0 + moment - turn['t'] for name, moment in (
        ('pass start', 0), ('OCR request', first(by['ocr.dispatched'])), ('first caption', first(captions)))} if turn else {}
    read, gate = first(by['pass.ocr-end']), first(by['pass.inpainting-gate'])
    ui = data(by['ui.busy'][-1]) if by['ui.busy'] else {}
    samples = [data(event) for event in by['app.resources']]
    gpu, gpu_free = ([sample[name] for sample in samples if sample.get(name) is not None] for name in ('gpuMb', 'gpuFreeMb'))
    memory = [sample['appMb'] + sum(worker['mb'] or 0 for worker in sample['workers'])
              for sample in samples if sample.get('appMb') is not None]
    cancelled = ({('llm', event['id']) for event in by['llm.request-canceled']}
                 | {(event['src'], event.get('id', 0)) for event in by['worker.request-end'] if data(event).get('canceled')})
    sides = {'app dispatch': {('llm' if event['ev'].startswith('llm.') else 'ocr', event['id'])
                              for event in events if event['ev'].endswith('dispatched')},
             'worker start': {(event['src'], event.get('id', 0)) for event in by['worker.request-start']},
             'worker end': {(event['src'], event.get('id', 0)) for event in by['worker.request-end']}}
    missing = []
    for request in sorted(set().union(*sides.values())):
        absent = [side for side, seen in sides.items() if request not in seen]
        if absent:
            missing.append([*request, absent])
    return {
        'OCR request sent': first(by['ocr.dispatched']),
        'regions detected': first(by['ocr.detected']),
        'first text batch read': first(by['ocr.recognized']),
        'first translation request sent': first(page_requests('llm.request-dispatched')),
        'first caption shown': first(captions),
        'OCR finished': read,
        'last page translation finished': last(page_requests('llm.request-complete')),
        'last new caption shown': last(captions),
        'cleaning request sent': first(by['inpaint.inpaint-start']),
        'cleaning reply received': first(by['inpaint.inpaint-end']),
        'scan result ready': first(by['pass.frame-ready']),
        'final render done': None if final is None else final - t0,
        'pass ended': first(by['pass.end']),
        'OCR finished to cleaning step': None if read is None or gate is None else gate - read,
        **turned,
        'reader: whole request': own_time,
        **{'reader: ' + stage: ms for stage, ms in spent.items()},
        'reader: rest': own_time - sum(known) if own_time is not None and known else None,
        'reader: model share %': share(sum(model) if model else None, own_time),
        'passages generated': len(calls),
        'other generations': len(by['worker.generate']) - len(calls),
        'generation window': window,
        'slot occupancy %': share(sum(ended - started for started, ended in calls.values()), window and SLOTS * window),
        'free slot, passage waiting': free,
        'free slot, passage waiting %': share(free, window),
        'UI busy': ui.get('busyMs'),
        'UI blocks': ui.get('blockMs'),
        'UI longest': ui.get('longestMs'),
        'renders': len(by['pass.render']),
        'render time': total(by['pass.render']),
        'peak GPU MB': max(gpu, default=None),
        'lowest free GPU MB': min(gpu_free, default=None),
        'peak app + workers MB': max(memory, default=None),
        'faults': len(by['fault']),
        'requests cancelled': len(cancelled),
        'requests missing a side': len(missing),
    }, missing


def log_cost(events, passes):
    """The log's own time, as a share of the time of the passes it covers."""
    costs = [event for event in events if event['ev'] == 'log.cost']
    if not costs:
        return {'ms': None, 'percent': None, 'dropped': None}
    before, after = (data(event)['writerMs'] + data(event)['producerMs'] for event in (costs[0], costs[-1]))
    since = costs[0]['t']
    if any(event['ev'] == 'log.open' for event in events):  # the counters start at 0 with the log
        before = since = 0
    wall = sum(item['metrics']['pass ended'] for item in passes if item['outcome'] != 'no end' and item['start'] >= since)
    return {'ms': after - before, 'percent': 100 * (after - before) / wall if wall else None, 'dropped': data(costs[-1])['dropped']}


def read_run(path):
    name, folder, files, events, notes = load(path)
    events = [event for event in events if event.get('gen', 0) >= 0]  # the made-up page before the first real one has gen -1
    starts = [event for event in events if event['ev'] == 'pass.start']
    if not starts:
        raise SystemExit('; '.join([f'{name}: {len(events)} events and no pass.start, nothing to show '
                                    '(no page was read while this log was open)', *notes]))
    own = collections.defaultdict(list)
    for event in events:
        own[event.get('gen'), event.get('pass')].append(event)
    every_call = [(event['t'] - event['ms'], event['t']) for event in events if event['ev'] == 'worker.generate']
    shown = [event['t'] for event in events if event['ev'] == 'session.render-complete']
    replayed = replay_renders(folder, notes)
    passes, sessions, trial, failed, turn = [], set(), {}, [], None
    for event in events:
        if event['ev'] == 'trial.start':
            trial, turn = data(event), None
        elif event['ev'] == 'trial.turn':
            turn = event
        elif event['ev'] == 'trial.end':
            if data(event).get('succeeded') is False:
                failed.append(str(trial.get('order', 'unknown')))
            trial = {}
        elif event['ev'] == 'pass.start':
            mine = own[event['gen'], event['pass']]
            end = next((item for item in mine if item['ev'] == 'pass.end'), None)
            following = starts[len(passes) + 1]['t'] if len(passes) + 1 < len(starts) else math.inf
            # The final render comes after the pass, from the capture loop or from the harness.
            finals = shown + [event['t'] + moment - utc_ms(event['utc']) for moment in replayed]
            final = min((t for t in finals if (end or event)['t'] <= t < following), default=None)
            metrics, missing = fold(event, mine, every_call, final, turn)
            turn = None
            passes.append({'pass': event['pass'], 'gen': event['gen'], 'start': event['t'], 'cold': event['session'] not in sessions,
                           'outcome': data(end).get('outcome') if end else 'no end', 'trial': trial.get('order'),
                           'trialClass': trial.get('trialClass'), 'metrics': metrics, 'missing': missing})
            sessions.add(event['session'])
    numbers = lambda keep: [item['pass'] for item in passes if keep(item)]
    begun = {start['pass'] for start in starts}
    if failed:
        notes.append('did not succeed: trial ' + ', '.join(failed))
    for text, found in (
            ('no pass.end, so the log stops there or the pass still runs: pass', numbers(lambda item: item['outcome'] == 'no end')),
            ('no pass.start in this log, left out: pass', {number for _, number in own if number} - begun),
            ('cold but not ready, so the next pass may be cold too: pass', numbers(lambda item: item['cold'] and item['outcome'] != 'ready')),
            ('a page shown again, not kept apart: pass', numbers(lambda item: item['trialClass'] == 'cached-revisit')),
            ('a scan of a page already read, not kept apart: pass', [start['pass'] for start in starts if data(start).get('rescan')])):
        if found:
            notes.append(f'{text} {ranges(found)}')
    faults = [event.get('pass') for event in events if event['ev'] == 'fault']
    if faults:  # a median hides them
        inside = [number for number in faults if number in begun]
        notes.append(f'{len(faults)} fault(s), {len(faults) - len(inside)} outside the passes'
                     + (f', the others in pass {ranges(set(inside))}' if inside else ''))
    gaps = collections.defaultdict(list)
    for item in passes:
        for worker, request, absent in item['missing']:
            gaps[worker, ' or '.join(absent)].append((request, item['pass']))
    for (worker, absent), found in gaps.items():
        requests, where = map(set, zip(*found))
        notes.append(f'no {absent}: {worker} request {ranges(requests)} of pass {ranges(where)}')
    run = {'name': '/'.join(Path(path).resolve().parts[-2:]), 'session': name, 'files': files, 'events': len(events),
           'notes': notes, 'logCost': log_cost(events, passes), 'passes': passes}
    run['summary'] = {metric: spread(values(run, metric, cold=False)) for metric in named(item['metrics'] for item in passes)}
    return run


def named(tables):
    """Every metric of the tables once, in their order. Only a pass after a page turn has the turn metrics."""
    return list(dict.fromkeys(itertools.chain(*tables)))


def values(run, metric, cold):
    found = [item['metrics'].get(metric) for item in run['passes'] if item['outcome'] == 'ready' and item['cold'] == cold]
    return [value for value in found if value is not None]


def spread(numbers):
    return {'median': statistics.median(numbers), 'low': min(numbers), 'high': max(numbers), 'n': len(numbers)} if numbers else None


def compare(runs, against, cold):
    """Per metric and side: the median over all passes of all runs, with the range of the runs' own medians."""
    def side(group, metric):
        found = [numbers for numbers in (values(run, metric, cold) for run in group) if numbers]
        medians = [statistics.median(numbers) for numbers in found]
        return {**spread(list(itertools.chain(*found))), 'low': min(medians), 'high': max(medians)} if found else None
    all_ours, all_theirs = (sum(item['outcome'] == 'ready' and item['cold'] == cold for run in group for item in run['passes'])
                            for group in (runs, against))
    table = {}
    for metric in named(run['summary'] for run in (*runs, *against)):
        ours, theirs = side(runs, metric), side(against, metric)
        row = table[metric] = {'runs': ours, 'against': theirs, 'changePercent': None, 'worse': None, 'missing': None}
        n, other = (found['n'] if found else 0 for found in (ours, theirs))
        if n * all_theirs != other * all_ours:
            row['missing'] = [all_ours - n, all_ours, all_theirs - other, all_theirs]
        elif ours and theirs:
            if theirs['median']:
                row['changePercent'] = 100 * (ours['median'] - theirs['median']) / theirs['median']
            if metric not in NO_VERDICT:
                row['worse'] = ours['median'] - theirs['median'] > theirs['high'] - theirs['low']
    return table


def show(value):
    """A whole number, or one decimal below 100."""
    if value is None:
        return '-'
    return f'{value:.0f}' if abs(value) >= 100 else f'{round(value, 1) + 0:.1f}'.removesuffix('.0')


def show_spread(found):
    return f'{show(found["median"]):>8}{show(found["low"]) + ".." + show(found["high"]):>16}' if found else f'{"-":>8}{"-":>16}'


def ranges(numbers):
    """[1, 2, 3, 5] as '1-3, 5'."""
    groups = [[number for _, number in group]
              for _, group in itertools.groupby(enumerate(sorted(numbers)), lambda item: item[1] - item[0])]
    return ', '.join(str(group[0]) if len(group) == 1 else f'{group[0]}-{group[-1]}' for group in groups)


def by_label(passes, key):
    found = collections.defaultdict(list)
    for item in passes:
        found[item[key] or 'none'].append(item['pass'])
    return '; '.join(f'{label} {ranges(numbers)}' for label, numbers in found.items())


def print_head(run):
    cost = run['logCost']
    print(f'{run["name"]}: {run["session"]}, {run["files"]} file(s), {run["events"]} events, {len(run["passes"])} pass(es)')
    print('  outcome: ' + by_label(run['passes'], 'outcome') + ' (* cold and ! not ready stay outside the median)')
    if any(item['trialClass'] for item in run['passes']):
        print('  trial class: ' + by_label(run['passes'], 'trialClass'))
    percent = '-' if cost['percent'] is None else f'{cost["percent"]:.2f}'
    print(f'  log: writer and producers took {show(cost["ms"])} ms, {percent}% of the pass time; {show(cost["dropped"])} event(s) dropped')


def print_notes(run):
    for note in run['notes']:
        print('  note: ' + note)


def print_run(run):
    print_head(run)
    shown = run['passes'][:COLUMNS]
    marks = [f'{item["pass"]}{"*" if item["cold"] else ""}{"" if item["outcome"] == "ready" else "!"}' for item in shown]
    print(f'{"ms (milestones: from pass.start)":32}{"median":>8}{"range":>16}' + ''.join(f'{mark:>8}' for mark in marks))
    for metric, found in run['summary'].items():
        print(f'{metric:32}{show_spread(found)}' + ''.join(f'{show(item["metrics"].get(metric)):>8}' for item in shown))
    if len(run['passes']) > COLUMNS:
        print(f'  note: the columns stop at pass {shown[-1]["pass"]}, the median covers all passes, --json holds them all')
    print_notes(run)


def print_comparison(title, table, against):
    print(f'\n{title:32}{"median":>8}{"run medians":>16}{"n":>5}'
          + (f'{"against":>10}{"run medians":>16}{"n":>5}{"change":>9}' if against else ''))
    for metric, row in table.items():
        line = f'{metric:32}{show_spread(row["runs"])}{row["runs"]["n"] if row["runs"] else 0:>5}'
        if against:
            change = '-' if row['changePercent'] is None else f'{row["changePercent"]:+.1f}%'
            line += f'  {show_spread(row["against"])}{row["against"]["n"] if row["against"] else 0:>5}{change:>9}'
            line += '  worse' if row['worse'] else ''
            line += '  missing in {} of {} and {} of {} passes'.format(*row['missing']) if row['missing'] else ''
        print(line)


def print_order(path):
    """True when something is out of order."""
    name, _, _, events, notes = load(path)
    print_notes({'notes': notes})
    found, passes, requests = disorder(events)
    for moment, text in found:
        print(f'  {moment:.1f} ms: {text}')
    print(f'{name}: {passes} pass(es), {requests} request(s), {len(found) or "nothing"} out of order')
    return bool(found) or not passes


def misplaced(mine):
    """Where one pass breaks the order of the plan's Q1 to Q5: the moment and what is wrong. `mine` are its events in order.
    A step that never came is only missed when the pass ended ready."""
    reads = {}  # since when the reader had all of a passage
    for at, event in enumerate(mine):
        if event['ev'] == 'passage.read':
            for passage in data(event)['passages']:
                reads.setdefault(passage, at)
    offered, early, retry = set(), set(), None  # early: sent since the final list. retry: those of them at the time of a second reading
    stage, begun, seen = 0, None, None  # how far the look at the page is, when it began, and when the last whole one began
    last, made, fresh = None, False, False  # made: there are passages that no reading lists, a joined title or a second reading
    for at, event in enumerate(mine):
        name, body, wrong = event['ev'], data(event), []
        if name == 'pass.style-evidence-start':
            stage, begun = 1, at
        elif (name, stage) in (('pass.style-evidence-end', 1), ('pass.preparation-end', 2)):
            stage += 1
        elif name == 'pass.regions':
            reason, count, held = body['reason'], body['regions'], body['held']
            joined = body['rev'] > (last['rev'] if last else 0) + 1  # the parts of a title: a second new number in one step
            made = made or joined or reason == 'recovery'
            if reason in LOOKS:
                if stage != 3:
                    wrong.append('Q2: a region list is made before the styles and then the captions of the page are measured')
                stage, seen = 0, begun if stage == 3 else at
            if last and count != last['regions']:
                if held:
                    wrong.append(f'Q4: {held} passage(s) are kept, though the list went from {last["regions"]} to {count} regions')
            elif last and held < last['held'] and not joined and reason != 'recovery':
                wrong.append(f'Q4: {last["held"] - held} passage(s) are dropped, though the list still has {count} regions')
            last = body
            if reason == 'final':
                early = set()
            elif reason == 'recovery':
                retry = early
        elif name == 'passage.offered':
            passages = set(body['passages'])
            when = [reads.get(passage, -1 if made else at + 1) for passage in passages - offered]
            if any(read > at for read in when):
                wrong.append('Q1: a passage is offered before the reader has all of it')
            elif seen is None or any(read > seen for read in when):
                wrong.append('Q2: a passage is offered before the page it was read with is styled')
            if retry is not None and retry - passages:
                wrong.append(f'Q3: {len(retry - passages)} passage(s) were sent before their lettering was read again')
            offered, retry = offered | passages, None
        elif name == 'llm.passages':
            sent = {passage['revision'] for passage in body['passages'] if not passage.get('accent')}
            if sent - offered:
                wrong.append(f'Q1: request {event["id"]} sends {len(sent - offered)} passage(s) that were not offered')
            early |= sent
        elif name == 'pass.passage-batch':
            fresh = True
        elif name == 'session.render-progressive' and body.get('newCaptions'):
            if not fresh:
                wrong.append(f'Q5: {len(body["newCaptions"])} new caption(s) are drawn, though no passage has come since the last draw')
            fresh = False
        elif name == 'pass.end' and body['outcome'] == 'ready' and retry is not None:
            wrong.append('Q3: what lettering recovery changed is never offered again')
        yield from ((event['t'], text) for text in wrong)


def disorder(events):
    """What is out of order in a log, and which pass or request does not have one start and one end: (moment, text).
    May be missing: the end of the last pass, if the log stops; all later steps and the ends of its requests, if a pass was
    canceled, dropped or failed; the answer to a canceled request. What is there must be in order."""
    found, passes, requests = [], collections.defaultdict(list), collections.defaultdict(list)
    if lost(events):
        found.append((0, f'{lost(events)} event(s) are missing, so the rest proves nothing'))
    for event in events:
        name = event['ev']
        if event.get('pass'):
            passes[event['session'], event['pass']].append(event)
        # A worker that was lost gets its open requests again under the same id. A failed translation ends with its fault.
        step = ('start' if name.endswith('enqueued') else 'stop' if name.endswith(('.cancel', '-canceled')) else
                'end' if name.endswith(('.final', '-complete')) or name == 'fault' and data(event).get('class') == 'item' else None)
        if step and event['src'] == 'app' and 'id' in event:
            requests[event['session'], 'llm' if name.startswith('llm.') or name == 'fault' else 'ocr', event['id']].append((step, event))
    ready = {}
    for (session, number), mine in passes.items():
        starts, ends = ([event for event in mine if event['ev'] == name] for name in ('pass.start', 'pass.end'))
        if len(starts) != 1 or len(ends) != 1 and (ends or (session, number) != max(passes)):
            found.append((mine[0]['t'], f'pass {number}: {len(starts)} start(s) and {len(ends)} end(s)'))
        if ends and data(ends[0])['outcome'] == 'ready':
            ready[session, number] = ends[0]['t']
        found += [(t, f'pass {number}: {text}') for t, text in misplaced(mine)]
    for (session, worker, number), steps in requests.items():
        names, first = [step for step, _ in steps], steps[0][1]
        owner = first.get('pass')
        # What a session asks for outside its passes, such as a warm-up, has ended before a page can be ready.
        settled = (session, owner) in ready if owner else any(end > first['t'] for (other, _), end in ready.items() if other == session)
        if names.count('start') != 1 or names[0] != 'start' or names.count('end') > 1 or settled and not {'stop', 'end'} & set(names):
            found.append((first['t'], f'{worker} request {number}: {", ".join(names)}, but it needs one start and then one end'))
    return sorted(found), len(passes), len(requests)


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('runs', nargs='*', metavar='RUN')
    parser.add_argument('--against', nargs='+', default=[], metavar='RUN')
    parser.add_argument('--json', metavar='FILE')
    parser.add_argument('--order', action='store_true')
    parser.add_argument('--self-check', action='store_true')
    options = parser.parse_args(arguments)
    if options.self_check:
        return self_check()
    if not options.runs:
        parser.error('name at least one RUN')
    if options.order:
        return any([print_order(path) for path in options.runs])
    runs, against = [read_run(path) for path in options.runs], [read_run(path) for path in options.against]
    comparison = {}
    if len(runs) == 1 and not against:
        print_run(runs[0])
    else:
        for side, group in (('', runs), ('against: ', against)):
            for run in group:
                print(side, end='')
                print_head(run)
                print_notes(run)
        if 1 in (len(runs), len(against)):
            print('note: one run is only a ballpark, and on the other side it has no spread: every higher median reads "worse"')
        for title, cold in (('ready passes, cold ones left out', False), ('cold passes', True)):
            comparison[title] = compare(runs, against, cold)
            if any(row['runs'] or row['against'] for row in comparison[title].values()):
                print_comparison(title, comparison[title], against)
    if options.json:
        Path(options.json).write_text(json.dumps({'runs': runs, 'against': against, 'comparison': comparison}, indent=1), encoding='utf-8')


def self_check():
    """Five passes with answers worked out by hand: 1 is cold, 2 is complete, 3 is cancelled, 4 is short, 5 follows a new Start."""
    # b waits from 2100 to 2600, and a runs from 2000 to 2400. One slot may be used until 2500.
    spans = {'a': (2000, 2400), 'b': (2600, 3000)}
    assert slots(spans, {'a': 1900, 'b': 2100}, list(spans.values())) == (1000, 500)
    assert slots(spans, {'a': 1900, 'b': 2100}, list(spans.values()), 1, 2500) == (1000, 200)

    log = []
    clock = lambda t: datetime.fromtimestamp(t / 1000, timezone.utc).isoformat()

    def writer(number, t0, session=1):
        return lambda t, ev, src='app', gen=number + 10, **fields: log.append({
            't': t0 + t, 'utc': clock(t0 + t), 'seq': len(log) + 1, 'src': src, 'ev': ev,
            'session': session, 'gen': gen, 'pass': number, **fields})

    def worked(write, src, request, begin, end, **outcome):
        write(begin, 'worker.request-start', src, id=request)
        write(end, 'worker.request-end', src, id=request, ms=end - begin, data={'ok': not outcome, **outcome})

    def asked(write, request, sent, complete, count, *listed, accent=False):
        write(sent, 'llm.request-dispatched', id=request, data={'count': count})
        if listed:
            write(sent, 'llm.passages', id=request, data={'passages': [{'revision': passage, 'accent': accent} for passage in listed]})
        worked(write, 'llm', request, sent + 5, complete - 5)
        write(complete, 'llm.request-complete', id=request, data={'count': count})

    def ended(write, t, outcome, writer_ms, producer_ms):
        write(t, 'pass.end', ms=t, data={'outcome': outcome})
        write(t + 1, 'log.cost', data={'writerMs': writer_ms, 'producerMs': producer_ms, 'dropped': writer_ms // 10})

    outside, cold, full, stopped, short, again = (
        writer(0, 0), writer(1, 1000), writer(2, 10000), writer(3, 20000), writer(4, 30000), writer(5, 40000, session=2))
    outside(0, 'log.open')
    outside(100, 'pass.start', gen=-1)  # the made-up page counts for nothing
    outside(800, 'pass.end', gen=-1, ms=700, data={'outcome': 'ready'})
    outside(900, 'trial.start', data={'order': 1, 'trialClass': 'warmup'})
    cold(0, 'pass.start')
    cold(90, 'ocr.dispatched', id=1)
    worked(cold, 'ocr', 1, 95, 900)
    worked(cold, 'llm', 2, 1000, 1600)
    ended(cold, 2000, 'ready', 5, 1)
    outside(3100, 'session.render-complete', 'ui')
    outside(3200, 'session.render-complete', 'ui')
    outside(3300, 'trial.end', data={'succeeded': True})
    for _ in range(4):  # work left over from pass 1 fills every slot from 3300 to 3400 of pass 2
        cold(12400, 'worker.generate', 'llm', ms=100, passage='z')

    outside(9900, 'trial.start', data={'order': 2, 'trialClass': 'warm-uncached'})
    outside(9930, 'trial.turn', data={'afterMs': 500})
    full(0, 'pass.start')
    asked(full, 20, 5, 20, 0)  # an empty request only starts the model
    full(40, 'ocr.dispatched', id=21)
    full(1400, 'ocr.detected', id=21)
    full(2000, 'ocr.recognized', id=21)
    for stage, ms in (('detect-load', 50), ('detect-model', 900), ('detect-post', 100), ('read-crop', 40), ('read-crop', 60), ('read-model', 700),
                      ('read-model', 500), ('read-ownership', 250)):
        full(2500, 'worker.' + stage, 'ocr', id=21, ms=ms)
    worked(full, 'ocr', 21, 50, 3050)
    # a and b overlap. c is read at 3000 and starts at 3400, so it waits 300 ms for nothing and 100 ms for a slot.
    # d comes from the cache. e and the second a are accent spans, and that a is the same text as a passage of the page.
    for t, stage, passages in ((2010, 'read', 'ab'), (2050, 'offered', 'ab'),
                               (3000, 'read', 'abcd'), (3100, 'offered', 'abcd'), (3200, 'read', 'abcd')):
        full(t, 'passage.' + stage, data={'passages': list(passages)})
    asked(full, 21, 2100, 2910, 2, 'a', 'b')
    asked(full, 22, 3250, 3810, 1, 'c')
    asked(full, 23, 4010, 4260, 2, 'e', 'a', accent=True)
    for t, ms, passage in ((2700, 500, 'a'), (2900, 700, 'b'), (3800, 400, 'c'), (4250, 200, 'e'), (4250, 100, 'a')):
        full(t, 'worker.generate', 'llm', ms=ms, passage=passage)
    for t, captions in ((2950, [0, 1]), (3905, [2]), (3950, [])):
        full(t, 'session.render-progressive', 'ui', data={'newCaptions': captions})
    full(3100, 'pass.ocr-end', ms=3060)
    full(4000, 'pass.inpainting-gate')
    full(4028, 'inpaint.dispatched', id=22)
    full(4030, 'inpaint.inpaint-start', id=22)
    worked(full, 'ocr', 22, 4035, 4395)
    full(4400, 'inpaint.inpaint-end', id=22)
    full(4700, 'pass.frame-ready')
    full(2940, 'pass.render', ms=120)
    full(3900, 'pass.render', ms=80)
    for app, first, second, gpu, free in ((500, 1000, 1500, 4000, 2000), (520, 1100, 1600, 4300, 1700), (510, None, 1550, None, None)):
        full(app, 'app.resources', data={'appMb': app, 'workers': [{'mb': first}, {'mb': second}], 'gpuMb': gpu, 'gpuFreeMb': free})
    full(4705, 'ui.busy', 'ui', data={'busyMs': 420, 'longestMs': 130, 'blockMs': 210})
    ended(full, 4710, 'ready', 15, 5)
    outside(15300, 'trial.end', data={'succeeded': False})

    outside(19900, 'trial.start', data={'order': 3, 'trialClass': 'cached-revisit'})
    stopped(0, 'pass.start')
    stopped(50, 'ocr.dispatched', id=41)
    worked(stopped, 'ocr', 41, 60, 800, canceled=True)
    stopped(700, 'llm.request-dispatched', id=42, data={'count': 1})
    stopped(701, 'worker.request-start', 'llm', id=42)
    stopped(790, 'llm.request-canceled', id=42)
    stopped(900, 'worker.request-end', 'llm', gen=99, id=42, ms=199)  # another gen, so not the reply to this request
    stopped(800, 'fault')
    ended(stopped, 1290, 'canceled', 25, 10)
    outside(21400, 'trial.end', data={'succeeded': False})

    short(0, 'pass.start', data={'rescan': True})
    short(60, 'ocr.dispatched', id=51)
    worked(short, 'ocr', 51, 70, 1400)
    # Only offered, and asked for without a list: x runs from 600 to 700, y from 900 to 1000.
    short(500, 'passage.offered', data={'passages': ['x', 'y']})
    asked(short, 52, 550, 1010, 2)
    short(700, 'worker.generate', 'llm', ms=100, passage='x')
    short(1000, 'worker.generate', 'llm', ms=100, passage='y')
    ended(short, 1500, 'ready', 28, 11)
    again(0, 'pass.start')
    ended(again, 500, 'ready', 30, 12)

    answers = {
        'OCR request sent': 40, 'regions detected': 1400, 'first text batch read': 2000, 'first translation request sent': 2100,
        'first caption shown': 2950, 'OCR finished': 3100, 'last page translation finished': 3810, 'last new caption shown': 3905,
        'cleaning request sent': 4030, 'cleaning reply received': 4400, 'scan result ready': 4700, 'final render done': 5200,
        'pass ended': 4710, 'OCR finished to cleaning step': 900,
        'turn at 500 ms: pass start': 70, 'turn at 500 ms: OCR request': 110, 'turn at 500 ms: first caption': 3020,
        'reader: whole request': 3000, 'reader: detect-load': 50, 'reader: detect-model': 900, 'reader: detect-post': 100, 'reader: read-crop': 100,
        'reader: read-model': 1200, 'reader: read-ownership': 250, 'reader: rest': 400, 'reader: model share %': 70,
        # The window runs from 2200 to 3800 and holds 500 + 700 + 400 ms of work for 4 slots.
        'passages generated': 3, 'other generations': 2, 'generation window': 1600, 'slot occupancy %': 25,
        'free slot, passage waiting': 300, 'free slot, passage waiting %': 18.75,
        'UI busy': 420, 'UI blocks': 210, 'UI longest': 130, 'renders': 2, 'render time': 200,
        'peak GPU MB': 4300, 'lowest free GPU MB': 1700, 'peak app + workers MB': 3220,
        'faults': 0, 'requests cancelled': 0, 'requests missing a side': 0}
    assert NO_VERDICT < set(answers)

    with tempfile.TemporaryDirectory() as temporary:
        folder, name = Path(temporary), 'session-20260102T000000000Z-7'

        def store(file, events, cut=''):
            (folder / file).write_text(''.join(json.dumps(event) + '\n' for event in events) + cut, encoding='utf-8')
            return folder / file

        half = next(index for index, event in enumerate(log) if event['ev'] == 'llm.passages' and event['id'] == 22)
        store('session-20260101T000000000Z-9.jsonl', log[:1])
        store(name + '.jsonl', log[:half])
        second = store(name + '.2.jsonl', log[half:], cut='{"t": 40600, "ev": "pass.sta')
        (folder / 'report.json').write_text(json.dumps({'events': [
            {'stage': stage, 'observedUtc': clock(t)}
            for stage, t in (('final-art-preparation', 15000), ('render-final', 15200), ('render-final', 32000))]}), encoding='utf-8')
        run = read_run(folder)
        one, two, three, four, five = run['passes']
        assert two['metrics'] == answers, {metric: (two['metrics'].get(metric), value) for metric, value in answers.items()
                                           if two['metrics'].get(metric) != value}
        assert [item['outcome'] for item in run['passes']] == ['ready', 'ready', 'canceled', 'ready', 'ready']
        assert [item['cold'] for item in run['passes']] == [True, False, False, False, True]
        assert [item['trialClass'] for item in run['passes']] == ['warmup', 'warm-uncached', 'cached-revisit', None, None]
        assert [item['metrics']['final render done'] for item in run['passes']] == [2100, 5200, None, 2000, None]
        assert [item['metrics'].get('turn at 500 ms: pass start') for item in run['passes']] == [None, 70, None, None, None]
        assert run['summary']['turn at 500 ms: first caption']['n'] == 1, 'a metric that only some passes have'
        assert three['metrics']['requests cancelled'] == 2 and three['metrics']['faults'] == 1
        assert [four['metrics'][metric] for metric in ('first translation request sent', 'last page translation finished', 'slot occupancy %',
                'free slot, passage waiting', 'free slot, passage waiting %', 'cleaning request sent')] == [550, 1010, 12.5, 300, 75, None]
        assert run['summary']['OCR request sent'] == {'median': 50, 'low': 40, 'high': 60, 'n': 2}
        assert run['files'] == 2 and run['logCost'] == {'ms': 42, 'percent': 0.42, 'dropped': 3}, run['logCost']
        assert run['notes'] == [
            'the folder holds 2 sessions, only the newest is read', '1 cut or unreadable line(s) left out', 'did not succeed: trial 2, 3',
            'a page shown again, not kept apart: pass 3',
            'a scan of a page already read, not kept apart: pass 4', '1 fault(s), 0 outside the passes, the others in pass 3',
            'no app dispatch: llm request 2 of pass 1', 'no worker end: llm request 42 of pass 3'], run['notes']
        assert one['missing'] == [['llm', 2, ['app dispatch']]] and five['missing'] == []
        assert read_run(second)['passes'] == run['passes'], 'one part names the whole session'

        # The same run from a build that sends every passage by itself and logs a cancel before its end.
        lists = {event['id']: data(event)['passages'] for event in log if event['ev'] == 'llm.passages'}
        single = []
        for event in log:
            translator = event['ev'].startswith('llm.') or event['src'] == 'llm' and event['ev'].startswith('worker.request')
            if event['ev'] == 'llm.request-canceled':
                single.append({**event, 'ev': 'llm.cancel'})
            for at, passage in enumerate(lists.get(event.get('id'), [None]) if translator else [None]):
                alone = {} if passage is None else {'id': 10 * event['id'] + at, 'data': (
                    {'passages': [passage]} if event['ev'] == 'llm.passages' else data(event) | ({'count': 1} if 'count' in data(event) else {}))}
                single.append({**event, **alone})
        for number, event in enumerate(single):
            event['seq'] = number + 1
        (folder / 'single').mkdir()
        (folder / 'single/report.json').write_bytes((folder / 'report.json').read_bytes())
        store('single/' + name + '.jsonl', single)
        assert sum(event['ev'] == 'llm.passages' for event in single) == 5 and all(
            len(data(event)['passages']) == 1 for event in single if event['ev'] == 'llm.passages')
        assert read_run(folder / 'single')['passes'] == run['passes'], 'one request per passage changes no number'

        with contextlib.redirect_stdout(io.StringIO()) as printed:
            main([temporary, '--json', str(folder / 'one.json')])
        rows = printed.getvalue().splitlines()
        assert len(rows) - len(run['notes']) <= 49, len(rows)
        row = next(row for row in rows if row.startswith('cleaning request sent')).split()[3:]
        assert row == ['4030', '4030..4030', '-', '4030', '-', '-', '-'], 'a missing milestone prints as -'
        assert json.loads((folder / 'one.json').read_text(encoding='utf-8'))['runs'][0]['passes'][1]['metrics'] == answers
        with contextlib.redirect_stdout(io.StringIO()) as printed:
            main([temporary, temporary, '--against', temporary])
        assert 'cold passes' in printed.getvalue() and '  worse' not in printed.getvalue()

        cut = read_run(store('cut.jsonl', [event for event in log if event['t'] < 13000]))
        assert cut['passes'][1]['outcome'] == 'no end' and cut['summary']['OCR request sent'] is None
        assert 'no pass.end, so the log stops there or the pass still runs: pass 2' in cut['notes']
        late = [event for event in log if event['t'] >= 10000]
        rest = read_run(store('late.jsonl', late))
        assert f'{len(log) - len(late)} event(s) are missing from the files of this session, the numbers may be incomplete' in rest['notes']
        assert 'did not succeed: trial unknown, 3' in rest['notes']
        assert 'no pass.start in this log, left out: pass 1' in rest['notes'] and [item['pass'] for item in rest['passes']] == [2, 3, 4, 5]
        # Without its beginning the cost counts from the end of pass 2: 42 - 20 ms over 1290 + 1500 + 500 ms.
        assert rest['logCost'] == {'ms': 22, 'percent': 2200 / 3290, 'dropped': 3}, rest['logCost']
        try:
            read_run(store('empty.jsonl', log[:2]))
        except SystemExit as error:
            assert 'no pass.start' in str(error)
        else:
            raise AssertionError('a log without a pass must stop with a message')

    def side(*runs):
        return [{'summary': {'pass ended': None, 'slot occupancy %': None}, 'passes': [
            {'outcome': 'ready', 'cold': False, 'metrics': {'pass ended': ms, 'slot occupancy %': ms}} for ms in run]} for run in runs]
    # The other side: median 103 over its passes, run medians 100 and 104. So 4 ms above is not worse and 6 ms above is.
    theirs = side((98, 102), (104, 104))
    assert compare(side((107,)), theirs, cold=False)['pass ended']['worse'] is False
    table = compare(side((108,), (110,)), theirs, cold=False)
    assert table['pass ended']['runs'] == {'median': 109, 'low': 108, 'high': 110, 'n': 2}
    assert table['pass ended']['against'] == {'median': 103, 'low': 100, 'high': 104, 'n': 4}
    assert table['pass ended']['worse'] is True and round(table['pass ended']['changePercent'], 2) == 5.83
    assert table['slot occupancy %']['worse'] is None
    # Faster, but only because half of the passes never got there.
    row = compare(side((90, None)), theirs, cold=False)['pass ended']
    assert row['missing'] == [1, 2, 0, 4] and row['changePercent'] is None and row['worse'] is None and table['pass ended']['missing'] is None
    # Turns at two moments are two metrics, also when only the other side turned at one of them.
    turned = [{'summary': {metric: None}, 'passes': [{'outcome': 'ready', 'cold': False, 'metrics': {metric: ms}}]}
              for metric, ms in (('turn at 500 ms: first caption', 3000), ('turn at 3000 ms: first caption', 1100))]
    table = compare(turned, turned[1:], cold=False)
    assert [(row['runs']['median'], row['against'] and row['against']['median']) for row in table.values()] == [(3000, None), (1100, 1100)]
    assert list(compare(turned[:1], turned, cold=False)) == list(table)
    assert [show(value) for value in (None, 0, -0.04, 18.75, 99.96, 1234.5)] == ['-', '0', '0', '18.8', '100', '1234']
    assert ranges([9, 1, 2, 3, 5, 8]) == '1-3, 5, 8-9'
    order_self_check()
    print('pipeline-timeline self-check passed')


def order_self_check():
    """Three passes in good order, then the same log with one thing wrong at a time."""
    # The first pass joins and reads again, is told to drop request 2 and gets its answer all the same, sees request 3 repeated and
    # then given up, and asks for an accent. The second one joins a title and gets a shorter final list. The third is canceled, and the log
    # stops in the fourth.
    good = ('ask 90 | end 90 | start | read a | look | list progress 1 3 0 | offer a | ask 1 a | end 1 | batch | draw | read ab | look | '
            'list progress 2 3 1 | offer ab | ask 2 b | stop 2 | end 2 | read abc | look | list final 3 3 1 | look | list recovery 4 3 0 | '
            'offer abt | ask 3 bt | again 3 | give-up 3 | batch | draw | list cleaning 5 3 2 | accent 4 x | end 4 | done ready | '
            'start | read d | look | list progress 1 4 0 | offer d | batch | draw | read de | look | list progress 2 4 1 | look | '
            'list progress 4 4 0 | read de | look | list final 5 3 0 | offer deu | batch | draw | done ready | '
            'start | read f | look | list final 1 1 0 | offer f | ask 5 f | done canceled | start | ask 6')

    def play(script):
        log, number = [], 0

        def write(ev, body=None, **fields):
            log.append({'t': 10 * len(log), 'seq': len(log) + 1, 'src': 'app', 'ev': ev, 'session': 1, 'pass': number, 'data': body, **fields})

        for step in script.split(' | '):
            word, *rest = step.split()
            passages = [{'revision': passage, 'accent': word == 'accent'} for passage in ''.join(rest[1:])]
            if word == 'start':
                number += 1
                write('pass.start')
            elif word in ('look', 'captions-first'):
                write('pass.style-evidence-start')
                for ev in ('pass.style-evidence-end', 'pass.preparation-end')[::1 if word == 'look' else -1]:
                    write(ev)
            elif word == 'list':
                write('pass.regions', dict(zip(('reason', 'rev', 'regions', 'held'), (rest[0], *map(int, rest[1:])))))
            elif word in ('read', 'offer'):
                write({'read': 'passage.read', 'offer': 'passage.offered'}[word], {'passages': list(rest[0])})
            elif word in ('ask', 'accent'):
                write('llm.request-enqueued', id=int(rest[0]))
                write('llm.passages', {'passages': passages}, id=int(rest[0]))
            elif word in ('again', 'give-up'):
                write('fault', {'class': 'transient' if word == 'again' else 'item'}, id=int(rest[0]))
            elif word in ('stop', 'end'):
                write({'stop': 'llm.request-canceled', 'end': 'llm.request-complete'}[word], id=int(rest[0]))
            elif word == 'done':
                write('pass.end', {'outcome': rest[0]})
            else:
                write(*{'batch': ('pass.passage-batch',), 'draw': ('session.render-progressive', {'newCaptions': [{}]})}[word])
        return log

    assert disorder(play(good)) == ([], 4, 7), disorder(play(good))
    for old, new, wrong in (
            ('read ab | look | list progress 2 3 1 | offer ab', 'look | list progress 2 3 1 | offer ab | read ab', 'pass 1: Q1: a passage is offered before'),
            ('start | read f', 'start', 'pass 3: Q1: a passage is offered before'),
            ('offer d |', 'offer dz |', 'pass 2: Q1: a passage is offered before'),
            ('offer ab |', 'offer a |', 'pass 1: Q1: request 2 sends 1 passage(s) that were not offered'),
            ('read a | look', 'read a', 'pass 1: Q2: a region list'),
            ('read a | look', 'read a | captions-first', 'pass 1: Q2: a region list'),
            ('read ab | look', 'look | read ab', 'pass 1: Q2: a passage is offered before the page'),
            ('list final 3 3 1', 'list final 3 3 1 | offer abc | ask 9 c | end 9', 'pass 1: Q3: 1 passage(s) were sent before'),
            ('offer abt | ask 3 bt | again 3 | give-up 3 | batch | draw | ', '', 'pass 1: Q3: what lettering recovery changed'),
            ('list final 3 3 1', 'list final 3 3 0', 'pass 1: Q4: 1 passage(s) are dropped'),
            ('list final 5 3 0', 'list final 5 3 1', 'pass 2: Q4: 1 passage(s) are kept, though the list went from 4 to 3'),
            ('end 1 | batch', 'end 1', 'pass 1: Q5: 1 new caption(s) are drawn'),
            ('done canceled | start', 'done canceled | done canceled | start', 'pass 3: 1 start(s) and 2 end(s)'),
            ('done canceled | ', '', 'pass 3: 1 start(s) and 0 end(s)'),
            ('end 1 | ', '', 'llm request 1: start, but'),
            ('end 90 | ', '', 'llm request 90: start, but'),
            ('end 1 | ', 'end 1 | end 1 | ', 'llm request 1: start, end, end, but'),
            ('ask 1 a | end 1', 'end 1 | ask 1 a', 'llm request 1: end, start, but'),
            ('ask 5 f', 'ask 4 f', 'llm request 4: start, end, start, but')):
        assert good.count(old) == 1, old
        found = disorder(play(good.replace(old, new)))[0]
        assert len(found) == 1 and found[0][1].startswith(wrong), (old, found)
    short = play(good)
    del short[3]
    assert '1 event(s) are missing' in disorder(short)[0][0][1]
    with tempfile.TemporaryDirectory() as temporary:
        for name, script in (('good', good), ('bad', good.replace('end 1 | ', '')), ('none', 'ask 90')):
            Path(temporary, name + '.jsonl').write_text(''.join(json.dumps(event) + '\n' for event in play(script)), encoding='utf-8')
        for names, code, said in (('good', 0, 'good: 4 pass(es), 7 request(s), nothing out of order'), ('bad good', 1, 'bad: 4 pass(es), 7 request(s), 1 out of order'),
                                  ('none', 1, 'none: 0 pass(es)')):
            # As a program, because its exit code is what the gate goes by.
            done = subprocess.run([sys.executable, __file__, '--order', *(str(Path(temporary, name + '.jsonl')) for name in names.split())], capture_output=True, text=True)
            assert done.returncode == code and said in done.stdout, (names, done)


if __name__ == '__main__':
    raise SystemExit(main())
