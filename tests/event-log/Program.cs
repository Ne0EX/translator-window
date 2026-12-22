using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tsuzuki.Local;

// The always-on log may never hold page content, may never stop the program, and must say which pass an event belongs to.
static class Program
{
    private const string Japanese = "\u307e\u3060\u7d42\u308f\u3089\u306a\u3044", Thai = "\u0e22\u0e31\u0e07\u0e44\u0e21\u0e48\u0e08\u0e1a";

    private static async Task<int> Main()
    {
        string root = Path.Combine(Path.GetTempPath(), "tsuzuki-event-log-" + Guid.NewGuid().ToString("N"));
        try
        {
            Filter();
            await Switch(Path.Combine(root, "off"));
            await Record(Path.Combine(root, "on"));
            Rotate(Path.Combine(root, "large"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        Console.WriteLine("PASS event-log");
        return 0;
    }

    private static void Filter()
    {
        void Same(string text, string expected) => Check(EventLog.Filter(text) == expected, $"filter gave {EventLog.Filter(text)} for {text}");
        Same("Sequence contains no elements", "Sequence contains no elements");
        Same("reading " + Japanese + " failed", "reading [7] failed");
        Same("KeyError: '" + Thai + " ok'", "KeyError: [13]");
        Same(@"text \u307e\u3060 and \U00020b9f and \xe3\x81 and %E3%81%BE end", "text [12] and [10] and [8] and [9] end");
        Same("title \"Some page title\" is gone", "title [17] is gone");
        Same("an open \"quote never ends", "an open [17]");
        Same("it's the worker's own words", "it's the worker's own words");
        Same("from https://example.org/chapter/12?x=1 now", "from [34] now");
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Same("at " + home + @"\app\x.cs and " + home.Replace('\\', '/') + "/y", @"at ~\app\x.cs and ~/y");
        Check(EventLog.Filter(new string('a', 900)).Length == 500, "a long value was not cut");
    }

    private static async Task Switch(string directory)
    {
        Environment.SetEnvironmentVariable(EventLog.Switch, "0");
        EventLog.Open(directory);
        Check(EventLog.Write("app", "x", (Func<object?>)(() => throw new InvalidOperationException("called while off"))) > DateTime.UtcNow.AddMinutes(-1), "the stamp is missing while off");
        // The message about a stopped worker does not depend on the log.
        Check(await EventLog.ForwardAsync("ocr", Lines("Traceback", "ValueError")) == "Traceback\nValueError", "the worker's last lines were lost while off");
        EventLog.Close();
        Check(!Directory.Exists(directory) && EventLog.FilePath is null, "the off switch still wrote");
        Environment.SetEnvironmentVariable(EventLog.Switch, null);
    }

    private static async Task Record(string directory)
    {
        EventLog.Open(directory);
        string path = EventLog.FilePath ?? throw new InvalidOperationException("the log did not open");
        EventLog.BeginSession();
        async Task Pass(int gen)
        {
            EventLog.BeginPass(gen);
            EventLog.Write("app", "pass.start");
            await Task.Yield();
            EventLog.Write("app", "pass.end", new { outcome = "ready" }, ms: 12.3456, id: 7, passage: "ab12");
        }
        await Task.WhenAll(Pass(41), Pass(42));
        EventLog.Write("app", "outside");
        EventLog.WriteFault("pass", new InvalidOperationException("no caption for " + Japanese));
        EventLog.Write("app", "cycle", new { self = new Loop() });
        string tail = await EventLog.ForwardAsync("ocr", Lines(
            "{\"id\":17,\"gen\":42,\"pass\":9,\"ev\":\"t\",\"stage\":\"generate\",\"ms\":485.5,\"passage\":\"cd34\",\"tokens\":31}",
            "{\"ev\":\"llama\",\"text\":\"slot 0 \u0e01\u0e32\"}", "{\"other\":1}", "Error reading " + Japanese));
        Check(tail == "{\"other\":1}\nError reading " + Japanese, "the pump kept the wrong lines: " + tail);
        EventLog.Close();
        EventLog.Write("app", "after close");

        byte[] bytes = File.ReadAllBytes(path);
        Check(bytes.All(value => value < 128), "the log holds a non-ASCII character");
        var lines = Encoding.ASCII.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(text => JsonDocument.Parse(text).RootElement).ToArray();
        JsonElement One(string ev) => lines.Single(line => line.GetProperty("ev").GetString() == ev);
        var passes = lines.Where(line => line.GetProperty("ev").GetString()!.StartsWith("pass.")).GroupBy(line => line.GetProperty("gen").GetInt32()).ToArray();
        Check(passes.Length == 2 && passes.All(pass => pass.Count() == 2 && pass.Select(line => line.GetProperty("pass").GetInt32()).Distinct().Count() == 1),
            "two passes at once were not told apart");
        Check(!One("outside").TryGetProperty("pass", out _), "an event outside a pass was given one");
        Check(lines.First(line => line.GetProperty("ev").GetString() == "pass.end") is var end && end.GetProperty("ms").GetDouble() == 12.346
            && end.GetProperty("id").GetInt64() == 7 && end.GetProperty("passage").GetString() == "ab12" && end.GetProperty("session").GetInt32() == 1, "a field was lost");
        Check(One("fault").GetProperty("err").GetProperty("message").GetString() == "no caption for [7]", "a fault message was not filtered");
        Check(One("cycle").GetProperty("data").TryGetProperty("unwritable", out _), "a value that cannot be written ended the log");
        var generate = One("worker.generate");
        Check(generate.GetProperty("src").GetString() == "ocr" && generate.GetProperty("gen").GetInt32() == 42 && generate.GetProperty("pass").GetInt32() == 9
            && generate.GetProperty("id").GetInt64() == 17 && generate.GetProperty("ms").GetDouble() == 485.5
            && generate.GetProperty("data").GetProperty("tokens").GetInt32() == 31, "worker timing was not carried over");
        Check(lines.Any(line => line.GetProperty("src").GetString() == "llama" && line.GetProperty("data").GetProperty("text").GetString() == "slot 0 [2]"), "a llama-server line was lost");
        Check(One("log.cost").GetProperty("data").GetProperty("dropped").GetInt64() == 0, "an event was dropped");
        Check(lines.Select(line => line.GetProperty("seq").GetInt64()).Distinct().Count() == lines.Length && lines.All(line => line.GetProperty("ev").GetString() != "after close"), "the sequence is wrong");
    }

    private static void Rotate(string directory)
    {
        Directory.CreateDirectory(directory);
        for (int i = 0; i < 130; i++) File.WriteAllText(Path.Combine(directory, $"session-20200101T{i:D9}Z-1.jsonl"), "{}\n");
        EventLog.Open(directory);
        string first = EventLog.FilePath!, filler = new('x', 480);
        int Parts() => Directory.GetFiles(directory, Path.GetFileNameWithoutExtension(first) + "*").Length;
        for (int i = 0; i < 60_000; i++) EventLog.Write("app", "fill", new { filler });
        // On a busy computer the writer needs longer for this much than Close waits.
        for (int tries = 0; tries < 300 && Parts() < 2; tries++) Thread.Sleep(100);
        EventLog.Close();
        var files = new DirectoryInfo(directory).GetFiles();
        Check(files.Length <= 100, $"{files.Length} files were kept");
        Check(Parts() == 2, "a full file was not continued in a second one");
        Check(files.All(file => file.Length < 40 << 20), "a file grew past its limit");
    }

    private static StreamReader Lines(params string[] lines) => new(new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    private static void Check(bool condition, string failure) { if (!condition) throw new InvalidOperationException(failure); }
    private sealed class Loop { public Loop Self => this; }
}
