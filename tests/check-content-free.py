"""Checks that a build without the QA property puts no page content on disk (docs/plans/pipeline/run-structure.md, Q13, E9).

Usage: check-content-free.py assembly --ship DLL --qa DLL          the ship build holds none of the QA writers
       check-content-free.py sources --root CHECKOUT               every write to disk is in a QA block or in ALLOWED
       check-content-free.py log SESSION.jsonl [...] --views RUN   the log holds no text of the run's trial-*/view-*.json
       check-content-free.py --self-check
Exit 0: clean. 1: a finding. 2: nothing to compare, or a trial without a view JSON, whose text is not known.
A finding names its place and never repeats page text.
"""
import argparse
import ast
import contextlib
import io
import itertools
import json
import pathlib
import re
import sys
import tempfile
from xml.etree import ElementTree

QA_LITERALS = ('trace-request', 'progress-request', 'progress-layers.jsonl', '.source.png', 'flicker-trace-', 'suspend-')
QA_MEMBER = 'SaveEvidenceImage'

# The writes every build may do: the code of each, and why it puts no page content on disk.
ALLOWED = {
    'src/Tsuzuki/Local/EventLog.cs': {
        '".jsonl"), FileMode.CreateNew, FileAccess.Write': 'the event log; it filters every string, and the log mode reads the result'},
    'src/Tsuzuki/Local/InpaintedArt.cs': {
        'art.Save(png, ImageFormat.Png)': 'made-up pixels into a MemoryStream, in a self-check'},
    'src/Tsuzuki/Local/LocalTranslator.Canonical.cs': {
        'new FileInfo(path)': 'reads the size and time of the runtime files'},
    'src/Tsuzuki/Local/LocalWindow.cs': {
        'File.Copy(oldSettings, SettingsPath)': 'the settings file, once, from the folder with the old name',
        'File.WriteAllText(SettingsPath + ".tmp", text)': 'the settings file: languages, paths and caption choices',
        'File.Move(SettingsPath + ".tmp", SettingsPath, true)': 'the settings file',
        'new FileInfo(path)': 'reads the size of a model file the reader chose',
        'new FileInfo(weights)': 'reads the size of the chosen model'},
    'src/Tsuzuki/Local/SpatialOcr.cs': {
        'bitmap.Save(stream, BmpEncoder, null)': 'into a MemoryStream, for Windows OCR and for Tesseract'},
    'src/Tsuzuki/Local/TranslatorModels.cs': {
        'new FileInfo(item.files[0])': 'reads the size of an installed model',
        'new FileInfo(path)': 'reads the size of a model file the reader chose',
        'new FileStream(part, FileMode.Create, FileAccess.Write': 'a model the reader asked to install, as it comes from the publisher',
        'File.Move(part, target)': 'that model, once its checksum is right',
        'File.WriteAllText(Path.Combine(folder, "provisioned.json")': 'where that model came from and its checksum',
        'new FileStream(target + ".part", FileMode.Create, FileAccess.Write': 'a model file the reader chose, copied',
        'File.Move(target + ".part", target)': 'that copy, once it is whole'},
}

# A FileStream that can write always names a FileMode or a FileAccess, also as new(...) without its type.
CSHARP_WRITE = re.compile(r'''
      \bFile\.(?:Write|Append|Create|OpenWrite|Copy|Move|Replace)\w*
    | \bFileMode\.(?!Open\s*,\s*FileAccess\.Read\b)\w+
    | \bFileAccess\.(?:Read)?Write\b
    | \.Save\b
    | \bMemoryMappedFile\.CreateFromFile\b
    | \b(?:FileInfo|FileIO|StorageFile|StreamWriter|BinaryWriter|XmlWriter|ZipFile|\w*TraceListener|Registry\w*|MiniDumpWriteDump
         |tessedit_write_images)\b
    | ^[ \t]*\#[ \t]*define[ \t]+QA\b''', re.MULTILINE | re.VERBOSE)
