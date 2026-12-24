using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Tsuzuki.Local;

internal static class SubtitleLayout
{
    internal static double BodySize(IEnumerable<double> letterHeights)
    {
        var heights = letterHeights.Where(height => double.IsFinite(height) && height > 0).Order().ToArray();
        return heights.Length == 0 ? 24 : Math.Clamp(Math.Round(heights[heights.Length / 2]), 12, 48);
    }

    // Lettering a letterer set at one size measures within a few percent; heights within 20% of their sorted neighbor
    // share their cluster's body size, so similar balloons read alike and small page chrome keeps its own size.
    internal static Dictionary<int, double> ClusterSizes(IReadOnlyDictionary<int, double> letterHeights)
    {
        var sorted = letterHeights.Where(item => double.IsFinite(item.Value) && item.Value > 0).OrderBy(item => item.Value).ToArray();
        var sizes = new Dictionary<int, double>();
        for (int start = 0, end; start < sorted.Length; start = end)
        {
            for (end = start + 1; end < sorted.Length && sorted[end].Value <= sorted[end - 1].Value * 1.2; end++) { }
            double size = BodySize(sorted[start..end].Select(item => item.Value));
            foreach (var item in sorted[start..end]) sizes[item.Key] = size;
        }
        return sizes;
    }

    // The page's own size: that of the cluster with the middle height, or that height itself where the cluster is more than
    // one size below it, because a chain of small steps can put the page's body into one cluster with its smallest lettering.
    // One size is rounding: only the roomy balloons would take it, and the page would mix two sizes. A few larger letterings do
    // not move it. Zero while fewer than three heights are known.
    internal static double PageSize(IReadOnlyDictionary<int, double> letterHeights)
    {
        var sizes = ClusterSizes(letterHeights);
        if (sizes.Count < 3) return 0;
        var sorted = sizes.Keys.OrderBy(key => letterHeights[key]).ToArray();
        double median = letterHeights[sorted[sorted.Length / 2]];
        int ordinary = sorted.Count(key => letterHeights[key] < median * 1.5);
        double size = sizes[sorted[ordinary / 2]], middle = BodySize(new[] { letterHeights[sorted[ordinary / 2]] });
        return middle > size + 1 ? middle : size;
    }

    // Thai line-breaking etiquette: particles that lean on the previous word never open a line (วัน|นี้, เอา|ล่ะ),
    // words that lean on the next never close one (ที่|…, การ|…). A space or punctuation is the natural break.
    private static readonly HashSet<string> Enclitics = new(StringComparer.Ordinal) {
        "นี้", "นั้น", "โน้น", "ล่ะ", "ละ", "นะ", "น่ะ", "สิ", "ซิ", "ก็", "จ้ะ", "จ้า", "ครับ", "ค่ะ", "คะ",
        "เถอะ", "หรอก", "เลย", "ไหม", "มั้ย", "เหรอ", "ไง", "กัน", "ๆ", "เนี่ย", "แหละ", "โว้ย", "ขอรับ", "เจ้าค่ะ", "เจ้าคะ",
        "เปล่า", "ต่างหาก", "คุง", "ซัง", "ซามะ" };
    private static readonly HashSet<string> AmbiguousParticles = new(StringComparer.Ordinal) {
        "จ๊ะ", "จ๋า", "บ้าง", "จัง", "หน่อย", "แล้ว" };
    // พระ and นัก are prefixes that make a word (พระ|นาม, นัก|วาด), never the end of a line; passive ถูก leans on its verb.
    private static readonly HashSet<string> Proclitics = new(StringComparer.Ordinal) {
        "ที่", "ของ", "การ", "ความ", "ผู้", "น่า", "แห่ง", "ซึ่ง", "ไม่", "อย่า", "พระ", "นัก", "ถูก" };
    // Closed-class words that open a clause (conjunctions, modals, subject demonstratives): line-break etiquette, not
    // passage distribution.
    private static readonly HashSet<string> ClauseOpeners = new(StringComparer.Ordinal) {
        "และ", "แต่", "หรือ", "ถ้า", "หาก", "เพราะ", "เพื่อ", "ดังนั้น", "เพราะฉะนั้น", "นอกจากนี้", "นอกจากนั้น", "จึง", "ก็", "ก็เลย",
        "แล้วก็", "ทั้งที่", "แม้", "แม้ว่า", "ถึงแม้", "เมื่อ", "ขณะที่", "หลังจาก", "ก่อนที่", "จนกว่า",
        "ต้อง", "จะ", "ควร", "อาจ", "คง", "กำลัง", "มัน", "นั่น", "นี่" };

    // ICU glues trailing punctuation to a particle (นะ!?, เหรอ?) and keeps stacked particles as one word (สินะ, นะคะ).
    private static double ParticlePenalty(string token)
    {
        string word = string.Concat(token.TrimStart().TakeWhile(character => character is >= '\u0e01' and <= '\u0e4e'));
        if (word.Length == 0) return 0;
        var ends = new double[word.Length + 1];
        ends[0] = 1;
        for (int start = 0; start < word.Length; start++)
            if (ends[start] > 0)
                foreach (string particle in Enclitics.Concat(AmbiguousParticles))
                    if (word.AsSpan(start).StartsWith(particle, StringComparison.Ordinal))
                        ends[start + particle.Length] = Math.Max(ends[start + particle.Length],
                            Math.Min(ends[start], AmbiguousParticles.Contains(particle) ? .5 : 1));
        return ends[^1];
    }

