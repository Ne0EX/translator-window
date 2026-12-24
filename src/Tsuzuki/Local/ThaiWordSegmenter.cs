using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Tsuzuki.Local;

// Thai word boundaries from OpenThai2.0-LATTE-WordSeg-Lite (iApp, model CC BY-SA 4.0, runtime Apache-2.0), ported from
// its Python runtime 0.1.2. One network pass gives three nested units: long (compounds whole), short (words) and minimal
// (morphemes). Line breaking uses them as tiers; without the assets or ONNX Runtime every caller keeps its old behaviour.
internal static class ThaiWordSegmenter
{
    // The tier of a line break before a UTF-16 index: between long units, inside a compound, inside a word, inside a morpheme.
    internal const byte LongBoundary = 0, InsideCompound = 1, InsideWord = 2, InsideMorpheme = 3;
    internal static readonly string[] Units = ["long", "short", "minimal"];

    private const int NClasses = 13, MaxWordLength = 16;
    // shortcut: captions are short; longer lines skip segmentation instead of porting the runtime's windowing.
    private const int MaxLine = 2000;
    private static readonly int[] LengthBucket = [0, 0, 0, 1, 2, 3, 3, 4, 4, 4, 5, 5, 5, 5, 5, 5, 5];

    private sealed record Model(InferenceSession Session, Func<int, long> Id, HashSet<string>[] Lexicon);
    private static readonly Lazy<Model?> Loaded = new(Load);
    private static readonly ConcurrentDictionary<string, byte[]?> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, HashSet<int>> MinimalCuts = new(StringComparer.Ordinal);

    internal static bool Available => Loaded.Value is not null;
    internal static string? LoadFailure { get; private set; }

    private static Model? Load()
    {
        try
        {
            string folder = Path.Combine(AppContext.BaseDirectory, "latte");
            var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
            var session = new InferenceSession(Path.Combine(folder, "model.int8.onnx"), options);
            var classes = new byte[0x110000];
            var runs = File.ReadAllLines(Path.Combine(folder, "charclass-runs.txt"))
                .Select(line => line.Split(' ')).Select(part => (Start: Convert.ToInt32(part[0], 16), Class: byte.Parse(part[1]))).ToArray();
            for (int r = 0; r < runs.Length; r++)
                Array.Fill(classes, runs[r].Class, runs[r].Start, (r + 1 < runs.Length ? runs[r + 1].Start : classes.Length) - runs[r].Start);
            var ids = classes.Select(value => (long)value).ToArray();
            string[] vocab = JsonSerializer.Deserialize<string[]>(session.ModelMetadata.CustomMetadataMap["vocab"])
                ?? throw new InvalidDataException("LATTE vocabulary is missing.");
            for (int index = 0; index < vocab.Length; index++) ids[Rune.GetRuneAt(vocab[index], 0).Value] = NClasses + index;
            var lexicon = Enumerable.Range(0, MaxWordLength + 1).Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToArray();
            using (var reader = new StreamReader(new GZipStream(File.OpenRead(Path.Combine(folder, "lexicon.txt.gz")), CompressionMode.Decompress), Encoding.UTF8))
                while (reader.ReadLine() is { } word)
                    if (Runes(word) is { Length: >= 2 and <= MaxWordLength } runes && !word.Any(char.IsWhiteSpace))
                        lexicon[runes.Length].Add(word);
            return new Model(session, code => ids[code], lexicon);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OnnxRuntimeException
            or DllNotFoundException or TypeInitializationException or InvalidDataException or JsonException or KeyNotFoundException
            or FormatException or ArgumentException)
        {
            EventLog.WriteFault("slow", exception);
            LoadFailure = exception.GetType().Name + ": " + exception.Message;
            return null;
        }
    }

    private static int[] Runes(string value) => value.EnumerateRunes().Select(rune => rune.Value).ToArray();