PYTHON_WRITE = re.compile(r'save\w*|imwrite\w*|write_(?:text|bytes)|dump|tofile|\w*memmap|VideoWriter|FileStorage|basicConfig|\w*FileHandler')
PYTHON_MODULES = {'shutil', 'tempfile', 'sqlite3', 'shelve', 'dbm'}
SERVER_SWITCHES = {'--log-file', '--log-prompts-dir', '--slot-save-path'}   # llama-server would save prompts itself

TEXT_FIELDS = {'recognizedText', 'translation', 'text', 'originalText', 'japaneseRead', 'latinRead'}
# The log's filter (EventLog.cs) takes other scripts, quoted spans and addresses out of a text, and a worker's line ends where
# the text breaks. What is left between them is page text too.
CUTS = re.compile(r'''[^ -~]+|"|(?<!\w)'|'(?!\w)|\bhttps?://\S+''')
SHORTEST, PRINTED = 12, 20
# How a worker prints a character that the code page of its stderr lacks. The log's filter takes these out too.
ESCAPED = re.compile(r'\\+u[0-9A-Fa-f]{4}|\\+U[0-9A-Fa-f]{8}|\\+x[0-9A-Fa-f]{2}|%[89A-Fa-f][0-9A-Fa-f]')


def markers(assembly):
    """The QA markers an assembly holds. A string literal is stored behind its byte count plus one. That byte tells the QA
    literal 'suspend-' from the log's event names, which begin the same way and are in every build."""
    data = pathlib.Path(assembly).read_bytes()
    held = {text for text in QA_LITERALS if bytes([2 * len(text) + 1]) + text.encode('utf-16-le') in data}
    return held | ({QA_MEMBER} if QA_MEMBER.encode() in data else set())


def check_assembly(ship, qa):
    held, missing = markers(ship), {*QA_LITERALS, QA_MEMBER} - markers(qa)
    for marker in sorted(held):
        print(f'assembly: the ship build holds the QA writer of {marker}')
    for marker in sorted(missing):
        print(f'assembly: {marker} was not found in the QA build, so its absence elsewhere proves nothing')
    print(f'assembly: {len(QA_LITERALS) + 1} markers, {len(held)} in the ship build, {len(missing)} missing in the QA build')
    return int(bool(held or missing))


def shipped(code):
    """The C# code with comment lines and every line that only a QA build compiles left empty. A condition other than QA,
    !QA or QA && ... counts as compiled in every build."""
    lines, blocks = [], []   # per open #if: this branch needs QA, every later branch needs QA
    for line in code.split('\n'):
        directive = re.match(r'\s*#\s*(if|elif|else|endif)\b([^/]*)', line)
        if directive:
            condition = ''.join(directive[2].split())
            if directive[1] == 'if':
                blocks.append((False, False))
            if directive[1] == 'endif':
                blocks.pop()
            else:
                later = blocks[-1][1]
                blocks[-1] = (later or 'QA' in condition.split('&&') and '||' not in condition, later or condition == '!QA')
        lines.append('' if directive or line.lstrip().startswith('//') or any(branch for branch, _ in blocks) else line)
    return '\n'.join(lines)


def csharp_writes(code):
    found = {}
    for call in CSHARP_WRITE.finditer(code):
        found.setdefault(code.count('\n', 0, call.start()) + 1, call[0].strip())
    return found


def imported(node):
    if isinstance(node, ast.Import):
        return [name.name for name in node.names]
    return [node.module or ''] if isinstance(node, ast.ImportFrom) else []


def opens_for_writing(call):
    """open(path, mode) and path.open(mode). A mode that is not spelled out counts as writing."""
    modes = [word.value for word in call.keywords if word.arg == 'mode'] + call.args[1:2]
    return (any(not isinstance(mode, ast.Constant) for mode in modes)
            or any(isinstance(mode, ast.Constant) and re.fullmatch('[rbtU]*[wax+][rwaxbtU+]*', str(mode.value)) for mode in modes + call.args[:1]))


