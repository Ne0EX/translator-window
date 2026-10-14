"""Source-derived name glossary: dictionary readings of kanji proper nouns, transliterated into Thai.

The reading comes from the UniDic dictionary entry for the visible source token, not from story knowledge.
Unknown tokens are left to the model; a wrong common-word reading is the documented risk of this treatment.
"""

import re

KANJI = re.compile(r'[㐀-鿿豈-﫿]')
GLOSSARY_REVISION = 'unidic-names-v1'

_KANA = {
    'ア': 'a', 'イ': 'i', 'ウ': 'u', 'エ': 'e', 'オ': 'o',
    'カ': 'ka', 'キ': 'ki', 'ク': 'ku', 'ケ': 'ke', 'コ': 'ko', 'ガ': 'ga', 'ギ': 'gi', 'グ': 'gu', 'ゲ': 'ge', 'ゴ': 'go',
    'サ': 'sa', 'シ': 'shi', 'ス': 'su', 'セ': 'se', 'ソ': 'so', 'ザ': 'za', 'ジ': 'ji', 'ズ': 'zu', 'ゼ': 'ze', 'ゾ': 'zo',
    'タ': 'ta', 'チ': 'chi', 'ツ': 'tsu', 'テ': 'te', 'ト': 'to', 'ダ': 'da', 'ヂ': 'ji', 'ヅ': 'zu', 'デ': 'de', 'ド': 'do',
    'ナ': 'na', 'ニ': 'ni', 'ヌ': 'nu', 'ネ': 'ne', 'ノ': 'no', 'ハ': 'ha', 'ヒ': 'hi', 'フ': 'fu', 'ヘ': 'he', 'ホ': 'ho',
    'バ': 'ba', 'ビ': 'bi', 'ブ': 'bu', 'ベ': 'be', 'ボ': 'bo', 'パ': 'pa', 'ピ': 'pi', 'プ': 'pu', 'ペ': 'pe', 'ポ': 'po',
    'マ': 'ma', 'ミ': 'mi', 'ム': 'mu', 'メ': 'me', 'モ': 'mo', 'ヤ': 'ya', 'ユ': 'yu', 'ヨ': 'yo',
    'ラ': 'ra', 'リ': 'ri', 'ル': 'ru', 'レ': 're', 'ロ': 'ro', 'ワ': 'wa', 'ヲ': 'o',
}
_SMALL = {'ャ': 'a', 'ュ': 'u', 'ョ': 'o'}
_CONSONANT = {'': 'อ', 'k': 'ค', 'g': 'ก', 's': 'ซ', 'sh': 'ช', 'z': 'ซ', 'j': 'จ', 't': 'ต', 'ch': 'ช', 'ts': 'ส',
              'd': 'ด', 'n': 'น', 'h': 'ฮ', 'f': 'ฟ', 'b': 'บ', 'p': 'พ', 'm': 'ม', 'y': 'ย', 'r': 'ร', 'w': 'ว'}


def _syllables(kana):
    """Yields (consonant, vowel, long) with ン as ('n', '', False)."""
    out = []
    for char in kana:
        if char == 'ン':
            out.append(['n', '', False])
        elif char == 'ー' and out:
            out[-1][2] = True
        elif char in _SMALL and out:
            consonant = out[-1][0]
            out[-1][0] = consonant if consonant in ('sh', 'ch', 'j') else consonant + 'y'
            out[-1][1] = _SMALL[char]
        elif char in _KANA:
            roman = _KANA[char]
            consonant, vowel = roman[:-1], roman[-1]
            if out and consonant == '' and out[-1][1] and (vowel == out[-1][1] or (out[-1][1], vowel) in (('o', 'u'), ('e', 'i'))):
                out[-1][2] = True
            elif out and consonant == '' and vowel == 'i' and out[-1][1] == 'a':
                out[-1][1] = 'ai'
            else:
                out.append([consonant, vowel, False])
    return out


def transliterate(kana):
    syllables = _syllables(kana)
    thai = []
    for index, (consonant, vowel, long) in enumerate(syllables):
        if vowel == '':
            thai.append('น')
            continue
        final = index == len(syllables) - 1
        coda = index + 1 < len(syllables) and syllables[index + 1][1] == ''
        palatal = consonant.endswith('y') and consonant != 'y'
        base = consonant[:-1] if palatal else consonant
        c = 'ก' if base == 'k' and index > 0 else _CONSONANT[base]
        if palatal:
            vowel_form = {'a': 'เ{c}ีย', 'u': '{c}ิว', 'o': 'เ{c}ียว'}[vowel]
        elif vowel == 'ai':
            vowel_form = 'ไ{c}'
        elif vowel == 'a':
            vowel_form = '{c}ั' if coda else '{c}ะ' if final and not long else '{c}า'
        elif vowel == 'i':
            vowel_form = '{c}ี' if long else '{c}ิ'
        elif vowel == 'u':
            vowel_form = '{c}ู' if long else '{c}ุ'
        elif vowel == 'e':
            vowel_form = 'เ{c}ะ' if final and not long else 'เ{c}'
        else:
            vowel_form = '{c}' if coda and not long else 'โ{c}ะ' if final and not long else 'โ{c}'
        thai.append(vowel_form.format(c=c))
    return ''.join(thai)


_tagger = None


def available():
    try:
        import fugashi  # noqa: F401
        import unidic_lite  # noqa: F401
        return True
    except ImportError:
        return False


def identity():
    """Glossary identity reported with every canonical result; 'none' when the dictionary is not installed."""
    if not available():
        return 'none'
    import unidic_lite
    import vocabulary
    return f'{GLOSSARY_REVISION}+unidic-lite-{getattr(unidic_lite, "__version__", "1.0.8")}+{vocabulary.identity()}'


def glossary(text):
    """Returns [(source, thai)] for kanji proper nouns with dictionary readings, in first-seen order."""
    global _tagger
    if _tagger is None:
        import fugashi
        _tagger = fugashi.Tagger()
    found = {}
    for word in _tagger(text):
        feature = word.feature
        kana = getattr(feature, 'kana', None)
        if (feature.pos2 == '固有名詞' and feature.pos4 != '国' and KANJI.search(word.surface) and len(word.surface) >= 2
                and kana and kana != '*' and word.surface not in found):
            found[word.surface] = transliterate(kana)
    return list(found.items())


def self_check():
    expected = {'ウシダ': 'อุชิดะ', 'サイトウ': 'ไซโต', 'ケンタ': 'เคนตะ', 'エイダイ': 'เอได', 'ミサキ': 'มิซากิ',
                'タナカ': 'ตานากะ', 'ユウト': 'ยูโตะ', 'キョウコ': 'เคียวโกะ', 'カンナ': 'คันนะ', 'シュン': 'ชุน'}
    for kana, thai in expected.items():
        assert transliterate(kana) == thai, (kana, transliterate(kana), thai)


if __name__ == '__main__':
    self_check()
    print('names self-check passed')