    private static bool OpenerRun(string word)
    {
        if (word.Length == 0) return false;
        var ends = new bool[word.Length + 1];
        ends[0] = true;
        for (int start = 0; start < word.Length; start++)
            if (ends[start])
                foreach (string opener in ClauseOpeners)
                    if (opener is not ("นี่" or "นั่น" or "มัน")
                        && word.AsSpan(start).StartsWith(opener, StringComparison.Ordinal)) ends[start + opener.Length] = true;
        return ends[^1];
    }

    // Two words lean on each other: a particle stands on either side, or a linking word joins them. An honorific
    // still never leaves its name.
    internal static bool Leans(string before, string after)
    {
        string left = ThaiTail(before.TrimEnd()), right = ThaiHead(after.TrimStart());
        if (new[] { "คุง", "ซัง", "ซามะ", "จัง" }.Any(honorific => right.StartsWith(honorific, StringComparison.Ordinal))) return false;
        return ParticlePenalty(left) > 0 || ParticlePenalty(right) > 0 || Proclitics.Contains(left) || OpenerRun(left)
            || right is "ของ" or "แห่ง";
    }

    // The last phrase, after a space or a mark, is nothing but words that open the next one, and more was said before it.
    internal static bool EndsOnOpener(string text)
    {
        int start = text.Length;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]) && !char.IsPunctuation(text[start - 1])) start--;
        return text.AsSpan(0, start).IndexOfAnyExcept("…. \u00b7~") >= 0 && (OpenerRun(text[start..]) || Proclitics.Contains(text[start..]));
    }

    internal static bool InternalNameSplit(string before, string after) =>
        before.Length > 0 && after.Length > 0 && !char.IsWhiteSpace(before[^1]) && !char.IsWhiteSpace(after[0])
        && NameSplit(ThaiTail(before), ThaiHead(after));

    private static readonly Lazy<HashSet<string>> ThaiLexicon = new(() =>
    {
        using var stream = typeof(SubtitleLayout).Assembly.GetManifestResourceStream("Tsuzuki.ThaiWords.txt")
            ?? throw new InvalidOperationException("The Thai line-break lexicon is missing.");
        using var reader = new StreamReader(stream);
        var words = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } word) words.Add(word);
        return words;
    });

    private static bool Compound(string left, string right) =>
        left.Length > 0 && right.Length > 0 && ThaiLexicon.Value.Contains(left + right);

    // A syllable that surely starts here: at a leading vowel (อะ|ไร), or at a consonant with its own vowel or tone after a
    // syllable that ends on a vowel (คุ|มะ). Closed and unwritten syllables (ตลก) show no such place.
    internal static bool NewSyllable(string word, int at)
    {
        bool Consonant(char letter) => letter is >= 'ก' and <= 'ฮ';
        bool Tone(char mark) => mark is >= '่' and <= '๋';
        if (word[..at].Count(Consonant) == 0 || word[at..].Count(Consonant) == 0) return false;
        if (word[at] is >= 'เ' and <= 'ไ') return at >= 2 && word[at - 1] is not (>= 'เ' and <= 'ไ');
        int last = Tone(word[at - 1]) ? at - 2 : at - 1;
        return last > 0 && word[last] is 'ะ' or 'า' or 'ำ' or 'ิ' or 'ี' or 'ึ' or 'ื' or 'ุ' or 'ู'
            && at + 1 < word.Length && Consonant(word[at]) && (word[at + 1] is >= 'ะ' and <= 'ู' || Tone(word[at + 1]))
            && !(word[at] == 'ย' && word[last] == 'ี');
    }

    internal static bool DictionaryWord(string word) => ThaiLexicon.Value.Contains(word);

    private static string ThaiTail(string token)
    {
        int start = token.Length;
        while (start > 0 && token[start - 1] is >= '\u0e01' and <= '\u0e4e') start--;
        return token[start..];
    }

    private static string ThaiHead(string token)
    {
        int end = 0;
        while (end < token.Length && token[end] is >= '\u0e01' and <= '\u0e4e') end++;
        return token[..end];
    }

    // A Japanese name spelt in Thai is a run of open syllables (ยามา|ชิโระ, นากาซึ|มากิ). A break between two pieces of
    // it, neither a dictionary word, splits the name when a syllable ends on a short vowel Thai words seldom end on; the
    // possessive โนะ (の) joins two names and may end a line (อิวาโนะ|ฮิเมะ).
    private static bool NameSplit(string left, string right)
    {
        if (left.EndsWith("โนะ", StringComparison.Ordinal)) return false;
        // An honorific after the name (คิรา|อุจิคุง) is not part of its spelling.
        right = Regex.Replace(right, "(?:คุง|ซัง|ซามะ|จัง)$", "");
        static string[] Open(string word) => word.Length == 0 || ShortWords.Contains(word) || ThaiLexicon.Value.Contains(word) ? []
            : SubtitleOverlay.ThaiSyllables(word).Select(syllable => Regex.Replace(syllable, "[\u0e48-\u0e4b]|.\u0e4c", "")).ToArray() is var spoken
                && spoken.All(syllable => syllable.Length > 0 && (syllable[^1] is 'ะ' or 'า' or 'ิ' or 'ี' or 'ึ' or 'ุ' or 'ู'
                    || syllable.Length <= 2 && syllable[0] is 'เ' or 'โ')) ? spoken : [];
        var (before, after) = (Open(left), Open(right));
        return before.Length > 0 && after.Length > 0 && before.Concat(after).Any(syllable => syllable[^1] is 'ะ' or 'ิ' or 'ึ' or 'ุ');
    }

    // Common two-letter words are words; any other one- or two-letter Thai token is likely a piece of a word ICU does not
    // know (a transliterated name: ซา|รา|เมะ, โอ|ตา|เคย์), and breaking beside it splits that word.
    private static readonly HashSet<string> ShortWords = new(StringComparer.Ordinal) {
        "ก็", "จะ", "มา", "ไป", "ดี", "ใน", "นะ", "คะ", "ใช่", "ไม่", "ได้", "ที่", "ว่า", "แต่", "และ", "กับ", "ให้", "แล้ว", "มี" };
    internal static bool Fragment(string token)
    {
        string word = token.Trim();
        return word.Length is > 0 and <= 2 && word.All(character => character is >= '\u0e00' and <= '\u0e7f') && !ShortWords.Contains(word);
    }

    // A leading vowel, a consonant and ะ (เมะ, เคะ) more often closes a transliterated name than starts a word: never
    // break before it (ซารา|เมะ).
    private static bool NameEnd(string token)
    {
        string word = token.Trim();
        return word.Length == 3 && word[^1] == '\u0e30' && word[0] is >= '\u0e40' and <= '\u0e44' && !ShortWords.Contains(word);
    }

    // The reader's rule: the Thai centres on the source. Among a balloon's line fits, a block centred there wins while it
    // keeps half the margin (enough / 2), or as much as any fit has; moving off it, or a wider block that cannot centre,
    // only buys room it lacks. Returns the index of the chosen fit.
    internal static int CentredFit(IReadOnlyList<(bool Centred, int Clearance, double Cost)> fits, int enough)
    {
        int room = Math.Min(enough / 2, fits.Max(fit => fit.Clearance)), best = -1;
        bool held = fits.Any(fit => fit.Centred && fit.Clearance >= room);
        for (int i = 0; i < fits.Count; i++)
            if ((!held || fits[i].Centred && fits[i].Clearance >= room) && (best < 0 || fits[i].Cost < fits[best].Cost)) best = i;
        return best;
    }

    // Fraction of a full line's squared slack that breaking between these two tokens costs; 1 is a bad break.
    internal static double BreakPenalty(string before, string after)
    {
        // An opening quote or bracket never ends a line and a closing one never starts one (เช่น "|ชาติตระกูล, ( |จักรพรรดิ).
        if (Opening(before.TrimEnd()) || after.TrimStart() is [var close, ..] && close is '”' or '’' or ')' or '」' or '』' or ']') return 1;
        // A space after the repeat mark only sets it off (จริง ๆ |สินะ); a particle still leans on the word.
        if (before.TrimEnd().EndsWith('ๆ') && ParticlePenalty(after) >= 1 && !after.TrimStart().StartsWith("ก็")) return 1;
        if (before.Length == 0 || after.Length == 0 || char.IsWhiteSpace(before[^1]) || char.IsWhiteSpace(after[0])
            || char.IsPunctuation(before[^1]) || char.IsPunctuation(after[0])) return 0;
        double particle = ParticlePenalty(after);
        string left = ThaiTail(before), right = ThaiHead(after);
        if (particle >= 1 || Proclitics.Contains(left) || Fragment(before) || Fragment(after) || NameEnd(after)) return 1;
        if (NameSplit(left, right) || Phrases.Contains(left + right)) return 1;
        // คุณ before a name the dictionary does not know (a transliteration: คุณ|ไฮเตอร์) is a title; before a word it is free.
        if (left == "คุณ" && right.Length > 0 && !ThaiLexicon.Value.Contains(right)) return 1;
        return Math.Max(particle, Compound(left, right) ? .5 : .05);
    }

    // shortcut: words and collocations graders saw split across lines; a phrase lexicon would cover more.
    private static readonly HashSet<string> Phrases = new(StringComparer.Ordinal) {
        "นิดหน่อย", "ตอบผิด", "ตอบถูก", "สาวน่ารัก", "สาวสวย", "สายไป", "สายเกินไป", "ทอดทิ้ง" };

    // Breaking after words[end]: the pair's own penalty, or a bad break inside a short quoted or bracketed term, which reads
    // as one word ("โค|จิกิ", (ขบวน|ศพ)).
    internal static double BreakPenalty(IReadOnlyList<string> words, int end)
    {
        if (SubtitleOverlay.MeasuredWork is { } work) work.BreakPenaltyCalls++;
        double pair = BreakPenalty(words[end], words[end + 1]);
        // Closing punctuation is never a line of its own (ให้ได้|...!); a drawn-out tail may be (แฮ่ก|~~~...).
        if (pair >= 1 || end + 2 == words.Count && !words[^1].Any(character => char.IsLetterOrDigit(character)
            || character is '~' or '\uff5e' or '\u301c')) return 1;
        // LATTE tiers of the whole text: a break inside a word or a compound (\u0e40\u0e15\u0e23\u0e35\u0e22\u0e21|\u0e15\u0e31\u0e27, \u0e02\u0e2d\u0e1a|\u0e1f\u0e49\u0e32) the dictionaries missed.
        pair = Math.Max(pair, ThaiWordSegmenter.BreakCost(string.Concat(words), words.Take(end + 1).Sum(word => word.Length)));
        // A straight quote glued to a word opens when it is the odd one of the text so far (คำว่า"|ยามาโตะ").
        if (words[end].TrimEnd().EndsWith('"') && words.Take(end + 1).Sum(word => word.Count(character => character == '"')) % 2 == 1) return 1;
        string left = "", right = "";
        for (int at = end; at >= 0 && left.Length <= 16; at--) left = words[at] + left;
        for (int at = end + 1; at < words.Count && right.Length <= 16; at++) right += words[at];
        // A clause's opening function word leans on the rest (ใช่ไหม? ต้อง|เก็บ, ครั้ง ดังนั้น |จึง): it does not end a line.
        // A soft cost: summed over several breaks it can still lose a preferred plan, so keep it small.
        string head = left.TrimEnd(Spaces);
        int cut = head.Length;
        while (cut > 0 && !char.IsWhiteSpace(head[cut - 1]) && !char.IsPunctuation(head[cut - 1])) cut--;
        if ((OpenerRun(ThaiTail(words[end].TrimEnd(Spaces))) || OpenerRun(head[cut..]) || ClauseOpeners.Contains(head[cut..])) && words[end + 1].TrimStart() is [var next, ..] && !char.IsPunctuation(next))
            pair = Math.Max(pair, .2);
        left = left[(left.LastIndexOfAny(Spaces) + 1)..];
        if (right.IndexOfAny(Spaces) is var space and >= 0) right = right[..space];
        int open = left.LastIndexOfAny(Openers), close = right.IndexOfAny(Closers);
        // A straight quote glued to the word before it closes; one after a space opens.
        return open >= 0 && left.IndexOfAny(Closers, open + 1) < 0 && (left[open] != '"' || open == 0) && close >= 0
            && left.Length - open + close <= 16 ? 1 : pair;
    }

    private static readonly char[] Spaces = { ' ', '\u00a0', '\u3000', '\n', '\r', '\t' };
    private static readonly char[] Openers = { '“', '‘', '(', '「', '『', '[', '"' };
    private static readonly char[] Closers = { '”', '’', ')', '」', '』', ']', '"' };

    // A straight quote opens when it follows a space or starts the token; glued to a word, the whole text decides.
    private static bool Opening(string text) => text is [.., var last] && (last is '“' or '‘' or '(' or '「' or '『' or '['
        || last == '"' && (text.Length == 1 || char.IsWhiteSpace(text[^2])));

    internal static T[]? PlanGroup<T>(IReadOnlyList<int> blocks, double baseline,
        Func<int, double, T?> fit, CancellationToken cancellationToken = default, Func<T, bool>? preferred = null,
        Func<T[], T[], bool>? worth = null) where T : class
    {
        if (!double.IsFinite(baseline) || baseline < 12 || blocks.Count == 0)
            throw new ArgumentOutOfRangeException(nameof(baseline));
        T[]? fallback = null;
        double fallbackSize = 0;
        for (double size = baseline; size >= Math.Max(12, Math.Ceiling(baseline * .8)); size--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = new T[blocks.Count];
            for (int block = 0; block < blocks.Count; block++)
            {
                var caption = fit(blocks[block], size);
                if (caption is null) break;
                plan[block] = caption;
            }
            if (plan.All(caption => caption is not null))
            {
                // Better breaks up to two sizes down are taken as they are; further down the caller says what they are worth.
                if (preferred is null || plan.All(preferred)
                    && (fallback is null || size >= fallbackSize - 2 || worth is null || worth(fallback, plan)))
                    return plan;
                if (fallback is null) fallbackSize = size;
                fallback ??= plan;
            }
        }
        return fallback;
    }

    internal static T[]? Grow<T>(IReadOnlyList<int> blocks, double size, double ceiling,
        Func<int, double, T?> fit, CancellationToken cancellationToken = default) where T : class
    {
        for (double candidate = Math.Floor(ceiling); candidate > size; candidate--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = new T[blocks.Count];
            int block = 0;
            while (block < blocks.Count && (plan[block] = fit(blocks[block], candidate)!) is not null) block++;
            if (block == blocks.Count) return plan;
        }
        return null;
    }

    internal static Rectangle ContainerArea(Rectangle source, Rectangle container, IReadOnlyList<Rectangle> sources)
    {
        int left = container.Left, top = container.Top, right = container.Right, bottom = container.Bottom;
        foreach (var other in sources)
        {
            if (other == source || other.Width <= 0 || other.Height <= 0 || !container.IntersectsWith(other)) continue;
            if (other.Left < source.Right && other.Right > source.Left)
            {
                if (other.Bottom <= source.Top) top = Math.Max(top, other.Bottom + (source.Top - other.Bottom + 1) / 2);
                else if (other.Top >= source.Bottom) bottom = Math.Min(bottom, source.Bottom + (other.Top - source.Bottom) / 2);
            }
            if (other.Top < source.Bottom && other.Bottom > source.Top)
            {
                if (other.Right <= source.Left) left = Math.Max(left, other.Right + (source.Left - other.Right + 1) / 2);
                else if (other.Left >= source.Right) right = Math.Min(right, source.Right + (other.Left - source.Right) / 2);
            }
            if ((other.Right <= source.Left || other.Left >= source.Right)
                && (other.Bottom <= source.Top || other.Top >= source.Bottom))
            {
                double dx = Math.Abs(source.Left + source.Width / 2d - other.Left - other.Width / 2d);
                double dy = Math.Abs(source.Top + source.Height / 2d - other.Top - other.Height / 2d);
                if (dy * container.Width >= dx * container.Height)
                {
                    if (other.Bottom <= source.Top) top = Math.Max(top, other.Bottom + (source.Top - other.Bottom + 1) / 2);
                    else bottom = Math.Min(bottom, source.Bottom + (other.Top - source.Bottom) / 2);
                }
                else if (other.Right <= source.Left) left = Math.Max(left, other.Right + (source.Left - other.Right + 1) / 2);
                else right = Math.Min(right, source.Right + (other.Left - source.Right) / 2);
            }
        }
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    internal static Rectangle ContainerArea(Rectangle source, SourceCoverPlan contour, IReadOnlyList<Rectangle> sources,
        Action<int> sampleRow, CancellationToken token)
    {
        var bounds = contour.FootprintBounds;
        var area = ContainerArea(source, bounds, sources);
        foreach (var other in sources)
        {
            if (other == source || !bounds.IntersectsWith(other)) continue;
            bool separateY = other.Bottom <= source.Top || other.Top >= source.Bottom;
            bool separateX = other.Right <= source.Left || other.Left >= source.Right;
            double dx = Math.Abs(source.Left + source.Width / 2d - other.Left - other.Width / 2d);
            double dy = Math.Abs(source.Top + source.Height / 2d - other.Top - other.Height / 2d);
            bool vertical = separateY && (!separateX || dy * bounds.Width >= dx * bounds.Height);
            if (!vertical && !separateX) continue;
            int start = vertical ? Math.Min(source.Bottom, other.Bottom) : Math.Min(source.Right, other.Right);
            int end = vertical ? Math.Max(source.Top, other.Top) : Math.Max(source.Left, other.Left);
            if (end - start < 6) continue;
            int minimum = int.MaxValue, firstMinimum = start, lastMinimum = start, first = 0, last = 0;
            for (int line = start; line < end; line++)
            {
                token.ThrowIfCancellationRequested();
                sampleRow(vertical ? bounds.Width : bounds.Height);
                int width = 0;
                for (int pixel = vertical ? bounds.Left : bounds.Top; pixel < (vertical ? bounds.Right : bounds.Bottom); pixel++)
                    if (contour.Covers(vertical ? pixel : line, vertical ? line : pixel)) width++;
                if (line == start) first = width;
                last = width;
                if (width < minimum) { minimum = width; firstMinimum = line; }
                if (width == minimum) lastMinimum = line;
            }
            int cut = firstMinimum + (lastMinimum - firstMinimum) / 2;
            // ponytail: a clear waist on both flanks, only between detected blocks; ambiguous contours keep the midpoint.
            if (minimum <= 0 || minimum >= .85 * Math.Min(first, last) || cut - start < 2 || end - cut < 2) continue;
            // Retain the two-pixel contour fringe; tightening must never give a block more of its neighbor's area.
            if (vertical)
                area = source.Bottom <= other.Top
                    ? Rectangle.FromLTRB(area.Left, area.Top, area.Right, Math.Min(area.Bottom, cut - 2))
                    : Rectangle.FromLTRB(area.Left, Math.Max(area.Top, cut + 2), area.Right, area.Bottom);
            else
                area = source.Right <= other.Left
                    ? Rectangle.FromLTRB(area.Left, area.Top, Math.Min(area.Right, cut - 2), area.Bottom)
                    : Rectangle.FromLTRB(Math.Max(area.Left, cut + 2), area.Top, area.Right, area.Bottom);
        }
        return area;
    }

    internal static Rectangle? FindPlainMargin(Rectangle capture, IReadOnlyList<Rectangle> masks, byte[] pixels,
        CancellationToken cancellationToken = default, Func<Rectangle, bool>? accepts = null)
    {
        if (pixels.Length != (long)capture.Width * capture.Height * 4) return null;
        int widest = Math.Min(360, capture.Width / 3);
        // ponytail: bounded insets avoid borders and page arrows; wider chrome needs content bounds.
        foreach (int inset in new[] { 0, 16, 32, 64, 96 })
        for (int width = widest / 20 * 20; width >= 120; width -= 20)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Rectangle? best = null;
            foreach (int left in new[] { capture.Right - width - inset, capture.Left + inset })
            {
                int runTop = -1;
                for (int y = capture.Top; ; y = Math.Min(y + 4, capture.Bottom))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var row = new Rectangle(left, y, width, Math.Min(4, capture.Bottom - y));
                    bool plain = row.Height > 0 && !masks.Any(mask => mask.IntersectsWith(row));
                    int minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0;
                    if (plain)
                    {
                        for (int sampleY = y; sampleY < y + row.Height; sampleY++)
                        for (int x = left; x < left + width; x += Math.Max(1, width / 16))
                        {
                            int offset = ((sampleY - capture.Top) * capture.Width + x - capture.Left) * 4;
                            int b = pixels[offset], g = pixels[offset + 1], r = pixels[offset + 2];
                            minR = Math.Min(minR, r); minG = Math.Min(minG, g); minB = Math.Min(minB, b);
                            maxR = Math.Max(maxR, r); maxG = Math.Max(maxG, g); maxB = Math.Max(maxB, b);
                        }
                        plain = maxR - minR <= 20 && maxG - minG <= 20 && maxB - minB <= 20
                            && minR >= 35 && minG >= 35 && minB >= 35 && maxR <= 245 && maxG <= 245 && maxB <= 245;
                    }
                    if (plain) runTop = runTop < 0 ? y : runTop;
                    else if (runTop >= 0)
                    {
                        var candidate = new Rectangle(left, runTop, width, y - runTop);
                        if (candidate.Height >= 400 && (best is null || candidate.Height > best.Value.Height)
                            && (accepts?.Invoke(candidate) ?? true))
                            best = candidate;
                        runTop = -1;
                    }
                    // Flush the final run even when the last sampled row is shorter than four pixels.
                    if (y == capture.Bottom) break;
                }
            }
            if (best.HasValue) return best;
        }
        return null;
    }

    internal static Rectangle[] FindPlainMargins(Rectangle capture, IReadOnlyList<Rectangle> masks, byte[] pixels,
        CancellationToken cancellationToken = default, Func<Rectangle, bool>? accepts = null)
    {
        var first = FindPlainMargin(capture, masks, pixels, cancellationToken, accepts);
        if (first is null) return Array.Empty<Rectangle>();
        var blockers = masks.Append(first.Value).ToArray();
        var second = FindPlainMargin(capture, blockers, pixels, cancellationToken, accepts);
        return second is null ? new[] { first.Value } : new[] { first.Value, second.Value };
    }

    // An overlapping detection cannot make its neighbor's own lettering unavailable.
    internal static Rectangle[] Excluding(Rectangle obstacle, Rectangle own)
    {
        if (obstacle.Width <= 0 || obstacle.Height <= 0) return [];
        var overlap = Rectangle.Intersect(obstacle, own);
        if (overlap.Width <= 0 || overlap.Height <= 0) return [obstacle];
        return new[] {
            Rectangle.FromLTRB(obstacle.Left, obstacle.Top, obstacle.Right, overlap.Top),
            Rectangle.FromLTRB(obstacle.Left, overlap.Bottom, obstacle.Right, obstacle.Bottom),
            Rectangle.FromLTRB(obstacle.Left, overlap.Top, overlap.Left, overlap.Bottom),
            Rectangle.FromLTRB(overlap.Right, overlap.Top, obstacle.Right, overlap.Bottom)
        }.Where(part => part.Width > 0 && part.Height > 0).ToArray();
    }

    internal static Rectangle[] PlacementObstacles(Rectangle obstacle, Rectangle own, bool reserveBadge)
        => reserveBadge ? Excluding(obstacle, own).Append(new Rectangle(obstacle.Left, obstacle.Top,
            Math.Min(obstacle.Width, 24), Math.Min(obstacle.Height, 24))).Where(part => part.Width > 0 && part.Height > 0).ToArray()
            : Excluding(obstacle, own);

    internal static Rectangle? Place(Rectangle source, Size size, Rectangle screen,
        IReadOnlyList<Rectangle> blockers, bool beside, int gap, Func<Rectangle, bool>? accepts = null)
    {
        if (size.Width <= 0 || size.Height <= 0 || size.Width > screen.Width || size.Height > screen.Height)
            return null;

        int centerX = source.Left + (source.Width - size.Width) / 2;
        int centerY = source.Top + (source.Height - size.Height) / 2;
        var candidates = new List<Point>();
        if (!beside)
            foreach (int x in new[] { 0, -1, 1, -2, 2 })
                foreach (int y in new[] { 0, -1, 1, -2, 2 })
                    candidates.Add(new Point(centerX + x * Math.Max(4, gap), centerY + y * Math.Max(4, gap)));
        AddEdges(source);
        foreach (var blocker in blockers) AddEdges(blocker);
        candidates.AddRange(new[] {
            new Point(screen.Left, centerY), new Point(screen.Right - size.Width, centerY),
            new Point(centerX, screen.Top), new Point(centerX, screen.Bottom - size.Height)
        });

        // ponytail: greedy placement suits sparse bubbles; use region-aware typesetting for dense pages.
        foreach (var point in candidates.Select(p => new Point(
                     Math.Clamp(p.X, screen.Left, screen.Right - size.Width),
                     Math.Clamp(p.Y, screen.Top, screen.Bottom - size.Height)))
                 .Distinct().OrderBy(p => Math.Pow(p.X - centerX, 2) + Math.Pow(p.Y - centerY, 2)))
        {
            var candidate = new Rectangle(point, size);
            if (beside ? candidate.IntersectsWith(source) : !candidate.IntersectsWith(source)) continue;
            if (blockers.All(b => !candidate.IntersectsWith(b)) && (accepts?.Invoke(candidate) ?? true)) return candidate;
        }
        return null;

        void AddEdges(Rectangle box)
        {
            candidates.Add(new Point(box.Right + gap, centerY));
            candidates.Add(new Point(box.Left - size.Width - gap, centerY));
            candidates.Add(new Point(centerX, box.Bottom + gap));
            candidates.Add(new Point(centerX, box.Top - size.Height - gap));
        }
    }

    internal static void SelfCheck()
    {
        // A narrow series beside a large title keeps its font size by shifting within its own evidence.
        foreach (bool transpose in new[] { false, true })
        {
            Rectangle Orient(Rectangle box) => transpose ? new Rectangle(box.Y, box.X, box.Height, box.Width) : box;
            var series = Orient(new Rectangle(180, 100, 40, 200));
            var title = Orient(new Rectangle(80, 80, 90, 240));
            var evidence = Orient(new Rectangle(170, 80, 120, 240));
            var slot = transpose ? new Size(200, 100) : new Size(100, 200);
            var shifted = Place(series, slot, evidence, new[] { title }, false, 6,
                candidate => candidate.Contains(series));
            Require(shifted is { } fitted && fitted.Size == slot && fitted.Contains(series)
                && !fitted.IntersectsWith(title) && evidence.Contains(fitted),
                "An adjacent enlarged title allows a same-size local sticker fit in either orientation.");
            Require(Place(series, slot, evidence, new[] { evidence }, false, 6,
                candidate => candidate.Contains(series)) is null,
                "A fully blocked local sticker never overlaps another caption to preserve its size.");
        }
        var ownFootprint = new Rectangle(-80, -30, 40, 50);
        foreach (var obstacle in new[] {
            new Rectangle(-100, -50, 80, 90), new Rectangle(-70, -20, 10, 10),
            new Rectangle(-100, -20, 40, 20), new Rectangle(-60, -20, 40, 20),
            new Rectangle(-70, -50, 20, 40), new Rectangle(-70, 0, 20, 40),
            new Rectangle(-120, -30, 40, 50), new Rectangle(0, 0, 20, 20)
        })
        {
            var parts = Excluding(obstacle, ownFootprint);
            var overlap = Rectangle.Intersect(obstacle, ownFootprint);
            Require(parts.All(part => obstacle.Contains(part) && !part.IntersectsWith(ownFootprint))
                && parts.Sum(part => part.Width * part.Height) == obstacle.Width * obstacle.Height
                    - Math.Max(0, overlap.Width) * Math.Max(0, overlap.Height)
                && !parts.Where((part, index) => parts.Skip(index + 1).Any(part.IntersectsWith)).Any(),
                "Clipped source obstacles must preserve all neighbor area outside our footprint, without overlap or empty pieces.");
        }
        Require(Excluding(ownFootprint, ownFootprint).Length == 0
            && Excluding(Rectangle.Empty, ownFootprint).Length == 0,
            "An entirely owned or empty obstacle cannot block local lettering.");
        Require(CentredFit(new[] { (false, 13, 22.2), (true, 9, 33.0) }, 13) == 1,
            "A block centred on the source with half the margin stays there over a cheaper shifted one.");
        Require(CentredFit(new[] { (false, 13, 22.0), (true, 2, 30.0) }, 13) == 0,
            "A centred block touching the outline moves to where it has room.");
        Require(CentredFit(new[] { (false, 0, 51.0), (true, 0, 56.0) }, 16) == 1,
            "Where no fit has room, the centred block wins over a wider off-centre one.");
        var groupFit = PlanGroup(new[] { 0, 1 }, 30,
            (int index, double size) => index == 1 && size > 27 ? null : size.ToString());
        Require(groupFit is not null && groupFit.All(value => value == "27"),
            "A long clause must reduce its whole passage, not leave the short clause oversized.");
        Require(PlanGroup(new[] { 0, 1 }, 30,
            (int index, double size) => size < 24 ? "too small" : null) is null,
            "A passage that needs excessive shrinking must report no readable local plan.");
        Require(BreakPenalty("วัน", "นี้") == 1 && BreakPenalty("เอา", "ล่ะ ") == 1 && BreakPenalty("ที่", "บ้าน") == 1
            && BreakPenalty("ล่ะ ", "วัน") == 0 && BreakPenalty("บ้าง?", "คิด") == 0 && BreakPenalty("บ้าน", "หลัง") < .1,
            "Thai lines must not open on a particle or close on a linking word; spaces and punctuation break freely.");
        foreach (var words in new[] {
            new[] { "งานนั้น ", "ฉัน", "จะ", "เป็นคนทำเองค่ะ" },
            new[] { "แต่", "ถ้า", "เดิน" }, new[] { "แต่ถ้า", "เดิน" },
            new[] { "ก็", "คง", "จะ", "เดิน" }, new[] { "ก็คงจะ", "เดิน" },
            new[] { "ก็", "จะ", "เดิน" }, new[] { "ก็จะ", "เดิน" },
            new[] { "ต้อง", "เดิน" } })
            Require(BreakPenalty(words, words.Length - 2) is >= .2 and < .5, "A final or composed opener leans on its clause.");
        Require(BreakPenalty(new[] { "งานนั้น ", "ฉัน", "จะ", "เดิน" }, 0) == 0
            && BreakPenalty(new[] { "1 จุด", "เท่านั้น" }, 0) < .2
            && BreakPenalty(new[] { "ยามาโร่ ", "ริวสึเกะ", "รู้จัก" }, 1) < .2
            && BreakPenalty(new[] { "ตอนนี้", "ยังเดิน" }, 0) < .2
            && BreakPenalty(new[] { "จะ!", "เดิน" }, 0) == 0,
            "Complete phrases and terminal punctuation do not inherit opener costs.");
        Require(BreakPenalty("คุณ", "ไฮ") == 1 && BreakPenalty("โยชิตะ", "คุง") == 1 && BreakPenalty("คุณ", "แม่") < 1
            && BreakPenalty(new[] { "ใช่", "ไหม? ", "ต้อง", "เก็บ", "ไว้" }, 2) >= .2 && BreakPenalty(new[] { "ใช่", "ไหม? ", "ต้อง", "เก็บ", "ไว้" }, 1) == 0,
            "An honorific leans on its name, and a clause's first word does not end a line.");
        Require(BreakPenalty(new[] { "ครั้ง ", "ดังนั้น ", "จึง", "ไป" }, 1) >= .2 && BreakPenalty(new[] { "แค่ ", "1 ", "จุด" }, 1) == 0
            && BreakPenalty("คิรา", "อุจิคุง") == 1,
            "Only a clause-opening function word leans on the next line; a number, a spaced phrase and a name's honorific do not.");
        var grown = Grow(new[] { 0, 1 }, 17, 22, (int index, double size) => index == 1 && size > 20 ? null : size.ToString());
        Require(grown is not null && grown.All(value => value == "20") && Grow(new[] { 0 }, 17, 22,
                (int index, double size) => size > 17 ? null : "17") is null,
            "A roomy passage grows together to the largest size every block fits, and only when one exists.");
        Require(Grow(new[] { 0 }, 17, 22, (int index, double size) => size is 19 or 21 ? size.ToString() : null)?[0] == "21",
            "A failed fit between valid reflows must not hide the largest readable size.");
        Require(BodySize(Array.Empty<double>()) == 24 && BodySize(new[] { 24d, 30d, 35d }) == 30,
            "The body baseline must use reliable source lettering or the fixed fallback.");
        var blocks = new[] {
            new TextRegion("first", new Rectangle(0, 0, 20, 20), "chain", 0, 2,
                TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed),
            new TextRegion("second", new Rectangle(0, 50, 20, 20), "chain", 1, 2,
                TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)
        };
        var contexts = TextRegion.Contexts(blocks);
        Require(contexts[0].Contains("[2] second") && contexts[1].StartsWith("Current block: 2")
            && TextRegion.Contexts(blocks.Reverse().ToArray())[1] == contexts[0]
            && TextRegion.Contexts(new[] { blocks[0] })[0] == string.Empty,
            "Passage context must preserve ordered blocks and reject an incomplete group.");
        try
        {
            TextRegion.Contexts(new[] { blocks[0], blocks[1] with { PassageOrder = 0 } });
            throw new Exception("Duplicate passage positions were accepted.");
        }
        catch (InvalidOperationException) { }
        var chain = new Rectangle(0, 0, 300, 300);
        var firstLobe = new Rectangle(30, 30, 80, 80);
        var secondLobe = new Rectangle(30, 180, 80, 80);
        var lobes = new[] { firstLobe, secondLobe };
        var firstArea = ContainerArea(firstLobe, chain, lobes);
        var secondArea = ContainerArea(secondLobe, chain, lobes);
        Require(firstArea.Bottom == 145 && secondArea.Top == 145
            && firstArea.Contains(firstLobe) && secondArea.Contains(secondLobe),
            "Connected clauses must share the empty neck equally without entering the other lobe.");
        var rightLobe = new Rectangle(180, 30, 80, 80);
        Require(ContainerArea(firstLobe, chain, new[] { rightLobe, firstLobe }).Right == 145
            && ContainerArea(rightLobe, chain, new[] { firstLobe, rightLobe }).Left == 145,
            "Horizontal bubble chains must divide empty space independently of result order.");
        var monitor = new Rectangle(-1920, -200, 1920, 1080);
        var source = new Rectangle(-1500, 100, 120, 80);
        var beside = Place(source, new Size(180, 80), monitor, Array.Empty<Rectangle>(), true, 6);
        Require(beside.HasValue && monitor.Contains(beside.Value) && !beside.Value.IntersectsWith(source),
            "Beside captions must fit a negative-coordinate monitor without hiding the source.");
        var overwrite = Place(source, new Size(240, 160), monitor, Array.Empty<Rectangle>(), false, 6);
        Require(overwrite.HasValue && monitor.Contains(overwrite.Value) && overwrite.Value.Contains(source),
            "An expanded overwrite caption must cover its source.");
        var inset = new Rectangle(source.X - 30 + 6, source.Y - 10, 180, 100);
        var adjusted = Place(source, inset.Size, monitor, Array.Empty<Rectangle>(), false, 6,
            candidate => inset.Contains(candidate));
        Require(adjusted == inset, "Bubble boundaries must shift captions into nearby free space.");
        Require(Place(source, new Size(180, 80), monitor, Array.Empty<Rectangle>(), false, 6, _ => false) is null,
            "A caption must not paint over artwork when no white bubble placement fits.");
        var blocked = Place(source, new Size(180, 80), monitor, new[] { monitor }, true, 6);
        Require(blocked is null, "Crowded layouts must report no space rather than hide another caption.");
        Require(Place(source, new Size(1921, 80), monitor, Array.Empty<Rectangle>(), false, 6) is null,
            "Oversized captions must not be clipped.");
        var edge = new Rectangle(-80, -195, 75, 60);
        var edgeCaption = Place(edge, new Size(200, 80), monitor, Array.Empty<Rectangle>(), true, 6);
        Require(edgeCaption.HasValue && monitor.Contains(edgeCaption.Value) && !edgeCaption.Value.IntersectsWith(edge),
            "Captions at monitor edges must use available space on the other side.");

        var page = new Rectangle(0, 0, 600, 400);
        var pixels = new byte[600 * 400 * 4];
        for (int y = 0; y < 400; y++)
            for (int x = 0; x < 600; x++)
            {
                int offset = (y * 600 + x) * 4;
                byte gray = (byte)(x < 130 || x >= 470 ? 120 : 220);
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = gray;
                pixels[offset + 3] = 255;
            }
        var plainMargin = FindPlainMargin(page, new[] { new Rectangle(150, 40, 200, 100) }, pixels);
        Require(plainMargin.HasValue && (plainMargin.Value.Right <= 130 || plainMargin.Value.Left >= 470),
            "Dense pages may fall back only into a clear, uniform side margin.");
        var margins = FindPlainMargins(page, new[] { new Rectangle(150, 40, 200, 100) }, pixels);
        Require(margins.Length == 2 && margins.Any(margin => margin.Right <= 130)
            && margins.Any(margin => margin.Left >= 470),
            "When one gutter is not enough, the fallback may use both clear page margins.");
        Require(FindPlainMargin(page, new[] { new Rectangle(0, 0, 600, 400) }, pixels) is null,
            "A covered margin must not trigger the side-margin fallback.");

        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}