def python_writes(code):
    found = {}
    for node in ast.walk(ast.parse(code)):
        if isinstance(node, ast.Call):
            name = node.func.attr if isinstance(node.func, ast.Attribute) else getattr(node.func, 'id', '')
            if PYTHON_WRITE.fullmatch(name) or (name in ('open', 'FileIO') or name.endswith('File')) and opens_for_writing(node):
                found[node.lineno] = name
        elif isinstance(node, ast.Constant) and node.value in SERVER_SWITCHES:
            found[node.lineno] = node.value
        for name in imported(node):
            if name.split('.')[0] in PYTHON_MODULES:
                found[node.lineno] = f'import {name}'
    return dict(sorted(found.items()))


def worker_scripts(folder):
    """worker.py and what it imports from its own folder: a new module is covered, the setup and check scripts are not."""
    scripts, names = [], ['worker']
    for name in names:   # grows while it is read
        path = folder / f'{name}.py'
        if path in scripts or name != 'worker' and not path.is_file():
            continue
        scripts.append(path)
        for node in ast.walk(ast.parse(path.read_bytes())):
            names += imported(node)
    return scripts


def check_sources(root, allowed):
    root = pathlib.Path(root).resolve()
    app = root / 'src/Tsuzuki'
    compiled = ';'.join(item.get('Include', '') for item in ElementTree.parse(app / 'Tsuzuki.csproj').iter('Compile'))
    files = [path for pattern in compiled.replace('\\', '/').split(';') if pattern for path in sorted(app.glob(pattern))]
    files += worker_scripts(root / 'local-ocr') + worker_scripts(root / 'local-model')
    unused = {(name, call) for name, calls in allowed.items() for call in calls}
    listed = len(unused)
    findings = 0
    for path in files:
        name = path.relative_to(root).as_posix()
        code = path.read_text(encoding='utf-8-sig')
        if path.suffix == '.cs':
            code = shipped(code)
        for call in allowed.get(name, ()):
            if call in code:
                unused.discard((name, call))
                code = code.replace(call, 'None')
        for line, call in (csharp_writes if path.suffix == '.cs' else python_writes)(code).items():
            print(f'{name}:{line}: {call} can write to disk outside a QA block and is not on the list')
            findings += 1
    # The list is also the proof that the search still finds what is there.
    for name, call in sorted(unused):
        print(f'{name}: the list allows a write that is gone: {call}')
    print(f'sources: {len(files)} files, {listed - len(unused)} of {listed} listed writes found, {findings} others')
    return int(bool(findings or unused))


def texts_in(value):
    if isinstance(value, list):
        for item in value:
            yield from texts_in(item)
    elif isinstance(value, dict):
        for name, item in value.items():
            if name in TEXT_FIELDS and isinstance(item, str):
                yield item
            else:
                yield from texts_in(item)


def normal(text):
    return ' '.join(text.split()).casefold()


def page_texts(run):
    """Every recognised text and translation of the run's views, with the region it belongs to."""
    found = {}
    for path in sorted(pathlib.Path(run).glob('trial-*/view-*.json')):
        if '.' in path.stem:
            continue   # the files beside a view repeat its texts or hold none
        view = json.loads(path.read_text(encoding='utf-8'))
        # A failed view keeps its translations beside its regions, and can lack both.
        regions = itertools.zip_longest(view.get('regions') or (), view.get('translations') or ())
        for index, (region, translation) in enumerate(regions):
            for text in texts_in([region, {'translation': translation}]):
                for piece in map(normal, (text, *CUTS.split(text))):
                    if len(piece) >= SHORTEST and re.search(r'[^\W\d_]', piece):   # llama-server prints rows of dots
                        found[piece] = f'region {index} of {path.parent.name}/{path.stem}'
    return found


