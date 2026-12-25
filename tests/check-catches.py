"""Checks that the app swallows no failure in silence (docs/plans/pipeline/run-structure.md, section 4.11).

Usage: check-catches.py --root CHECKOUT
       check-catches.py --self-check
Exit 0: every catch clause of src/Tsuzuki/Local throws, writes to the event log, or is in QUIET. A cancellation is no failure.
1: a clause that does none of these, or an entry of QUIET without its clause: the list only shrinks.
"""
import argparse
import collections
import pathlib
import re
import sys

# The clauses that do neither: the code of each, and why nobody has to know.
QUIET = {
    'src/Tsuzuki/Local/EventLog.cs': {
        'catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.TraceWarning("The event log is off: {0}", error.Message); }':
            (1, 'the log itself: it cannot write down its own failure, and goes on without the value or without the file'),
        'catch (Exception unwritable) { data = Unwritable(unwritable); }':
            (1, 'the log itself: it cannot write down its own failure, and goes on without the value or without the file'),
        'catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException) { return false; }':
            (1, 'the log itself: it cannot write down its own failure, and goes on without the value or without the file'),
        'catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Interlocked.CompareExchange(ref current, null, this); Trace.TraceWarning("T':
            (1, 'the log itself: it cannot write down its own failure, and goes on without the value or without the file'),
        'catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.TraceWarning("An old event log stays: {0}", error.Message); }':
            (1, 'the log itself: it cannot write down its own failure, and goes on without the value or without the file'),
        'catch (Exception error) { data = JsonSerializer.SerializeToElement(Unwritable(error)); }':
            (1, 'the log itself: it cannot write down its own failure, and goes on without the value or without the file'),
    },
    'src/Tsuzuki/Local/InlineEmphasis.cs': {
        'catch (DllNotFoundException) { return null; }':
            (1, 'a Windows without ICU: the caption keeps its emphasis on whole words'),
        'catch (EntryPointNotFoundException) { return null; }':
            (1, 'a Windows without ICU: the caption keeps its emphasis on whole words'),
    },
    'src/Tsuzuki/Local/InpaintedArt.cs': {
        'catch (FormatException) { return Rejected("base64"); }':
            (1, 'the reason goes with the patch into the outcome of its caption'),
        'catch (Exception error) when (error is ArgumentException or ExternalException or OutOfMemoryException) { return Rejected("decode"); }':
            (1, 'the reason goes with the patch into the outcome of its caption'),
        'catch (Exception error) when (error is ArgumentException or OutOfMemoryException) { return Rejected("decode"); }':
            (1, 'the reason goes with the patch into the outcome of its caption'),
    },
    'src/Tsuzuki/Local/LiveTranslationSession.cs': {
        'catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { /* Optional tracing must not interrupt':
            (1, 'the QA build only: its trace file is optional'),
    },
    'src/Tsuzuki/Local/LiveTranslationSession.Evidence.cs': {
        'catch (Exception error) { Debug.WriteLine("Live caption evidence was not saved: " + error.Message); }':
            (1, 'the QA build only: who waits for the file sees that it does not come'),
        'catch (Exception error) { // Optional diagnostics must never end translation or consume a failed request. Debug.WriteLine("Live caption evidence was not saved: ':
            (1, 'the QA build only: who waits for the file sees that it does not come'),
        'catch (Exception error) { Debug.WriteLine("Progressive caption evidence was not saved: " + error.Message); }':
            (1, 'the QA build only: who waits for the file sees that it does not come'),
    },
    'src/Tsuzuki/Local/LocalTranslator.Canonical.cs': {
        'catch (WorkerException error) when (WorkerException.Cost(error) == Fault.Item) { continue; }':
            (1, 'on record where the job failed'),
    },
    'src/Tsuzuki/Local/LocalTranslator.cs': {
        'catch (Exception error) { Debug.WriteLine("Translation stage trace failed: " + error.Message); }':
            (1, 'the event is in the log already; only the copy for a report is lost'),
    },
    'src/Tsuzuki/Local/LocalWindow.cs': {
        'catch (Exception error) when (cancellation is null) { status.Text = error.Message; }':
            (1, 'the window says it'),
        'catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { status.Text = "Saved settings could not be read. Using def':
            (1, 'the window says it'),
        'catch (Exception error) when (error is IOException or UnauthorizedAccessException) { status.Text = "Settings could not be saved: " + error.Message; }':
            (1, 'the window says it'),
        'catch (Exception error) when (error is System.Net.Http.HttpRequestException or InvalidOperationException or JsonException or TaskCanceledException) { modelNote.':
            (1, 'the window says it'),
        'catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException) { modelN':
            (1, 'the window says it'),
    },
    'src/Tsuzuki/Local/LocalWindowSettings.cs': {
        'catch (Exception) { return null; }':
            (1, 'no answer from the NVIDIA tool means a computer without such a GPU'),
    },
    'src/Tsuzuki/Local/NavigationInputObserver.cs': {
        'catch (Exception error) when (error is Win32Exception or InvalidOperationException) { // Observation is optional; pixel comparison remains the fallback if the t':
            (1, 'the window went away in the middle of one message; the pixels are compared anyway'),
        'catch (InvalidOperationException) { return false; }':
            (1, 'the window went away in the middle of one message; the pixels are compared anyway'),
    },
    'src/Tsuzuki/Local/OwnershipMask.cs': {
        'catch (Exception error) when (error is FormatException or ArgumentException or ExternalException or OutOfMemoryException) { return null; }':
            (1, 'a mask that cannot be read counts as none, like one with wrong fields'),
    },
    'src/Tsuzuki/Local/PagePass.cs': {
        'catch (Exception error) { arrivals.Writer.TryComplete(error); }':
            (1, 'the loop that takes the translations fails with it, and with that the pass'),
    },
    'src/Tsuzuki/Local/ReadingScope.cs': {
        'catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { return null; // Slow or failed accessibility never hi':
            (1, 'a slow or closing window is normal: the page is read whole'),
    },
    'src/Tsuzuki/Local/ResourceProbe.cs': {
        'catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return 0; }':
            (1, 'no NVIDIA driver: the sample has no GPU numbers'),
    },
    'src/Tsuzuki/Local/SpatialOcr.cs': {
        'catch (InvalidOperationException) { }':
            (1, 'a self-check that wants this exception'),
        'catch (InvalidOperationException error) { if (error is not WorkerException { Code: "lost" or "stopped" } || request?.Worker?.Fault is not null) failure = "malfo':
            (1, 'the outcome of the shutdown says it, and the window shows that'),
    },
    'src/Tsuzuki/Local/SubtitleLayout.cs': {
        'catch (InvalidOperationException) { }':
            (1, 'a self-check that wants this exception'),
    },
    'src/Tsuzuki/Local/SubtitleOverlay.cs': {
        'catch (Exception error) { completion.SetException(error); }':
            (1, 'the task that is waited for carries it'),
        'catch (SubtitleLayoutException failure) when (failure.RegionIndex is { } index && index >= 0 && index < regions.Count && !withheld.ContainsKey(index) && failure':
            (1, 'a Windows without this word breaker: the other ones decide'),
        'catch (DllNotFoundException) { return [value]; }':
            (1, 'a Windows without this word breaker: the other ones decide'),
        'catch (EntryPointNotFoundException) { return [value]; }':
            (1, 'a Windows without this word breaker: the other ones decide'),
        'catch (Exception exception) when (exception is COMException or TypeLoadException or PlatformNotSupportedException) { return null; }':
            (1, 'a Windows without this word breaker: the other ones decide'),
        'catch (COMException) { return []; }':
            (1, 'a Windows without this word breaker: the other ones decide'),
        'catch (DllNotFoundException) { return null; }':
            (1, 'a Windows without this word breaker: the other ones decide'),
        'catch (EntryPointNotFoundException) { return null; }':
            (1, 'a Windows without this word breaker: the other ones decide'),
    },
    'src/Tsuzuki/Local/ThaiTypefaces.cs': {
        'catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.IO.IOException) { return null; }':
            (1, 'a font that cannot be read counts as not installed'),
    },
    'src/Tsuzuki/Local/WorkerChannel.cs': {
        'catch (Exception error) when (error is IOException or InvalidOperationException) { Stop(worker, null); }':
            (1, 'the reading loop puts the loss on record'),
        'catch (Exception unread) { fault = unread.Message; }':
            (1, 'on record below, with the loss of the worker'),
    },
    'src/Tsuzuki/Local/TranslatorModels.cs': {
        'catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }':
            (1, 'a file whose header cannot be read has no layer count, and the window says it is no model it can read'),
        'catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }':
            (2, 'the failed install is thrown on and shown; only its leftovers stay'),
    },
}

