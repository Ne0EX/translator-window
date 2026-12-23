using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Tsuzuki.Local;

if (args.Length != 1) throw new ArgumentException("Pass the local Python executable path.");
using var worker = new ScriptedWorker(args[0]);
// Limited: an answer that never arrives must fail the check, not hang it.
await PassageJobChecks.Run(worker).WaitAsync(TimeSpan.FromMinutes(2));
await CanonicalChecks.Run(worker).WaitAsync(TimeSpan.FromMinutes(2));
// A request that is sent again keeps its id, and nothing else of the whole program has it.
if (worker.Lines().Where(line => line.TryGetProperty("id", out _)).GroupBy(line => line.GetProperty("id").GetInt64(), line => line.GetRawText())
    .Any(lines => lines.Distinct().Count() != 1)) throw new Exception("Two requests of one program used the same id.");

/// <summary>A worker that speaks protocol 2 and does what the text of a passage says. "hold ..." stays open until the check frees it
/// or the app cancels it, "deaf ..." does not even hear the cancel, "... once" goes wrong only the first time. Every translation names
/// its process and its request.</summary>
sealed class ScriptedWorker(string python) : IDisposable
{
    private readonly string path = Write(Path.Combine(Path.GetTempPath(), "translator-check-" + Guid.NewGuid() + ".py"));

    internal string FilePath => path;
    internal LocalTranslator Translator(string model) => new(python, path, model);

    /// <summary>What the worker has read so far, one line per request or cancel.</summary>
    internal JsonElement[] Lines()
    {
        if (!File.Exists(path + ".calls")) return [];
        using var file = new FileStream(path + ".calls", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        string text = new StreamReader(file).ReadToEnd();
        return text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
    }
    private JsonElement[] Of(string op) => Lines().Where(line => line.GetProperty("op").GetString() == op).ToArray();
    internal JsonElement[] Requests() => Of("translate");
    internal string[] Asked() => Requests().Select(line => line.GetProperty("text").GetString()!).ToArray();
    internal int Calls() => Requests().Length;
    internal long[] Canceled() => Of("cancel").SelectMany(line => line.GetProperty("ids").EnumerateArray()).Select(id => id.GetInt64()).ToArray();

    /// <summary>Answers open requests in the order named here, the newest one first if a text was asked twice.</summary>
    internal void Free(params string[] texts)
    {
        File.WriteAllText(path + ".order", JsonSerializer.Serialize(texts));
        File.Move(path + ".order", path + ".free");
    }

    internal static async Task Until(Func<bool> condition, string what)
    {
        for (int tries = 0; !condition(); tries++)
        {
            if (tries > 1000) throw new Exception("Waited 10 s for: " + what);
            await Task.Delay(10);
        }
    }

    public void Dispose()
    {
        foreach (string file in new[] { path, path + ".calls", path + ".free", path + ".order" }) File.Delete(file);
    }

    private static string Write(string path)
    {
        File.WriteAllText(path, """
import hashlib, json, os, sys, threading, time
sys.stdin.reconfigure(encoding="utf-8")
sys.stdout.reconfigure(encoding="utf-8")
state, held = threading.RLock(), []

def reply(request, event, **fields):
    with state:
        print(json.dumps({'id': request['id'], 'ev': event, **fields}), flush=True)

def answer(request):
    text = request['text']
    source = ''.join(f'{len(part.encode("utf-8"))}:{part}' for part in [request['scope'], *request['blocks']])
    timing = {'queueMs': 2, 'httpMs': 10, 'promptMs': 3, 'predictedMs': 5, 'attempts': 1}
    timing.update({'long-queue': {'queueMs': 400_000}, 'bad-queue': {'queueMs': -1}, 'bad-http': {'httpMs': 360_001},
        'bad-sum': {'promptMs': 180_000, 'predictedMs': 1}, 'bad-attempts': {'attempts': 3}}.get(text, {}))
    proof = {'sourceRevision': hashlib.sha256(source.encode('utf-8')).hexdigest().upper(),
        'configurationIdentity': 'A' * 64, 'promptRevision': 'canonical-passage-v5',
        'glossaryIdentity': 'vocab-0123abcd', 'finishReason': 'stop',
        'mangaMode': request['source'].endswith(('-comic', '-vert')),
        'promptTokens': 40, 'outputTokenLimit': 128, 'contextTokenLimit': 2048, 'timing': timing}
    proof.update({'other-configuration': {'configurationIdentity': 'C' * 64}, 'bad-configuration': {'configurationIdentity': 'invalid'},
        'bad-source': {'sourceRevision': 'B' * 64}, 'bad-finish': {'finishReason': 'length'}, 'bad-glossary': {'glossaryIdentity': 'vocab-0123abcg'},
        'short-glossary': {'glossaryIdentity': 'vocab-123abcd'}, 'old-glossary': {'glossaryIdentity': 'unidic-names-v1+vocab-0123abcd'}}.get(text, {}))
    if text == 'bad-event': held.append(request)
    reply(request, 'progress' if text == 'bad-event' else 'result', canonical=proof, parallelism=3 if text == 'bad-parallelism' else 4,
        translation=' ' if text == 'bad-text' else f'{text}|{os.getpid()}|{request["id"]}')

def take(text):
    with state:
        for item in reversed(held):
            if item['text'] == text:
                held.remove(item)
                return item

def free():
    while True:
        try:
            with open(__file__ + '.free', encoding='utf-8') as order: texts = json.load(order)
            os.remove(__file__ + '.free')
        except (FileNotFoundError, PermissionError):
            time.sleep(0.005)
            continue
        for text in texts:
            while not (request := take(text)): time.sleep(0.001)   # its line may still be on the way
            answer(request)
threading.Thread(target=free, daemon=True).start()

for line in sys.stdin:
    with open(__file__ + '.calls', 'a+', encoding='utf-8') as log:
        log.write(line)
        log.seek(0)
        again = log.read().count(line) > 1
    request = json.loads(line)
    text = request.get('text', '')
    if again: text = text.removeprefix('die once').removeprefix('error once')
    if request['op'] == 'cancel':
        with state:
            for item in [item for item in held if item['id'] in request['ids'] and not item['text'].startswith('deaf')]:
                held.remove(item)
                reply(item, 'canceled')
    elif request['op'] == 'start': reply(request, 'result', parallelism=4)
    elif text.startswith(('hold', 'deaf')):
        with state: held.append(request)
    elif text.startswith('die'): os._exit(3)
    elif text == 'limit': reply(request, 'error', code='output_limit', message='Translation reached its output limit')
    elif text.startswith('error'): reply(request, 'error', code='failed', message='forced failure')
    else:
        answer(request)
        if text == 'exit': break
""");
        return path;
    }
}
