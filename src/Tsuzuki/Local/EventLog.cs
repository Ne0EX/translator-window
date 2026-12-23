using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Tsuzuki.Local;

/// <summary>The program's own record, always on and only on this computer: what ran, for which page, how long, and what
/// failed. It never holds page content (docs/plans/pipeline/run-structure.md, section 4.10, invariant Q13).</summary>
internal sealed class EventLog
{
    internal enum Level { Debug, Info, Warn, Error, Fatal }
    /// <summary>The page generation and the pass an event belongs to. It follows the async flow, so a late reply keeps the
    /// pass that asked for it. <paramref name="Requests"/> also gets every stage of the worker requests made meanwhile.</summary>
    internal sealed record Scope(int Gen, int Pass, Action<string, object?>? Requests = null);
    private readonly record struct Entry(double T, DateTime Utc, long Seq, Level Level, string Src, string Ev, int Session,
        Scope? Scope, long? Id, string? Passage, double? Ms, object? Data, Exception? Error);

    /// <summary>Set this variable to 0 to turn the log off, for measuring what the log itself costs. The app sets it for its
    /// workers: they write timing lines to stderr only when it is 1, because only then does someone read them.</summary>
    internal const string Switch = "TSUZUKI_EVENT_LOG";
    private const int RotateBytes = 32 * 1024 * 1024, KeptFiles = 100, DebugBacklog = 8192, TextLimit = 500;
    private static readonly AsyncLocal<Scope?> context = new();
    private static readonly string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    // Page text reaches a string value only through exception messages and worker lines: as itself, escaped, or quoted.
    private static readonly Regex content = new("""
        (?:[^\x00-\x7F]|\\+u[0-9A-Fa-f]{4}|\\+U[0-9A-Fa-f]{8}|\\+x[0-9A-Fa-f]{2}|%[89A-Fa-f][0-9A-Fa-f])+
        |\bhttps?://\S+
        |"[^"]*(?:"|$)
        |(?<!\w)'(?:[^']|'(?=\w))*(?:'|$)
        """, RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);
    private static EventLog? current;
    private static int session, passes;

    private readonly Channel<Entry> entries = Channel.CreateUnbounded<Entry>();
    private readonly ArrayBufferWriter<byte> line = new();
    private readonly Utf8JsonWriter json;
    private readonly long opened = Stopwatch.GetTimestamp();
    private readonly string directory, stem;
    private readonly Task writer;
    private FileStream file;
    private int part;
    private long sequence, dropped, producerTicks, writerTicks;