LITERAL = re.compile(r'([$@]*)("{3,}|")')
CHARACTER = re.compile(r"'(?:\\.[^']*|[^\\'])'")
# Throws, or writes to the event log: itself, or through the pass's and the session's own traces.
TOLD = re.compile(r'\bthrow\b|\.Throw\(|\bEventLog\.Write|\btrace\.(?:Shown|Stage)\(|\bTraceFlicker\(')


def code_only(text):
    """The code with its comments and literals left empty: a brace or a word in one is no code. A string may hold code in
    its holes, and that code strings of its own."""
    out = list(text)

    def blank(start, end):
        out[start:end] = [character if character == '\n' else ' ' for character in text[start:end]]
        return end

    def string(opening):
        prefix, quote = opening.groups()
        at = opening.end()
        while at < len(text):
            if text.startswith(quote, at):
                if '@' not in prefix or len(quote) > 1 or not text.startswith('""', at):
                    return blank(opening.start(), at + len(quote))
                at += 2
            elif text[at] == '\\' and '@' not in prefix and len(quote) == 1 or '$' in prefix and text.startswith('{{', at):
                at += 2
            elif text[at] == '{' and '$' in prefix and len(quote) == 1:
                at = code(at + 1, hole=True) + 1
            else:
                at += 1
        return blank(opening.start(), at)

    def code(at, hole=False):
        depth = 0
        while at < len(text):
            if text.startswith('//', at):
                at = blank(at, (text + '\n').index('\n', at))
            elif text.startswith('/*', at):
                at = blank(at, (text + '*/').index('*/', at) + 2)
            elif opening := LITERAL.match(text, at):
                at = string(opening)
            elif character := CHARACTER.match(text, at):
                at = blank(at, character.end())
            else:
                depth += (text[at] == '{') - (text[at] == '}')
                if hole and depth < 0:
                    return at
                at += 1
        return at

    code(0)
    return ''.join(out)