    // Tier of a break before each UTF-16 index of value (index 0 and value.Length are unused), or null without the model.
    internal static byte[]? Tiers(string value)
    {
        if (Loaded.Value is not { } model || value.Length == 0) return null;
        if (Cache.TryGetValue(value, out var cached)) return cached;
        var cuts = Units.Select(unit => Cuts(model, value, unit)).ToArray();
        byte[]? tiers = null;
        if (cuts.All(cut => cut is not null))
        {
            tiers = new byte[value.Length + 1];
            for (int at = 1; at < value.Length; at++)
                tiers[at] = cuts[0]!.Contains(at) ? LongBoundary : cuts[1]!.Contains(at) ? InsideCompound
                    : cuts[2]!.Contains(at) ? InsideWord : InsideMorpheme;
        }
        if (Cache.Count > 4096) { Cache.Clear(); MinimalCuts.Clear(); }
        if (tiers is not null) MinimalCuts[value] = cuts[2]!;
        return Cache[value] = tiers;
    }

    // The letters between the first and last letter form one minimal LATTE unit (a title, name or sound like โคชิกิ);
    // punctuation around them does not count, since it shifts the coarser units (โอ|ฮายโย!!) but not the minimal one.
    internal static bool OneMorpheme(string value)
    {
        if (Tiers(value) is null || !MinimalCuts.TryGetValue(value, out var cuts)) return false;
        int first = 0, last = value.Length;
        while (first < last && !char.IsLetter(value[first])) first++;
        while (last > first && !char.IsLetterOrDigit(value[last - 1])
               && CharUnicodeInfo.GetUnicodeCategory(value[last - 1]) != UnicodeCategory.NonSpacingMark) last--;
        // A dictionary word is no such label: its syllables are not read off its spelling (จักรพรรดิ is not จัก|รพรร|ดิ).
        return last - first >= 2 && !cuts.Any(at => at > first && at < last) && !SubtitleLayout.DictionaryWord(value[first..last]);
    }

    // The runtime's tokenize(text, unit), as tokens (fixture checks).
    internal static string[]? Tokens(string value, string unit)
    {
        if (Loaded.Value is not { } model) return null;
        if (Cuts(model, value, unit) is not { } cuts) return null;
        var bounds = cuts.Where(at => at > 0 && at < value.Length).Order().Prepend(0).Append(value.Length).ToArray();
        return bounds.Zip(bounds.Skip(1)).Where(pair => pair.Second > pair.First).Select(pair => value[pair.First..pair.Second]).ToArray();
    }

    // UTF-16 indices where a token of this unit starts, whitespace splitting as in the runtime.
    private static HashSet<int>? Cuts(Model model, string text, string unit)
    {
        int level = Array.IndexOf(Units, unit);
        var cuts = new HashSet<int>();
        // (UTF-16 index, code point) of every rune; lines split on LF like the runtime.
        var runes = new List<(int At, int Code)>();
        for (int at = 0; at < text.Length;)
        {
            var rune = Rune.GetRuneAt(text, at);
            runes.Add((at, rune.Value));
            at += rune.Utf16SequenceLength;
        }
        foreach (var line in Split(runes))
        {
            var kept = line.Where(item => !Rune.IsWhiteSpace(new Rune(item.Code))).ToArray();
            if (kept.Length == 0) continue;
            if (kept.Length > MaxLine) return null;
            var starts = Starts(model, kept.Select(item => item.Code).ToArray(), level);
            for (int i = 1; i < kept.Length; i++) if (starts[i]) cuts.Add(kept[i].At);
        }
        cuts.RemoveWhere(at => SameRun(PreviousRune(text, at), Rune.GetRuneAt(text, at)));
        for (int at = 0; at < text.Length; at++)
            if (char.IsWhiteSpace(text[at])) { cuts.Add(at); cuts.Add(at + 1); }
        return cuts;
    }

    private static IEnumerable<List<(int At, int Code)>> Split(List<(int At, int Code)> runes)
    {
        var line = new List<(int At, int Code)>();
        foreach (var item in runes)
            if (item.Code == '\n') { yield return line; line = []; }
            else line.Add(item);
        yield return line;
    }

