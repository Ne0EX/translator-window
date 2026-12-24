using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    private static void VerifyCanonicalDistribution(string? diagnostics)
    {
        // Recorded fixed text exercises layout; it is not a new model-quality or Thai-review verdict.
        const string reference = "น้องสาวช่วยพี่ชายไว้น่ะ! แต่เดินอีกสองร้อยเมตรก็ถึงสถานี";
        const string name = "สมชายใจดี";
        foreach (string unit in new[] { "พี่ชาย", "น้องสาว", "สองร้อยเมตร", "125 กิโลเมตร", name })
        {
            string value = "ไป" + unit + "แล้วกลับ";
            var words = SubtitleOverlay.ThaiWords(value, new[] { name });
            Require(string.Concat(words) == value, "Protected segmentation must preserve every character.");
            int offset = 0, start = value.IndexOf(unit, StringComparison.Ordinal);
            foreach (string word in words.Take(words.Length - 1))
            {
                offset += word.Length;
                Require(offset <= start || offset >= start + unit.Length, "A relationship, number-unit or qualified name must not split.");
            }
        }
        Require(SubtitleOverlay.ThaiWords("จักรพรรดิ").SequenceEqual(new[] { "จักรพรรดิ" })
            && SubtitleOverlay.ThaiWords("โอฮาโย").Length > 1,
            "A lone dictionary word never stacks by syllable (its spelling does not give them); an unknown sound still does: "
            + string.Join("|", SubtitleOverlay.ThaiWords("จักรพรรดิ")) + " " + string.Join("|", SubtitleOverlay.ThaiWords("โอฮาโย")));
        var protectedText = "ไป" + name + "แล้วกลับ! แต่ไม่ทิ้งใคร";
        var proposals = ThaiPassageDistribution.Propose(protectedText, 2, default, new[] { name });
        Require(proposals.Length > 0 && proposals.Length <= 64, "Clause proposals must be nonempty and bounded.");
        foreach (var spans in proposals)
        {
            var source = new CanonicalSourcePassage(ImmutableArray.Create("a", "b"), "joined:2");
            new CanonicalDistribution(new(source, "ja", "th", "recorded-fixture-v1", "not-used", "not-used", "fixture-reference", protectedText), spans).Validate();
        }
        Require(ThaiPassageDistribution.Propose("น้องสาวช่วยพี่ชาย", 3, default).Length == 0,
            "More lobes than natural clauses must not force arbitrary word cuts.");
        const string utterance = "ความรักของซาราเมะไม่หวานเลย";
        var brief = ThaiPassageDistribution.Propose("คำพูดนั้น…", 2, default, null, new[] { "ことば", "それは" });
        Require(brief.Length == 1 && brief[0][0].Slice("คำพูดนั้น…") == "คำพูด",
            "A balloon of two lobes gets both halves of a short utterance, even when only a leaning word can be cut off.");
        // With no phrase boundary it parts beside a particle only: a mark alone, a name and its honorific stay on one side.
        foreach (var (whole, opening) in new[] { ("…ใช่ไหม", "…ใช่"), ("…นั่นสินะ", "…นั่น"), ("… ขอบคุณนะ", "… ขอบคุณ"),
            ("ฮารุกะนะ", "ฮารุกะ"), ("ทานากะซังครับ", "ทานากะซัง"), ("ซาโตะคุงนะ", "ซาโตะคุง") })
        {
            var parted = ThaiPassageDistribution.Propose(whole, 2, default, null, new[] { "あい", "うえお" });
            Require(parted.Length > 0 && parted[0][0].Slice(whole).TrimEnd() == opening,
                "A short utterance parts between whole words: " + whole + " -> " + (parted.Length == 0 ? "none" : parted[0][0].Slice(whole)));
        }
        foreach (string whole in new[] { "เดี๋ยว", "เกลียด", "ปลาย...", "เดี๋ยว...!", "เปี๊ยะ", "เพราะ", "กลัว" })
            Require(ThaiPassageDistribution.Propose(whole, 2, default, null, new[] { "まって", "よね" }).Length == 0,
                "A syllable is never cut over two lobes, nor marks left alone in one: " + whole);
        foreach (var (whole, opening) in new[] { ("คุมะ", "คุ"), ("อะไร", "อะ"), ("ทะเล...!", "ทะ"), ("ผู้ชาย", "ผู้"), ("เจ้าหมี", "เจ้า") })
        {
            var parted = ThaiPassageDistribution.Propose(whole, 2, default, null, new[] { "く", "ま" });
            Require(parted.Length > 0 && parted[0][0].Slice(whole) == opening,
                "One word over two lobes parts between its syllables: " + whole + " -> " + (parted.Length == 0 ? "none" : parted[0][0].Slice(whole)));
        }
        var halves = ThaiPassageDistribution.Propose(utterance, 2, default, null, new[] { "ザラメの", "恋は甘くない" })[0];
        Require(halves[0].Slice(utterance) == "ความรักของซาราเมะ" && halves[1].Slice(utterance) == "ไม่หวานเลย",
            "One utterance across two lobes splits at a balanced word break, never inside the name or around ของ or เลย: "
            + string.Join(" / ", halves.Select(span => span.Slice(utterance))) + " | " + string.Join("|", SubtitleOverlay.ThaiWords(utterance)));
        foreach (var (whole, sources, opening) in new[] {
            ("~~~…ไม่เป็นไรหรอก", new[] { "~~~...", "いいだろ別にっ" }, "~~~…"),
            ("คุณชอบสิ่งที่แข็งหรือสิ่งที่นุ่มฟูมากกว่ากัน?", new[] { "硬い物とふわふわの物", "どっちが好き?" }, "คุณชอบสิ่งที่แข็ง"),
            ("อ้อ วันพรุ่งนี้ก่อนเข้าแถวตอนเช้า ที่หลังอาคารเรียนนะ", new[] { "そうそう", "明日朝礼前校舎裏ね" }, "อ้อ "),
            ("…·… แล้วเป็นอย่างไรบ้าง?", new[] { "...・・", "...どう?" }, "…·… "),
            ("…แต่ก็ไม่เป็นอย่างที่หวังไว้เลย", new[] { "...けど", "うまくいかなくて" }, "…แต่ก็"),
            ("อย่างที่ควรจะเป็น… เหมือนใบไม้ของต้นชวน และมีดอกไม้ที่สวยงามเช่นกัน เอาล่ะ ขอเครื่องดื่มสักหน่อย",
                new[] { "さすがは椿の葉のように広い心と輝く花の天皇様。", "さ、ぜひ御酒を。" },
                "อย่างที่ควรจะเป็น… เหมือนใบไม้ของต้นชวน และมีดอกไม้ที่สวยงามเช่นกัน "),
            ("เมื่อวานฉันปลูกต้นไม้ต้นเล็กไว้หน้าบ้านด้วยล่ะ… รดน้ำเสร็จช่วยบอกหน่อยว่าดอกไม้บานหรือยัง?",
                new[] { "昨日は家の前に小さい木を植えたんだよ...", "水をやったら教えて", "花はもう咲いたの?" },
                "เมื่อวานฉันปลูกต้นไม้ต้นเล็กไว้หน้าบ้านด้วยล่ะ… รดน้ำเสร็จช่วยบอกหน่อยว่า"),
            ("ร้านในตลาดขายของไม่เหมือนกันเลย วันนี้มีผลไม้ให้เลือกเยอะ ทั้งแอปเปิล ส้มญี่ปุ่น องุ่น แตงโม และเมลอน ... ด้วยนะ",
                new[] { "市場の店はどこも品ぞろえが違って", "りんごみかんぶどうすいか桃メロン", "......もあるよね" },
                "ร้านในตลาดขายของไม่เหมือนกันเลย วันนี้มีผลไม้ให้เลือกเยอะ ทั้งแอปเปิล ส้มญี่ปุ่น องุ่น แตงโม และเมลอน ... "),
            ("คุณครูบอกว่าพรุ่งนี้โรงเรียนหยุด", new[] { "うちの先生が言うにはね", "明日は休みだって" }, "คุณครูบอกว่า"),
            ("ฉันชอบดอกไม้สีขาวมากกว่าดอกไม้สีแดง", new[] { "白い花のほうが", "赤い花より好き" }, "ฉันชอบดอกไม้สีขาว"),
            ("แน่นอนว่าดอกไม้จะบานพรุ่งนี้", new[] { "もちろん花は", "明日咲くよ" }, "แน่นอนว่าดอกไม้"),
            ("อ๋อ ก็เพราะฝนตกหนักเลยมาช้า", new[] { "ああそれは", "雨がひどくて遅れたんだ" }, "อ๋อ "),
            ("ดังนั้น ฉันจะไปตลาดตอนเช้า", new[] { "だから", "朝に市場へ行くよ" }, "ดังนั้น "),
            // แล้ว closes the words before it (yes, anymore, those booked) unless a verb follows it (then).
            ("พรุ่งนี้เราทุกคนน่าจะนั่งรถไฟไปเที่ยวทะเลทางใต้กันนะ ใช่แล้ว นั่นเป็นความคิดที่ดี",
                new[] { "明日はみんなで電車に乗って南の海へ出かけるのはどうかな、", "うん、それはいい考えだね。" }, "พรุ่งนี้เราทุกคนน่าจะนั่งรถไฟไปเที่ยวทะเลทางใต้กันนะ ใช่แล้ว "),
            ("ฉันเดินต่อไม่ไหวอีกต่อไปแล้วฉันขอนั่งพักตรงม้านั่งนี้ก่อนนะ", new[] { "もうこれ以上は歩けないから", "ここのベンチで少し休ませて" }, "ฉันเดินต่อไม่ไหวอีกต่อไปแล้ว"),
            ("ครูตัดสินใจลงโทษพวกเราแล้วนั่นก็คือทำเวรทั้งเดือน รวมทั้งล้างห้องน้ำ", new[] { "先生は罰を決めたんだって", "一か月の掃除当番とトイレ掃除だよ" }, "ครูตัดสินใจลงโทษพวกเราแล้ว"),
            ("ห้องที่จองไว้ให้เราแล้วนั้น ก็ถือว่ากว้างขวางมากเลยนะ", new[] { "部屋は", "予約してもらったところでずいぶん広いんだね" }, "ห้องที่จองไว้ให้เราแล้วนั้น "),
            ("ถ้าไม่แน่ใจว่าจะสอบผ่านได้แล้วจะอ่านหนังสือหนักไปทำไม", new[] { "受かる自信がないのなら", "猛勉強する意味って何?" }, "ถ้าไม่แน่ใจว่าจะสอบผ่านได้"),
            ("จริงๆ แล้วเมนูนี้ฉันทำไม่ค่อยเก่งเลย", new[] { "実を言うとこれ", "作るの苦手でね" }, "จริงๆ แล้วเมนูนี้"),
            ("เมื่อคืนฉันนอนน้อยมากแต่ถึงอย่างนั้น ฉันก็ยังมาทันรถเที่ยวแรก", new[] { "昨日は全然眠れなかったけどそれでもね", "始発には間に合ったよ" }, "เมื่อคืนฉันนอนน้อยมาก") })
        {
            // The opening is all that stands before the last lobe.
            var split = ThaiPassageDistribution.Propose(whole, sources.Length, default, null, sources);
            Require(split.Length > 0 && whole[..split[0][^1].Start] == opening,
                "A connected utterance splits at the model's pause, a clause start or after what a verb reports, and no lobe gets a scrap: " + whole + " -> "
                + (split.Length == 0 ? "none" : string.Join(" / ", split[0].Select(span => span.Slice(whole))))
                + " | " + string.Join("|", SubtitleOverlay.ThaiWords(whole).Select(token => string.Join(" ", token.Select(c => ((int)c).ToString("X"))))));
        }
        var dotted = ThaiPassageDistribution.Lobes(new CanonicalPassageResult(new(new(ImmutableArray.Create("いやっ", "......"), "joined:2"),
            "ja", "th", "recorded-fixture-v1", "not-used", "not-used", "fixture-reference", "ไม่เอาเลย..."), ImmutableArray.Create(0, 1),
            ImmutableArray.Create(0, 1), null));
        Require(dotted.BlockTexts.SequenceEqual(new[] { "ไม่เอาเลย...", "…" }), "A lobe of only dots keeps its dots; the words go to the lobe that speaks.");
        var waved = ThaiPassageDistribution.Lobes(new CanonicalPassageResult(new(new(ImmutableArray.Create("~~~...", "いいだろ別にっ"), "joined:2"),
            "ja", "th", "recorded-fixture-v1", "not-used", "not-used", "fixture-reference", "~~~…ไม่เป็นไรหรอก"), ImmutableArray.Create(0, 1),
            ImmutableArray.Create(0, 1), null));
        Require(waved.BlockTexts.SequenceEqual(new[] { "~~~…", "ไม่เป็นไรหรอก" }), "A marks-only lobe keeps its own marks, and they are not repeated in the Thai.");
        var lined = ThaiPassageDistribution.Lobes(new CanonicalPassageResult(new(new(ImmutableArray.Create("教室というのは", "社会の縮図だ"), "joined:2"),
            "ja", "th", "recorded-fixture-v1", "not-used", "not-used", "fixture-reference", "ห้องเรียนก็คือ\nสังคมย่อส่วน"), ImmutableArray.Create(0, 1),
            ImmutableArray.Create(0, 1), null));
        Require(lined.BlockTexts.SequenceEqual(new[] { "ห้องเรียนก็คือ", "สังคมย่อส่วน" }), "One model line per balloon is the split as written.");
        Require(SubtitleLayout.BreakPenalty("ซา", "รา") >= 1 && SubtitleLayout.BreakPenalty("มาร", "บก") >= 1
            && SubtitleLayout.BreakPenalty("ก็", "ไป") < 1 && SubtitleLayout.BreakPenalty("ห้องเรียน", "ใหญ่") < 1,
            "A line never breaks beside a fragment of an unknown word; common two-letter words break freely.");
        Require(new[] { "第1話「あいかわらず好きなんだ」", "第十二章", "「第3回」", "その一", "3話「甘くないあの頃と」" }.All(SubtitleOverlay.ChapterHeading.IsMatch)
            && !new[] { "第一印象", "その話", "次の話", "3話目まで読んだ" }.Any(SubtitleOverlay.ChapterHeading.IsMatch),
            "Chapter headings are recognized by their numbered form; ordinary words starting with 第 or その are not.");
        const string lobes = "ช้าเกินไปแล้ว!! เอได ออกมาเลย!!  \nเมื่อเสร็จแล้ว ก็ต้องตรวจความเข้ากันได้ของเลือด!!";
        var first = ThaiPassageDistribution.Propose(lobes, 2, default)[0];
        Require(ThaiPassageDistribution.LayoutText(first[0].Slice(lobes)) == "ช้าเกินไปแล้ว!! เอได ออกมาเลย!!"
            && ThaiPassageDistribution.LayoutText(first[1].Slice(lobes)) == "เมื่อเสร็จแล้ว ก็ต้องตรวจความเข้ากันได้ของเลือด!!",
            "A model line break between lobes must be the first-ranked distribution boundary.");
        Require(ThaiPassageDistribution.LayoutText("ก  \nข\r\n ค") == "ก ข ค", "Line breaks display as one space.");
        var clusters = SubtitleLayout.ClusterSizes(new System.Collections.Generic.Dictionary<int, double> { [0] = 17, [1] = 19, [2] = 18.4, [3] = 12, [4] = 13, [5] = 37 });
        Require(clusters[0] == 18 && clusters[1] == 18 && clusters[2] == 18 && clusters[3] == 13 && clusters[4] == 13 && clusters[5] == 37,
            "Similar balloons share one body size; page chrome and display lettering keep their own.");
        Require(SubtitleLayout.PageSize(new[] { 17d, 18, 18, 18, 19, 19, 23, 24, 25, 60 }.Select((height, index) => (height, index)).ToDictionary(item => item.index, item => item.height)) == 18
            && SubtitleLayout.PageSize(new[] { 14.7, 15, 15.4, 16, 16, 18, 18.7, 18.7, 18.7, 24, 24, 24, 24 }.Select((height, index) => (height, index)).ToDictionary(item => item.index, item => item.height)) == 19
            && SubtitleLayout.PageSize(new System.Collections.Generic.Dictionary<int, double> { [0] = 20, [1] = 21 }) == 0,
            "The page's size is that of its main lettering, whatever larger letterings do to the middle height or smaller ones to its cluster, and one size of difference is none; two heights are no page.");
        var fragments = SpatialOcr.WithoutContainedDuplicates(new[] {
            new TextRegion("好みだとか良いとかそういう言葉ほど出てこなくて余計なことばかり", new Drawing.Rectangle(1316, 1179, 403, 251)),
            new TextRegion("余計なことばかり言ってしまう", new Drawing.Rectangle(1251, 1226, 145, 225)),
            new TextRegion("あの時から", new Drawing.Rectangle(2297, 1744, 98, 200)) });
        Require(fragments.Count == 2 && fragments[0].Text == "好みだとか良いとかそういう言葉ほど出てこなくて余計なことばかり言ってしまう"
            && fragments[0].Bounds == new Drawing.Rectangle(1251, 1179, 468, 272) && fragments[1].Text == "あの時から",
            "Overlapping fragments of one narration join at their shared column; separate text stays separate.");
        foreach (var (one, two, held) in new[] { (-.6, -.05, false), (-.05, -.6, false), (-.9, -.5, true), (-.5, -.9, true) })
        {
            TextRegion Part(string text, int y, double score) => new(text, new Drawing.Rectangle(100, y, 40, 120)) { RecognitionScore = score, TitleUnreadable = score <= TitleLettering.UnsureReading };
            var whole = SpatialOcr.WithoutContainedDuplicates(new[] { Part("あいうえおかき", 100, one), Part("えおかきくけ", 150, two) });
            Require(whole.Count == 1 && whole[0].TitleUnreadable == held, $"Joined fragments are held back whole or not at all, by all their letters: {one}, {two}.");
        }
        var reread = SpatialOcr.WithoutContainedDuplicates(new[] {
            new TextRegion("夢も諦めてメックニュー", new Drawing.Rectangle(2344, 1003, 41, 119)),
            new TextRegion("夢も諦めてみじめに出戻り", new Drawing.Rectangle(2318, 1004, 53, 156)),
            new TextRegion("夢を見た", new Drawing.Rectangle(2200, 1004, 40, 120)) });
        Require(reread.Count == 2 && reread.Any(region => region.Text == "夢も諦めてみじめに出戻り") && reread.Any(region => region.Text == "夢を見た"),
            "One column read twice keeps its larger read; a separate column with a similar opening stays.");
        static RegionCover Needed(Drawing.Rectangle core, PatchState patch) => RegionCover.Single(new CoverPart(
            new Drawing.Rectangle(0, 0, core.Width, core.Height), new Drawing.Rectangle(-5, -5, core.Width + 10, core.Height + 10), patch));
        var joined = SpatialOcr.WithoutContainedDuplicates(new[] {
            new TextRegion("あいうえおかき", new Drawing.Rectangle(100, 100, 40, 120)) {
                Cover = Needed(new Drawing.Rectangle(100, 100, 40, 120), new PatchState.Pending()) },
            new TextRegion("えおかきくけ", new Drawing.Rectangle(110, 150, 40, 120)) {
                Cover = Needed(new Drawing.Rectangle(110, 150, 40, 120), new PatchState.Missing(PatchFailure.Disabled)) } });
        Require(joined.Count == 1 && joined[0].Bounds == new Drawing.Rectangle(100, 100, 50, 170)
            && joined[0].Cover.Equals(new RegionCover(new[] {
                new CoverPart(new Drawing.Rectangle(0, 0, 40, 120), new Drawing.Rectangle(-5, -5, 50, 130), new PatchState.Pending()),
                new CoverPart(new Drawing.Rectangle(10, 50, 40, 120), new Drawing.Rectangle(5, 45, 50, 130), new PatchState.Missing(PatchFailure.Disabled)) })),
            "Joined fragments must keep both cover parts, rebased onto the joined bounds.");
        var paragraph = new TextRegion("好みだとか良いとかそういう言葉ほど出てこなくて余計なことばかり言ってしまう",
            new Drawing.Rectangle(1394, 341, 367, 199)) {
            SourceEvidenceBounds = new Drawing.Rectangle(1333, 298, 826, 640),
            Cover = Needed(new Drawing.Rectangle(1394, 341, 367, 199), new PatchState.Delivered("paragraph")) };
        var suffix = new TextRegion("余計なことばかり言ってしまう", new Drawing.Rectangle(1381, 383, 121, 177)) {
            SourceEvidenceBounds = new Drawing.Rectangle(1333, 298, 653, 746),
            Cover = Needed(new Drawing.Rectangle(1381, 383, 121, 177), new PatchState.Delivered("suffix")) };
        foreach (var duplicate in new[] { new[] { paragraph, suffix }, new[] { suffix, paragraph } })
        {
            var deduplicated = SpatialOcr.WithoutContainedDuplicates(duplicate);
            Require(deduplicated.Count == 1 && deduplicated[0].Text == paragraph.Text
                && deduplicated[0].Bounds == new Drawing.Rectangle(1381, 341, 380, 219)
                && deduplicated[0].SourceEvidenceBounds == new Drawing.Rectangle(1333, 298, 826, 746)
                && deduplicated[0].Cover.Equals(new RegionCover(new[] {
                    new CoverPart(new Drawing.Rectangle(13, 0, 367, 199), new Drawing.Rectangle(8, -5, 377, 209), new PatchState.Delivered("paragraph")),
                    new CoverPart(new Drawing.Rectangle(0, 42, 121, 177), new Drawing.Rectangle(-5, 37, 131, 187), new PatchState.Delivered("suffix")) })),
                "A fully repeated suffix with partial spatial containment must join once in either input order and retain both covers and source bounds.");
        }
        foreach (var texts in new[] { new[] { "あいう", "あいうえお" }, new[] { "あいうあいう", "あいうあいうえお" } })
        {
            var boundary = SpatialOcr.WithoutContainedDuplicates(new[] {
                new TextRegion(texts[0], new Drawing.Rectangle(100, 100, 100, 100)),
                new TextRegion(texts[1], new Drawing.Rectangle(170, 100, 100, 100)) });
            Require(boundary.Count == 1 && boundary[0].Text == texts[1]
                && boundary[0].Bounds == new Drawing.Rectangle(100, 100, 170, 100),
                "A full prefix read must preserve the complete longer text without adding a repeated tail.");
        }
        foreach (var repeated in new[] { "ありがとう", "あいうあいう" })
        {
            var separate = new[] {
                new TextRegion(repeated, new Drawing.Rectangle(100, 100, 100, 100)),
                new TextRegion(repeated, new Drawing.Rectangle(170, 100, 100, 100)) };
            Require(SpatialOcr.WithoutContainedDuplicates(separate).SequenceEqual(separate),
                "Identical independent phrases below the existing strong-overlap rule must remain separate, even when periodic.");
            var overlapping = SpatialOcr.WithoutContainedDuplicates(new[] { separate[0],
                separate[1] with { Bounds = new Drawing.Rectangle(140, 100, 100, 100) } });
            Require(overlapping.Count == 1 && overlapping[0].Text == repeated,
                "Identical reads with strong overlap still follow the existing duplicate rule.");
        }
        foreach (int x in new[] { 1761, 1751 })
        {
            var neighboring = new[] { paragraph, suffix with { Bounds = new Drawing.Rectangle(x, 383, 121, 177) } };
            Require(SpatialOcr.WithoutContainedDuplicates(neighboring).SequenceEqual(neighboring),
                "A repeated clause in a separate or barely overlapping neighboring region must remain distinct.");
        }
        foreach (var members in new[] {
            new[] { paragraph with { PassageId = "narration" }, suffix },
            new[] { paragraph, suffix with { PassageId = "narration" } },
            new[] { paragraph with { PassageId = "narration", PassageCount = 2 },
                suffix with { PassageId = "narration", PassageOrder = 1, PassageCount = 2 } } })
            Require(SpatialOcr.WithoutContainedDuplicates(members).SequenceEqual(members),
                "Established passage membership must prevent boundary deduplication of either region.");
        var contained = SpatialOcr.WithoutContainedDuplicates(new[] {
            new TextRegion("あいうえおかきくけこ", new Drawing.Rectangle(100, 100, 100, 200)),
            new TextRegion("かきく", new Drawing.Rectangle(110, 120, 40, 60)) {
                Cover = Needed(new Drawing.Rectangle(110, 120, 40, 60), new PatchState.NotNeeded()) } });
        Require(contained.Count == 1 && contained[0].Bounds == new Drawing.Rectangle(100, 100, 100, 200)
            && contained[0].Cover.Equals(RegionCover.Single(new CoverPart(new Drawing.Rectangle(10, 20, 40, 60),
                new Drawing.Rectangle(5, 15, 50, 70), new PatchState.NotNeeded()))),
            "A dropped contained read must leave its cover part on the kept region.");
        Require(ReadingSeries.TitleCandidates(null).Count == 0
            && ReadingSeries.TitleCandidates("まだ君を見上げてる - コミックDAYS - Comet").Contains("まだ君を見上げてる"),
            "Recorded window title supplies candidates; missing metadata supplies none.");
        Require(SameSourceText("あ...・・あの・・・", "あ……あの……") && SameSourceText("今夜は２人!!", "今夜は2人!!")
            && !SameSourceText("ハイドロコーン100ミリ", "ハイドロコーン1000ミリ") && !SameSourceText("べッド", "ベッド"),
            "Ellipsis/width conventions must match while real character errors stay recognition errors.");
        var budgetSource = new CanonicalSourcePassage(ImmutableArray.Create("a", "b"), "joined:2");
        var budgetText = string.Join("! แต่", Enumerable.Repeat("ไป", 80));
        var budgetCanonical = new CanonicalTranslation(budgetSource, "ja", "th", "recorded-fixture-v1", "not-used", "not-used", "fixture-reference", budgetText);
        int calls = 0;
        Require(ThaiPassageDistribution.Fit<object>(budgetCanonical, new[] { 0, 1 }, 48,
            (_, _, _) => { calls++; return null; }, default, out _, out int measured) is null
            && measured <= 64 && calls <= 64, "Rejected distribution work must stop at sixty-four group measurements.");

        var screen = Forms.Screen.PrimaryScreen?.Bounds ?? throw new InvalidOperationException("No display.");
        var capture = new Drawing.Rectangle(screen.X, screen.Y, 1000, 650);
        Require(screen.Width >= capture.Width && screen.Height >= capture.Height, "Canonical controls must fit the physical display.");
        var style = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto));
        var overlay = new SubtitleOverlay();
        try
        {
            ReplayCase Fixture(int blocks) => new("canonical-" + blocks, "recorded-canonical-layout", 1000, 650, 96, 1,
                "ja", "th", "dense-margins",
                Enumerable.Range(0, blocks).Select(index => new RegionFixture("lobe-" + index,
                    new Box(370 + index * 190, 210, 24, 90), "source-" + index, "", "chain", index, blocks)).ToArray(),
                Enumerable.Range(0, blocks).Select(index => new ContainerFixture("lobe-" + index,
                    new Box(300 + index * 190, 160, 175, index == 0 ? 185 : 170), true)).ToArray(),
                Array.Empty<ProtectedFixture>(), Array.Empty<PassageFixture>(), AutoStyle: true);

            BitmapSource Frame(ReplayCase fixture, Func<RegionFixture, int>? letterHeight = null)
            {
                var pixels = Pixels(BuildFrame(fixture));
                foreach (var container in fixture.TextContainers)
                {
                    var box = container.Bounds.Drawing;
                    Paint(pixels, fixture.Width, fixture.Height, box, (_, _) => ((byte)18, (byte)18, (byte)18));
                }
                foreach (var container in fixture.TextContainers)
                {
                    var box = container.Bounds.Drawing;
                    box.Inflate(-3, -3);
                    Paint(pixels, fixture.Width, fixture.Height, box, (_, _) => ((byte)255, (byte)255, (byte)255));
                }
                foreach (var region in fixture.Regions)
                for (int glyph = 0; glyph < (letterHeight is null ? 1 : 3); glyph++)
                {
                    int height = letterHeight?.Invoke(region) ?? 12;
                    Paint(pixels, fixture.Width, fixture.Height,
                        new Drawing.Rectangle(region.Bounds.X + (letterHeight is null ? 4 : 3 + glyph * (height / 3 + 3)),
                            region.Bounds.Y + 5, height / 3, height),
                        (_, _) => ((byte)18, (byte)18, (byte)18));
                }
                var frame = BitmapSource.Create(fixture.Width, fixture.Height, 96, 96, PixelFormats.Bgra32,
                    null, pixels, fixture.Width * 4);
                frame.Freeze();
                return frame;
            }

            TextRegion[] Regions(ReplayCase fixture) => fixture.Regions.Select(region => new TextRegion(
                region.RecognizedText, region.Bounds.Drawing, region.PassageId, region.PassageOrder, region.PassageCount,
                region.TextCompleteness, region.ContainerCompleteness, region.MembershipEvidence, region.MembershipConfidence)).ToArray();

            CanonicalPassageResult Canonical(TextRegion[] regions, string text) => new(
                new(new(regions.OrderBy(region => region.PassageOrder).Select(region => region.Text).ToImmutableArray(),
                    "joined:" + regions.Length), "ja", "th", "recorded-fixture-v1", "not-used", "not-used", "fixture-reference", text),
                Enumerable.Range(0, regions.Length).OrderBy(index => regions[index].PassageOrder).ToImmutableArray(),
                regions.Select(region => region.PassageOrder).Order().ToImmutableArray(), "chain");

            ReplayResult Publish(ReplayCase fixture, BitmapSource frame, TextRegion[] regions, CanonicalPassageResult canonical,
                Drawing.Rectangle? target = null, CancellationToken token = default, string[]? translations = null)
            {
                RenderComplete(overlay, target ?? capture, regions, translations ?? Enumerable.Repeat("", regions.Length).ToArray(),
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true, allowMissingTranslations: true,
                    captionStyle: style, cancellationToken: token, canonicalPassages: new[] { canonical });
                overlay.ConfirmRender();
                overlay.UpdateLayout();
                var transform = HwndSource.FromHwnd(new WindowInteropHelper(overlay).Handle)?.CompositionTarget?.TransformFromDevice
                    ?? throw new InvalidOperationException("Canonical renderer has no transform.");
                var visuals = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                var items = visuals.Select(border => SceneItem.From(border, fixture, target ?? capture,
                    Forms.SystemInformation.VirtualScreen, transform)).ToArray();
                var rendered = RenderCapturedView(frame, visuals, items, fixture.Width, fixture.Height);
                var result = new ReplayResult(items, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Pixels(rendered))),
                    rendered, overlay.Outcomes.ToArray());
                if (diagnostics is not null) WriteDiagnostics(diagnostics, fixture, frame, result, "recorded-canonical-layout");
                return result;
            }

            var two = Fixture(2);
            var twoFrame = Frame(two);
            var twoRegions = Regions(two);
            var twoCanonical = Canonical(twoRegions, reference);
            var local = Publish(two, twoFrame, twoRegions, twoCanonical);
            CheckLocal(local, twoCanonical);
            var spans = overlay.CanonicalOutcomes.Single().Spans;
            var repeated = Publish(two, twoFrame.Clone(), twoRegions, twoCanonical);
            Require(repeated.RenderHash == local.RenderHash && overlay.CanonicalOutcomes.Single().Spans.SequenceEqual(spans),
                "Unchanged rendering must preserve accepted cuts and exact pixels.");
            var shifted = Publish(two, twoFrame, twoRegions, twoCanonical,
                new Drawing.Rectangle(capture.X, capture.Y + 20, capture.Width, capture.Height));
            Require(overlay.CanonicalOutcomes.Single().Spans.SequenceEqual(spans), "Verified relocation must preserve cuts.");

            var roomy = two with {
                Id = "canonical-roomy-tall",
                Regions = two.Regions.Select(region => region with { Bounds = region.Bounds with { Height = 160 } })
                    .Concat(Enumerable.Range(0, 3).Select(index => new RegionFixture("body-" + index,
                    new Box(80, 110 + index * 190, 40, 90), "body", "อ่าน"))).ToArray(),
                TextContainers = two.TextContainers.Select(container => container with { Bounds = container.Bounds with { Height = 250 } })
                    .Concat(Enumerable.Range(0, 3).Select(index => new ContainerFixture("body-" + index,
                        new Box(40, 80 + index * 190, 150, 150), true))).ToArray()
            };
            var roomyRegions = Regions(roomy);
            var roomyCanonical = Canonical(roomyRegions.Take(2).ToArray(), "ไป! กลับ!");
            string[] bodyTranslations = { "", "", "อ่าน", "อ่าน", "อ่าน" };
            int LetterHeight(RegionFixture region) => region.PassageId is null ? 30 : 12;
            var grown = Publish(roomy, Frame(roomy, LetterHeight), roomyRegions, roomyCanonical, translations: bodyTranslations);
            var grownCaptions = grown.Items.Where(item => item.Kind == "caption").ToDictionary(item => item.RegionId!);
            double bodySize = grownCaptions["body-0"].FontSize;
            Require(grownCaptions.Count == 5 && grownCaptions.Values.All(item => item.FontSize == bodySize)
                && bodySize > 12 && overlay.CanonicalOutcomes.Single().MeasuredDistributions <= 64,
                "Roomy canonical lobes must grow together to the page body size without creating a larger body tier.");
            var grownSpans = overlay.CanonicalOutcomes.Single().Spans;
            var constrained = roomy with {
                Id = "canonical-roomy-constrained",
                TextContainers = roomy.TextContainers.Select((container, index) => index == 1
                    ? container with { Bounds = new Box(540, 160, 65, 250) } : container).ToArray()
            };
            var constrainedResult = Publish(constrained, Frame(constrained, LetterHeight), roomyRegions, roomyCanonical,
                translations: bodyTranslations);
            var constrainedCaptions = constrainedResult.Items.Where(item => item.Kind == "caption").ToDictionary(item => item.RegionId!);
            Require(constrainedCaptions.Count == 5 && constrainedCaptions["lobe-0"].FontSize == constrainedCaptions["lobe-1"].FontSize
                && constrainedCaptions["lobe-0"].FontSize < bodySize
                && constrainedCaptions.Where(item => item.Key.StartsWith("body-", StringComparison.Ordinal)).All(item => item.Value.FontSize == bodySize)
                && overlay.CanonicalOutcomes.Single().Spans.SequenceEqual(grownSpans),
                "One constrained canonical lobe must limit shared growth while preserving accepted text and ordinary body sizes.");

            var three = Fixture(3);
            var threeFrame = Frame(three);
            var threeRegions = Regions(three);
            var threeCanonical = Canonical(threeRegions, reference + "! แล้วกลับบ้าน");
            var threeLocal = Publish(three, threeFrame, threeRegions, threeCanonical);
            CheckLocal(threeLocal, threeCanonical);
            var threeSpans = overlay.CanonicalOutcomes.Single().Spans;
            // Recovered source geometry, with fixed exact-N-line text: this tests placement, not semantic allocation.
            foreach (var (id, boxes) in new[] {
                ("help", new[] { new Box(309, 116, 125, 169), new Box(204, 111, 68, 72) }),
                ("offset", new[] { new Box(347, 104, 26, 119), new Box(203, 198, 129, 152) }),
                ("command", new[] { new Box(342, 116, 76, 211), new Box(201, 108, 29, 134) }),
                ("three-speech", new[] { new Box(526, 109, 69, 251), new Box(345, 109, 107, 225), new Box(205, 166, 68, 182) }),
                ("poem", new[] { new Box(426, 50, 44, 272), new Box(324, 165, 66, 271), new Box(201, 494, 116, 260) })
            })
            {
                // The poem is taller than the check display; scale the entire source geometry together.
                var sourceBoxes = boxes.Select(box => id == "poem"
                    ? new Box(box.X, box.Y * 2 / 3, box.Width, box.Height * 2 / 3) : box).ToArray();
                var recovered = Fixture(boxes.Length) with {
                    Id = "canonical-recovered-" + id,
                    Regions = sourceBoxes.Select((box, index) => new RegionFixture("lobe-" + index,
                        box, "source-" + index, "", "chain", index, boxes.Length)).ToArray(),
                    TextContainers = sourceBoxes.Select((box, index) => new ContainerFixture("lobe-" + index,
                        new Box(box.X - (Math.Max(120, box.Width + 24) - box.Width) / 2, box.Y - 12, Math.Max(120, box.Width + 24), box.Height + 24), true)).ToArray()
                };
                var recoveredRegions = Regions(recovered);
                var fixedText = string.Join("\n", new[] { "ช่วยด้วย", "รอก่อน", "กลับมา" }.Take(boxes.Length));
                var recoveredCanonical = Canonical(recoveredRegions, fixedText);
                var recoveredResult = Publish(recovered, Frame(recovered), recoveredRegions, recoveredCanonical);
                CheckLocal(recoveredResult, recoveredCanonical);
                var captions = recoveredResult.Items.Where(item => item.Kind == "caption").ToArray();
                for (int index = 0; index < sourceBoxes.Length; index++)
                {
                    var caption = captions.Single(item => item.RegionId == "lobe-" + index);
                    Require(recovered.TextContainers[index].Bounds.Drawing.Contains((caption.DrawnBounds ?? caption.Bounds).Drawing)
                        && caption.Text!.Replace("\r", "").Replace("\n", "") == fixedText.Split('\n')[index],
                        id + ": fixed block text must stay in its own lobe, without a junction-crossing line or margin caption.");
                }
            }
            var retained = threeRegions.Skip(1).Select(region => region with {
                VerifiedPassageContext = string.Join("\n", threeRegions.Select((source, order) => $"[{order + 1}] {source.Text}"))
            }).ToArray();
            var subsetCanonical = threeCanonical with { RegionIndices = ImmutableArray.Create(0, 1), SourceOrders = ImmutableArray.Create(1, 2) };
            var subset = Publish(three with { Id = "canonical-verified-subset", Regions = three.Regions.Skip(1).ToArray() },
                threeFrame, retained, subsetCanonical);
            Require(subset.Outcomes.All(outcome => outcome.Placement == "local")
                && overlay.CanonicalOutcomes.Single().Spans.SequenceEqual(threeSpans), "Verified subset must reuse original source-order spans.");

            var incomplete = twoRegions.Select((region, index) => index == 1 ? region with { TextCompleteness = SourceCompleteness.Incomplete } : region).ToArray();
            var pending = Publish(two with { Id = "canonical-incomplete" }, twoFrame, incomplete, twoCanonical);
            Require(pending.Items.Count == 0 && Pixels(pending.Rendered).AsSpan().SequenceEqual(Pixels(twoFrame)),
                "A failed sibling must remove every associated caption and cover, leaving all source pixels intact.");

            // One protected word has no break at all; a whole utterance with words now splits between them.
            var fallbackCanonical = Canonical(twoRegions, "น้องสาว");
            var fallback = Publish(two with { Id = "canonical-complete-fallback" }, twoFrame, twoRegions, fallbackCanonical);
            Require(fallback.Items.Count(item => item.Kind == "caption") == 1
                && CaptionText(fallback.Items.Single(item => item.Kind == "caption").Text) == fallbackCanonical.Translation.Text
                && fallback.Items.Count(item => item.Kind == "association-badge") == 2
                && fallback.Items.Where(item => item.Kind == "association-badge").Select(item => item.Text).Distinct().Count() == 1
                && fallback.Outcomes.All(outcome => outcome.Placement == "margin")
                && overlay.CanonicalOutcomes.Single().Placement == "local-placement-failure",
                "Impossible natural distribution must show one complete fallback with all associations and fail local placement.");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { Publish(two, twoFrame, twoRegions, twoCanonical, token: canceled.Token); throw new Exception("Cancellation was ignored."); }
            catch (OperationCanceledException) { }
            Require(((Canvas)overlay.Content).Children.OfType<Border>().Count(border => border.Uid == "association-badge") == 2,
                "Canceled planning must not partially replace the previous caption layer.");
            Console.WriteLine("PASS canonical-distribution: exact two/three-lobe spans, stable revisit/subset, shared roomy growth/constrained sibling, unit guards, bounded work, failed-sibling source preservation, complete fallback/all badges, cancellation.");
        }
        finally { overlay.Close(); }

        void CheckLocal(ReplayResult result, CanonicalPassageResult canonical)
        {
            var outcome = overlay.CanonicalOutcomes.Single();
            Require(result.Items.Count(item => item.Kind == "caption") == canonical.RegionIndices.Length
                && result.Outcomes.All(item => item.Placement == "local") && outcome.Placement == "local"
                && outcome.MeasuredDistributions <= 64
                && string.Concat(outcome.Spans.Select(span => span.Slice(canonical.Translation.Text))) == canonical.Translation.Text,
                "Actual local renderer must preserve complete ordered canonical text exactly once.");
            Require(result.Items.Where(item => item.Kind == "caption").Select(item => item.FontSize).Distinct().Count() == 1,
                "Connected body captions must retain the existing shared readable size.");
            foreach (var caption in result.Items.Where(item => item.Kind == "caption"))
                foreach (string unit in new[] { "พี่ชาย", "น้องสาว", "สองร้อยเมตร" })
                    Require(!caption.Text!.Contains(unit[..1] + "\r\n" + unit[1..], StringComparison.Ordinal),
                        "A canonical body line must not split protected relationship/numeric units.");
        }
    }
}