def check_log(logs, run):
    texts = page_texts(run)
    if not texts:
        print(f'log: no view JSON with a text of {SHORTEST} or more characters, so nothing was compared')
        return 2

    def leak(value):
        foreign = sum(not character.isascii() for character in value) + len(ESCAPED.findall(value))
        if foreign:
            return f'{foreign} non-ASCII characters'
        value = normal(value)
        # shortcut: a text that is cut in the middle passes, compare shorter pieces if one is ever found in a log.
        return next((f'text of {where}' for text, where in texts.items() if text in value), None) if len(value) >= SHORTEST else None

    def leaks(value, place):
        if isinstance(value, str):
            if what := leak(value):
                yield place, what
        elif isinstance(value, list):
            for index, item in enumerate(value):
                yield from leaks(item, f'{place}[{index}]')
        elif isinstance(value, tuple):
            for name, item in value:
                if what := leak(name):
                    name = '(name)'   # the name is page text itself
                    yield f'{place}.{name}', what
                yield from leaks(item, f'{place}.{name}')

    lines = findings = 0
    for path in map(pathlib.Path, logs):
        *whole, last = path.read_bytes().split(b'\n')
        for number, line in enumerate(whole + [last] * bool(last), 1):
            line = line.decode('utf-8', 'replace')
            try:
                event = json.loads(line, object_pairs_hook=tuple)   # pairs, because a repeated name hides a value in a dict
                valid = isinstance(event, tuple)
            except ValueError:
                # A crash can cut the last line. What is left of it is searched as text.
                event, valid = line, number > len(whole)
            for place, what in leaks(event, '') if valid else [('', 'not a JSON object')]:
                findings += 1
                if findings <= PRINTED:
                    print(f'{path.name}:{number}: {place.lstrip(".") or "line"}: {what}')
            lines += 1
    if not lines:
        print('log: no line in the log, so nothing was compared')
        return 2
    unknown = [folder.name for folder in sorted(pathlib.Path(run).glob('trial-*')) if not any('.' not in path.stem for path in folder.glob('view-*.json'))]
    if unknown:
        print('log: no view JSON, so the text of these trials is not known: ' + ', '.join(unknown))
    print(f'log: {lines} lines in {len(logs)} files, {len(texts)} texts to compare, {findings} findings')
    return 1 if findings else 2 if unknown else 0


CSHARP_SAMPLE = '''#define QA // ships
#if QA
File.WriteAllText(path, text);
#if DEBUG
bitmap.Save(path);
#else
file = new(path, FileMode.CreateNew, FileAccess.Write);
#endif
File.Copy(path, other);
#else
File.AppendAllText(path, text); // ships
#endif
#if !QA // without the property
encoder.Save(file); // ships
#elif DEBUG
encoder.Save(file);
#else
encoder.Save(file);
#endif
#if DEBUG
  #if QA && TRACE
File.Create(path);
  #elif DEBUG || TRACE && QA
File.OpenWrite(path); // ships
  #elif !(TRACE && QA)
File.Move(path, other); // ships
  #endif
#endif
var writer = new StreamWriter(path); // ships
file = new(path, FileMode.CreateNew, FileAccess.Write); // ships
file = new FileStream(path, FileMode.Open); // ships
file = new FileStream(path, FileMode.Open, FileAccess.Read);
previous?.Save(stem + "-previous.png", ImageFormat.Png); // ships
var view = MemoryMappedFile.CreateFromFile(path); // ships
engine.SetVariable("tessedit_write_images", true); // ships
var shared = MemoryMappedFile.CreateNew(name, 4, MemoryMappedFileAccess.ReadWrite);
// File.WriteAllText is only named here
var text = File.ReadAllText(path);
'''
PYTHON_SAMPLE = '''import shutil  # writes
from tempfile import mkstemp  # writes
open(path)
open(path, 'rb')
path.open('rb')
Image.open(path)
opener.open(request, timeout=5)
open(path, 'w')  # writes
open(path, mode='ab')  # writes
open(path, mode)  # writes
path.open('x')  # writes
os.open(path, os.O_WRONLY)  # writes
ZipFile(path, 'a')  # writes
path.write_text(text)  # writes
cv2.imwrite(path, image)  # writes
np.savez(path, image)  # writes
image.save(path)  # writes
json.dump(value, stream)  # writes
print(json.dumps(value), file=sys.stderr)
text.replace('w', 'a')
command = ['--no-slots', '--log-file', path]  # writes
'''