    private EventLog(string directory)
    {
        this.directory = directory;
        stem = $"session-{DateTime.UtcNow:yyyyMMdd'T'HHmmssfff'Z'}-{Environment.ProcessId}";
        json = new(line, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        file = NextFile();
        writer = Task.Run(DrainAsync);
    }

    internal static Scope? Context => context.Value;
    /// <summary>The file being written, or null while the log is off.</summary>
    internal static string? FilePath => current?.file.Name;
    internal static string WorkerSwitch => current is null ? "0" : "1";

    /// <summary>Starts the log in <paramref name="directory"/>. A log that cannot be written never stops the program.</summary>
    internal static void Open(string directory)
    {
        if (current is not null || Environment.GetEnvironmentVariable(Switch) == "0") return;
        try { current = new EventLog(Directory.CreateDirectory(directory).FullName); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Trace.TraceWarning("The event log is off: {0}", error.Message); }
        Write("app", "log.open", new { version = typeof(EventLog).Assembly.GetName().Version?.ToString(), processId = Environment.ProcessId });
    }

    /// <summary>Writes what is queued and stops, waiting at most two seconds.</summary>
    internal static void Close()
    {
        WriteCost();
        if (Interlocked.Exchange(ref current, null) is not { } log) return;
        log.entries.Writer.TryComplete();
        Task.WaitAny(new[] { log.writer }, 2000);
    }

    /// <summary>Counts a reading session, from Start to Stop.</summary>
    internal static void BeginSession() => Interlocked.Increment(ref session);

    /// <summary>Makes a new pass the owner of everything the calling async flow writes from here on.</summary>
    internal static void BeginPass(int gen, Action<string, object?>? requests = null)
        => context.Value = new(gen, Interlocked.Increment(ref passes), requests);

    /// <summary>Hands one event to the writer and returns its stamp. Never throws. <paramref name="data"/> must not change
    /// afterwards; a <see cref="Func{T}"/> of object is called only while the log is on, and its time counts as the log's cost.</summary>
    internal static DateTime Write(string src, string ev, object? data = null, double? ms = null, long? id = null,
        string? passage = null, Level level = Level.Info, Exception? error = null, Scope? scope = null)
    {
        long begin = Stopwatch.GetTimestamp();
        var utc = DateTime.UtcNow;
        if (current is not { } log) return utc;
        // Only detail is ever dropped: a flood of it must not cost the events that explain the flood.
        if (level == Level.Debug && log.entries.Reader.Count >= DebugBacklog) Interlocked.Increment(ref log.dropped);
        else
        {
            if (data is Func<object?> make)
                try { data = make(); }
                catch (Exception unwritable) { data = Unwritable(unwritable); }
            log.entries.Writer.TryWrite(new(Stopwatch.GetElapsedTime(log.opened, begin).TotalMilliseconds, utc,
                Interlocked.Increment(ref log.sequence), level, src, ev, Volatile.Read(ref session), scope ?? context.Value, id, passage, ms, data, error));
        }
        Interlocked.Add(ref log.producerTicks, Stopwatch.GetTimestamp() - begin);
        return utc;
    }

    private static object Unwritable(Exception error) => new { unwritable = error.GetType().Name };

    internal static void WriteFault(string faultClass, Exception error, Level level = Level.Error, long? id = null, Scope? scope = null)
        => Write("app", "fault", new { @class = faultClass, code = (error as WorkerException)?.Code }, id: id, level: level, error: error, scope: scope);

    /// <summary>What the log has cost so far. Neither time may pass 1% of the time the passes take.</summary>
    internal static void WriteCost()
    {
        if (current is not { } log) return;
        static double Ms(ref long ticks) => Volatile.Read(ref ticks) * 1000d / Stopwatch.Frequency;
        Write("app", "log.cost", new { events = Volatile.Read(ref log.sequence), dropped = Volatile.Read(ref log.dropped),
            writerMs = Ms(ref log.writerTicks), producerMs = Ms(ref log.producerTicks) });
    }

    /// <summary>Forwards a worker's stderr as its lines arrive, until the worker ends. Returns the last lines that were not
    /// telemetry, for the message shown when a worker stops.</summary>
    internal static async Task<string> ForwardAsync(string src, StreamReader errors)
    {
        context.Value = null;   // the pass that started the worker does not own what the worker says later
        var tail = new Queue<string>();
        while (await errors.ReadLineAsync().ConfigureAwait(false) is { } text)
        {
            if (Telemetry(src, text)) continue;
            Write(src, "worker.line", new { text }, level: Level.Debug);
            tail.Enqueue(text);
            if (tail.Count > 100) tail.Dequeue();
        }
        return string.Join('\n', tail);
    }

    // {"id":17,"gen":42,"pass":7,"ev":"t","stage":"generate","ms":485,"passage":"…", further numbers and names}
    private static bool Telemetry(string src, string text)
    {
        if (!text.StartsWith('{')) return false;
        try
        {
            using var document = JsonDocument.Parse(text);
            var fields = document.RootElement.EnumerateObject().ToDictionary(field => field.Name, field => field.Value.Clone());
            string? Text(string name) => fields.Remove(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            double? Number(string name) => fields.Remove(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
            string? kind = Text("ev");
            if (kind == "llama") { Write("llama", "worker.line", new { text = Text("text") }, level: Level.Debug); return true; }
            if (kind != "t" || Text("stage") is not { } stage) return false;
            Write(src, "worker." + stage, id: (long?)Number("id"), ms: Number("ms"), passage: Text("passage"),
                scope: Number("pass") is { } pass ? new((int)(Number("gen") ?? 0), (int)pass) : null, data: fields.Count == 0 ? null : fields);
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException) { return false; }
    }

    /// <summary>Removes page content from a string: each run of non-ASCII or escaped characters, each quoted span and each
    /// address becomes its length, and the user's folder becomes "~".
    /// shortcut: unquoted Latin page text passes, filter by the recognised text itself once English pages are supported.</summary>
    internal static string Filter(string value)
    {
        if (home.Length > 3)
            value = value.Replace(home, "~", StringComparison.OrdinalIgnoreCase)
                .Replace(home.Replace('\\', '/'), "~", StringComparison.OrdinalIgnoreCase);
        value = content.Replace(value, match => $"[{match.Length}]");
        return value.Length <= TextLimit ? value : value[..TextLimit];
    }

    private async Task DrainAsync()
    {
        try
        {
            while (await entries.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                long begin = Stopwatch.GetTimestamp();
                while (entries.Reader.TryRead(out var entry))
                {
                    Append(entry);
                    if (file.Position >= RotateBytes) { file.Dispose(); file = NextFile(); }
                }
                file.Flush();   // every batch, so a crash loses nothing that was handed over
                Interlocked.Add(ref writerTicks, Stopwatch.GetTimestamp() - begin);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Interlocked.CompareExchange(ref current, null, this);
            Trace.TraceWarning("The event log stopped: {0}", error.Message);
        }
        finally { file.Dispose(); }
    }

    private FileStream NextFile()
    {
        // The names start with the time, so name order is age order.
        foreach (var old in Directory.GetFiles(directory, "session-*.jsonl").OrderDescending(StringComparer.Ordinal).Skip(KeptFiles - 1))
            try { File.Delete(old); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.TraceWarning("An old event log stays: {0}", error.Message); }
        return new(Path.Combine(directory, stem + (part++ == 0 ? "" : $".{part}") + ".jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    private void Append(Entry entry)
    {
        JsonElement? data = null;
        try { if (entry.Data is not null) data = JsonSerializer.SerializeToElement(entry.Data); }
        catch (Exception error) { data = JsonSerializer.SerializeToElement(Unwritable(error)); }   // one bad value must not end the log
        line.ResetWrittenCount();
        json.Reset();
        json.WriteStartObject();
        json.WriteNumber("t", Math.Round(entry.T, 3));
        json.WriteString("utc", entry.Utc);
        json.WriteNumber("seq", entry.Seq);
        json.WriteString("lvl", entry.Level.ToString().ToLowerInvariant());
        json.WriteString("src", entry.Src);
        json.WriteString("ev", Filter(entry.Ev));
        json.WriteNumber("session", entry.Session);
        if (entry.Scope is { } scope) { json.WriteNumber("gen", scope.Gen); json.WriteNumber("pass", scope.Pass); }
        if (entry.Id is { } id) json.WriteNumber("id", id);
        if (entry.Passage is { } passage) json.WriteString("passage", Filter(passage));
        if (entry.Ms is { } ms) json.WriteNumber("ms", Math.Round(ms, 3));
        if (data is { } value) { json.WritePropertyName("data"); WriteFiltered(value); }
        if (entry.Error is { } fault)
        {
            json.WriteStartObject("err");
            json.WriteString("code", fault.GetType().Name);
            json.WriteString("message", Filter(fault.Message));
            json.WriteStartArray("frames");
            foreach (string frame in (fault.StackTrace ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(8))
                json.WriteStringValue(Filter(frame));
            json.WriteEndArray();
            json.WriteEndObject();
        }
        json.WriteEndObject();
        json.Flush();
        file.Write(line.WrittenSpan);
        file.WriteByte((byte)'\n');
    }

    private void WriteFiltered(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                json.WriteStartObject();
                foreach (var field in value.EnumerateObject()) { json.WritePropertyName(Filter(field.Name)); WriteFiltered(field.Value); }
                json.WriteEndObject();
                break;
            case JsonValueKind.Array:
                json.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteFiltered(item);
                json.WriteEndArray();
                break;
            case JsonValueKind.String: json.WriteStringValue(Filter(value.GetString()!)); break;
            default: value.WriteTo(json); break;
        }
    }
}