def closing(code, at):
    """Where the bracket that opens at this place is closed."""
    depth = 0
    for place in range(at, len(code)):
        depth += (code[place] in '({') - (code[place] in ')}')
        if depth == 0:
            return place + 1
    raise ValueError('a bracket is never closed')


def quiet_clauses(text):
    """Line and code (its beginning) of every clause that neither throws nor writes to the event log."""
    code = code_only(text)
    for clause in re.finditer(r'\bcatch\b', code):
        head = clause.end()
        while opening := re.compile(r'\s*(?:when\s*)?\(').match(code, head):
            head = closing(code, opening.end() - 1)
        start = code.index('{', head)
        end = closing(code, start)
        if not TOLD.search(code[start:end]) \
                and not re.match(r'\s*\(\s*OperationCanceledException\b', code[clause.end():head]):
            yield text.count('\n', 0, clause.start()) + 1, ' '.join(text[clause.start():end].split())[:160]


def check(root, listed):
    findings, count = [], 0
    for path in sorted((root / 'src/Tsuzuki/Local').glob('*.cs')):
        name = path.relative_to(root).as_posix()
        expected = collections.Counter({clause: times for clause, (times, _) in listed.get(name, {}).items()})
        for line, clause in quiet_clauses(path.read_text(encoding='utf-8-sig')):
            count += 1
            expected[clause] -= 1
            if expected[clause] < 0:
                findings.append(f'{name}:{line}: {clause}')
        findings += [f'{name}: QUIET lists a clause that is not there: {clause}' for clause, left in expected.items() if left > 0]
    findings += [f'{name}: QUIET lists a file that is not there' for name in listed if not (root / name).is_file()]
    return findings, count


def self_check():
    sample = '''
        try { } catch { throw; }
        try { } catch (IOException error) { EventLog.WriteFault("item", error); }
        try { } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        try { } catch (Exception error) when (error is IOException or JsonException) { Say($"throw {(late ? "}" : "{")} it"); }
        // catch { }
        try { } catch
        {
            /* throw; */ Say(@"a ""throw"" of }", '}', """ throw " } """);
        }
        try { } catch (Exception error) { failure?.Throw(); }
'''
    found = [(line, clause) for line, clause in quiet_clauses(sample)]
    assert [line for line, _ in found] == [5, 7], found
    assert found[0][1].endswith('it"); }') and found[1][1].endswith('"""); }'), found
    print('PASS: a swallowed failure is found behind strings, holes and comments, and a cancellation is none.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--root', type=pathlib.Path)
    parser.add_argument('--self-check', action='store_true')
    options = parser.parse_args()
    if options.self_check:
        self_check()
    elif options.root:
        problems, clauses = check(options.root, QUIET)
        print(*problems, sep='\n')
        print(f'{"FAIL" if problems else "PASS"}: {clauses} quiet catch clauses in the app, {len(problems)} of them without a reason on the list.')
        sys.exit(1 if problems else 0)
    else:
        parser.error('--root or --self-check')