    private static Rune PreviousRune(string text, int at) =>
        at >= 2 && char.IsSurrogatePair(text[at - 2], text[at - 1]) ? Rune.GetRuneAt(text, at - 2) : new Rune(text[at - 1]);

    // Runs of ASCII letters, or of decimal digits of any script, are never split.
    private static bool SameRun(Rune a, Rune b) =>
        Rune.GetUnicodeCategory(a) == System.Globalization.UnicodeCategory.DecimalDigitNumber
            && Rune.GetUnicodeCategory(b) == System.Globalization.UnicodeCategory.DecimalDigitNumber
        || a.IsAscii && b.IsAscii && Rune.IsLetter(a) && Rune.IsLetter(b);

    internal static bool NoStart(int code) => code is >= 0x0E30 and <= 0x0E3A or 0x0E45 or >= 0x0E47 and <= 0x0E4E;
    private static bool Leading(int code) => code is >= 0x0E40 and <= 0x0E44;

    private static bool[] Starts(Model model, int[] codes, int level)
    {
        int width = codes.Length;
        var ids = new DenseTensor<long>(new[] { 1, width });
        var bits = new DenseTensor<long>(new[] { 1, width });
        for (int i = 0; i < width; i++) ids[0, i] = model.Id(codes[i]);
        var lexicalBits = LexiconBits(model, codes);
        for (int i = 0; i < width; i++) bits[0, i] = lexicalBits[i];
        var lengths = new DenseTensor<int>(new[] { width }, new[] { 1 });
        using var results = model.Session.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor("ids", ids), NamedOnnxValue.CreateFromTensor("bits", bits),
            NamedOnnxValue.CreateFromTensor("lengths", lengths),
        });
        var logits = results.First(result => result.Name == "logits").AsTensor<float>();
        var starts = new bool[width];
        for (int i = 0; i < width; i++)
        {
            // Nested units take every coarser unit's starts; minimal (unnested) follows its own output.
            float score = level == 2 ? logits[0, i, 2] : Enumerable.Range(0, level + 1).Max(k => logits[0, i, k]);
            starts[i] = i == 0 || score >= 0 && !NoStart(codes[i]) && !Leading(codes[i - 1]);
        }
        return starts;
    }

    // 13 dictionary bits per character: a word of each length bucket starts or ends here, or one continues through it.
    private static long[] LexiconBits(Model model, int[] codes)
    {
        int width = codes.Length;
        var bits = new long[width];
        var cover = new int[width + 1];
        var text = string.Concat(codes.Select(code => char.ConvertFromUtf32(code)));
        var offsets = new int[width + 1];
        for (int i = 0; i < width; i++) offsets[i + 1] = offsets[i] + (codes[i] > 0xFFFF ? 2 : 1);
        for (int n = 2; n <= MaxWordLength && n <= width; n++)
        {
            var words = model.Lexicon[n];
            if (words.Count == 0) continue;
            int bucket = LengthBucket[n];
            for (int i = 0; i + n <= width; i++)
            {
                if (!words.Contains(text[offsets[i]..offsets[i + n]])) continue;
                bits[i] |= 1L << bucket;
                bits[i + n - 1] |= 1L << (6 + bucket);
                if (n > 2) { cover[i + 1]++; cover[i + n - 1]--; }
            }
        }
        for (int i = 0, inside = 0; i < width; i++)
            if ((inside += cover[i]) > 0) bits[i] |= 1L << 12;
        return bits;
    }

    // Line-break cost from the tiers of the whole text at a UTF-16 offset: inside a word strongly, inside a compound like
    // the lexicon's compound rule. Inside a morpheme is removed from the break candidates by ThaiWords.
    internal static double BreakCost(string text, int at) =>
        at <= 0 || at >= text.Length || Tiers(text) is not { } tiers ? 0
            : OneMorpheme(text) ? 0 : tiers[at] switch { InsideWord or InsideMorpheme => .9, InsideCompound => .5, _ => 0 };
}
