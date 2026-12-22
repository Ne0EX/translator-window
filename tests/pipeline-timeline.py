"""Fold the event log of a replay or a live session into one table: how each pass spent its time.

Usage: pipeline-timeline.py RUN [RUN ...] [--against RUN [RUN ...]] [--json FILE]
       pipeline-timeline.py --self-check

RUN is a folder that holds session-*.jsonl, or one such file. Every part of that session is read.
One RUN prints each pass. Several RUNs, or --against, print per metric the median over all passes of all runs and the
range of the runs' own medians. "worse" is the rule of docs/plans/pipeline/run-structure.md, section 5.2: the median is
above the other side's median by more than the spread of that side's run medians. A metric that is missing in a larger
share of the passes on one side gets no verdict, because its median then covers other pages.

Milestones are ms after pass.start and mean the same as in section 2.2 of the plan. Its "cleaning step" is the event
pass.inpainting-gate, about 30 ms before the request itself. The first pass of a reading session is cold: it stays out of
the median, and a comparison gives the cold passes their own table.
The slot numbers cover the first generation of each passage that passage.read or passage.offered lists. An accent span is
translated after the page: it counts under "other generations".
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
import tempfile
from datetime import datetime, timezone
from pathlib import Path

SLOTS = 4  # shortcut: a slot held back while the reader works counts as free, leave it out once llmJobsWhileOcrActive exists
COLUMNS = 14  # shortcut: later passes do not fit one table line, read them from --json
READER_STAGES = ('detect-load', 'detect-model', 'detect-post', 'read-crop', 'read-model', 'read-ownership')
# Higher is better, or neither is. A difference in these is printed without a verdict.
NO_VERDICT = {'reader: model share %', 'passages generated', 'other generations', 'generation window', 'slot occupancy %',
              'renders', 'lowest free GPU MB', 'requests cancelled'}


def data(event):
    return event.get('data') or {}


def utc_ms(text):
    return datetime.fromisoformat(text).timestamp() * 1000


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
    # Every written event has the next number, dropped ones have none, so a gap means that lines or a whole part are gone.
    lost = max((event['seq'] for event in events), default=0) - len(events)
    if lost > 0:
        notes.append(f'{lost} event(s) are missing from the files of this session, the numbers may be incomplete')
    events.sort(key=lambda event: event['t'])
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


def slots(calls, ready, every_call):
    """The span from the first generation to the last, and the time in it when a slot was free while a passage waited."""
    begin, end = min(call[0] for call in calls.values()), max(call[1] for call in calls.values())
    waits = [(ready[passage], started) for passage, (started, _) in calls.items()]
    running = [call for call in every_call if call[0] < end and call[1] > begin]
    edges = sorted({min(max(moment, begin), end) for span in running + waits for moment in span})
    free = sum(b - a for a, b in itertools.pairwise(edges)
               if sum(started <= a and b <= ended for started, ended in running) < SLOTS
               and any(since <= a and b <= started for since, started in waits))
    return end - begin, free


def fold(start, events, every_call, final):
    """The metrics of one pass, and its requests that the app or the worker does not show: [worker, id, the absent sides].
    `events` are the pass's own. `every_call` holds the generations of all passes, because they share the slots."""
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
    window, free = slots(calls, ready, every_call) if calls else (None, None)

    # Both workers count their requests from 1, so an id is unique only together with src.
    reader = by['ocr.dispatched'][0]['id'] if by['ocr.dispatched'] else None
    spent = {stage: total([event for event in by['worker.' + stage] if event['src'] == 'ocr' and event.get('id') == reader])
             for stage in (*READER_STAGES, 'request-end')}
    own_time = spent.pop('request-end')
    known = [ms for ms in spent.values() if ms is not None]
    model = [spent[stage] for stage in ('detect-model', 'read-model') if spent[stage] is not None]

    captions = [event for event in by['session.render-progressive'] if data(event).get('newCaptions')]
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
        'UI pass path': ui.get('pathMs'),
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
    starts = [event for event in events if event['ev'] == 'pass.start']
    if not starts:
        raise SystemExit('; '.join([f'{name}: {len(events)} events and no pass.start, nothing to show '
                                    '(a step-by-step replay never runs a pass of the app)', *notes]))
    own = collections.defaultdict(list)
    for event in events:
        own[event.get('gen'), event.get('pass')].append(event)
    every_call = [(event['t'] - event['ms'], event['t']) for event in events if event['ev'] == 'worker.generate']
    shown = [event['t'] for event in events if event['ev'] == 'session.render-complete']
    replayed = replay_renders(folder, notes)
    passes, sessions, trial, failed = [], set(), {}, []
    for event in events:
        if event['ev'] == 'trial.start':
            trial = data(event)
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
            metrics, missing = fold(event, mine, every_call, final)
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
    run['summary'] = {metric: spread(values(run, metric, cold=False)) for metric in passes[0]['metrics']}
    return run


def values(run, metric, cold):
    found = [item['metrics'][metric] for item in run['passes'] if item['outcome'] == 'ready' and item['cold'] == cold]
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
    for metric in runs[0]['summary']:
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
        print(f'{metric:32}{show_spread(found)}' + ''.join(f'{show(item["metrics"][metric]):>8}' for item in shown))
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


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('runs', nargs='*', metavar='RUN')
    parser.add_argument('--against', nargs='+', default=[], metavar='RUN')
    parser.add_argument('--json', metavar='FILE')
    parser.add_argument('--self-check', action='store_true')
    options = parser.parse_args(arguments)
    if options.self_check:
        return self_check()
    if not options.runs:
        parser.error('name at least one RUN')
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
    full(4705, 'ui.busy', 'ui', data={'busyMs': 420, 'longestMs': 130, 'pathMs': 150, 'blockMs': 210})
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
        'reader: whole request': 3000, 'reader: detect-load': 50, 'reader: detect-model': 900, 'reader: detect-post': 100, 'reader: read-crop': 100,
        'reader: read-model': 1200, 'reader: read-ownership': 250, 'reader: rest': 400, 'reader: model share %': 70,
        # The window runs from 2200 to 3800 and holds 500 + 700 + 400 ms of work for 4 slots.
        'passages generated': 3, 'other generations': 2, 'generation window': 1600, 'slot occupancy %': 25,
        'free slot, passage waiting': 300, 'free slot, passage waiting %': 18.75,
        'UI busy': 420, 'UI pass path': 150, 'UI blocks': 210, 'UI longest': 130, 'renders': 2, 'render time': 200,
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

        with contextlib.redirect_stdout(io.StringIO()) as printed:
            main([temporary, '--json', str(folder / 'one.json')])
        rows = printed.getvalue().splitlines()
        assert len(rows) - len(run['notes']) <= 46, len(rows)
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
    assert [show(value) for value in (None, 0, -0.04, 18.75, 99.96, 1234.5)] == ['-', '0', '0', '18.8', '100', '1234']
    assert ranges([9, 1, 2, 3, 5, 8]) == '1-3, 5, 8-9'
    print('pipeline-timeline self-check passed')


if __name__ == '__main__':
    main()