def self_check():
    def marked(sample, mark):
        return [number for number, line in enumerate(sample.splitlines(), 1) if mark in line]

    def run(check, *arguments):
        with contextlib.redirect_stdout(io.StringIO()) as output:
            return check(*arguments), output.getvalue()

    assert list(csharp_writes(shipped(CSHARP_SAMPLE))) == marked(CSHARP_SAMPLE, '// ships')
    assert list(python_writes(PYTHON_SAMPLE)) == marked(PYTHON_SAMPLE, '# writes')
    with tempfile.TemporaryDirectory() as folder:
        root = pathlib.Path(folder)

        def put(name, content):
            path = root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content if isinstance(content, bytes) else content.encode())
            return path

        def literal(text):
            return bytes([2 * len(text) + 1]) + text.encode('utf-16-le')
        qa = put('qa.dll', b''.join(map(literal, QA_LITERALS)) + QA_MEMBER.encode())
        ship = put('ship.dll', literal('suspend-navigation') + literal('request') + b'SaveSettings')
        assert run(check_assembly, ship, qa)[0] == 0, 'an event name is not a QA writer'
        for marker in (*map(literal, QA_LITERALS), QA_MEMBER.encode()):
            assert run(check_assembly, put('leak.dll', ship.read_bytes() + marker), qa)[0] == 1, marker
            assert run(check_assembly, ship, put('old.dll', qa.read_bytes().replace(marker, b'')))[0] == 1, marker

        put('src/Tsuzuki/Tsuzuki.csproj', r'<Project><ItemGroup><Compile Include="App.xaml.cs;Local\**\*.cs" /></ItemGroup></Project>')
        put('src/Tsuzuki/App.xaml.cs', '#if QA\nFile.Create(path);\n#endif\n')
        put('src/Tsuzuki/Local/Window.cs', 'var a = 1;\nFile.Move(from, to); bitmap.Save(path);\n')
        put('local-model/worker.py', 'def late():\n    import helper\n')
        put('local-model/helper.py', 'import worker\nimage.save(path)\n')
        put('local-model/provision.py', 'image.save(path)\n')
        put('local-ocr/worker.py', '')
        window, helper = 'src/Tsuzuki/Local/Window.cs', 'local-model/helper.py'
        code, output = run(check_sources, root, {window: {'File.Move(from, to)': 'made up'}})
        assert code == 1 and re.findall(r'^\S+:\d+', output, re.MULTILINE) == [f'{window}:2', f'{helper}:2'], output
        listed = {window: {'File.Move(from, to)': '', 'bitmap.Save(path)': ''}, helper: {'image.save(path)': ''}}
        assert run(check_sources, root, listed)[0] == 0
        assert run(check_sources, root, {**listed, 'src/Tsuzuki/App.xaml.cs': {'File.Create(path)': ''}})[0] == 1, 'a stale entry'

        page = root / 'run'
        event = '{"t":1.5,"utc":"2026-01-01T00:00:00Z","ev":"%s","data":{"%s":["ok","%s"]}}\n'
        clean = event % ('pass.start', 'text', 'reading [7] failed ............')
        log = put('session.jsonl', clean)
        assert run(check_log, [log], page)[0] == 2, 'no view JSON'
        put('run/trial-01/view-00.json', json.dumps({'regions': [{'recognizedText': '............'}, {'recognizedText': 'Too short'}]}))
        assert run(check_log, [log], page)[0] == 2, 'no text that is long enough'
        put('run/trial-01/view-00.json', json.dumps({'regions': [
            {'recognizedText': 'Too short', 'translation': "He read 'keep out of here' and opened the gate"},
            {'recognizedText': 'The lamp\nwent  OUT', 'translation': '\u0e42\u0e04\u0e21\u0e14\u0e31\u0e1a\u0e2d\u0e35\u0e01\u0e41\u0e25\u0e49\u0e27',
             'scriptEvidence': {'latinRead': '\u706f\u308aBring another candle\u706f\u308a'}}]}))
        put('run/trial-01/view-00.style-support.json', '[{"labels":"The door is locked"}]')
        put('run/trial-02/view-01.json', json.dumps({'regions': None, 'translations': ['', 'She never came back'], 'failureStage': 'made up'}))
        put('run/trial-03/view-02.json', json.dumps({'regions': [{'text': 'Nobody answered the bell'},
                                                                       {'text': 'See https://example.invalid/1 for all the maps'}], 'translations': None}))
        assert run(check_log, [log], page)[0] == 0
        assert run(check_log, [put('empty.jsonl', '')], page)[0] == 2
        for name, value, place, what in (
                ('text', 'KeyError: the LAMP went\\t out', 'data.text[1]', 'region 1 of trial-01/view-00'),
                ('text', '[2]bring another candle[2]', 'data.text[1]', 'region 1 of trial-01/view-00'),
                ('text', 'He read [18] and opened the gate', 'data.text[1]', 'region 0 of trial-01/view-00'),
                ('text', 'See [25] for all the maps', 'data.text[1]', 'region 1 of trial-03/view-02'),
                ('text', 'no caption for She never came back', 'data.text[1]', 'region 1 of trial-02/view-01'),
                ('text', 'Nobody answered the bell', 'data.text[1]', 'region 0 of trial-03/view-02'),
                ('text', '\\u706f\\u308a', 'data.text[1]', '2 non-ASCII characters'),
                ('text', r'\\u706f\\U00020b9f\\xe6%E6', 'data.text[1]', '4 non-ASCII characters'),
                ('\u706f', 'ok', 'data.(name)', '1 non-ASCII characters'),
                ('nobody answered the bell', 'ok', 'data.(name)', 'region 0 of trial-03/view-02')):
            code, output = run(check_log, [put('leak.jsonl', clean + event % ('fault', name, value) + clean)], page)
            assert code == 1 and output.count('\n') == 2 and output.startswith(f'leak.jsonl:2: {place}: ') and what in output, output
            assert output.isascii() and not re.search('lamp|candle|gate|maps|never|answered', output, re.IGNORECASE), 'the finding repeats the text'
        put('run/trial-04/view-03.placement-trace.txt', 'the page failed')
        code, output = run(check_log, [log], page)
        assert code == 2 and 'not known: trial-04' in output, output
        put('run/trial-04/view-03.json', '{}')
        cut = clean + clean[:40]
        assert run(check_log, [put('cut.jsonl', cut)], page)[0] == 0, 'a crash cuts the last line'
        assert run(check_log, [put('cut.jsonl', cut + '\n' + clean)], page)[0] == 1, 'a broken line inside the log'
        assert run(check_log, [put('cut.jsonl', clean + '{"ev":"fault","text":"The lamp went out again')], page)[0] == 1, 'a leak in the cut line'
        assert run(check_log, [put('twice.jsonl', '{"[1]":"The lamp went out again","[1]":"ok"}\n')], page)[0] == 1, 'a repeated name'
    print('check-content-free self-check passed')


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--self-check', action='store_true')
    modes = parser.add_subparsers(dest='mode')
    assembly = modes.add_parser('assembly')
    assembly.add_argument('--ship', required=True)
    assembly.add_argument('--qa', required=True)
    modes.add_parser('sources').add_argument('--root', required=True)
    log = modes.add_parser('log')
    log.add_argument('logs', nargs='+')
    log.add_argument('--views', required=True)
    args = parser.parse_args()
    if args.self_check:
        self_check()
        return 0
    if args.mode == 'assembly':
        return check_assembly(args.ship, args.qa)
    if args.mode == 'sources':
        return check_sources(args.root, ALLOWED)
    if args.mode == 'log':
        return check_log(args.logs, args.views)
    parser.error('a mode or --self-check is required')


if __name__ == '__main__':
    sys.exit(main())
