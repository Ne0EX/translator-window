"""Translator and editor rules applied around the model, the way a translator's term sheet and an editor's pass work.

Vocabulary: preferred Thai for Japanese terms, each optionally limited to passages whose context matches, supplied to
the model through Hy-MT2's documented terminology template. Editor: deterministic Thai typesetting rules applied to
every translation.
"""

import hashlib
import json
import re
from pathlib import Path

PATH = Path(__file__).with_name('vocabulary-ja-th.tsv')
SERIES = Path(__file__).with_name('series.json')
_entries = None
_digest = None
_series = None
_series_titles = None


def _entry(fields):
    if len(fields) < 2 or not str(fields[0]).strip() or not str(fields[1]).strip():
        return None
    context = re.compile(fields[2]) if len(fields) > 2 and str(fields[2]).strip() else None
    wrong = [item.strip() for item in fields[3].split('|') if item.strip()] if len(fields) > 3 else []
    return fields[0].strip(), fields[1].strip(), context, sorted(wrong, key=len, reverse=True)


def series_entries(tag):
    """The session's series term sheet (names, the series' own vocabulary); empty for an unknown series."""
    global _series, _series_titles
    if _series is None:
        profiles = json.loads(SERIES.read_text(encoding='utf-8')) if SERIES.is_file() else []
        sheets = {profile['tag']: [entry for entry in map(_entry, profile.get('vocabulary', [])) if entry]
                  for profile in profiles}
        titles = {}
        for profile in profiles:
            title = profile.get('match')
            entries = [entry for entry in sheets[profile['tag']] if entry[0] == title and entry[2] is None]
            if len(entries) == 1 and re.escape(title) == title:
                titles[profile['tag']] = (title, entries[0][1])
        _series_titles, _series = titles, sheets
    return _series.get(tag or '', [])


def _load():
    global _entries, _digest
    if _entries is None:
        data = PATH.read_bytes() if PATH.is_file() else b''
        _digest = hashlib.sha256(data).hexdigest()[:8]
        entries = []
        for line in data.decode('utf-8').splitlines():
            if not line.strip() or line.startswith('#'):
                continue
            entry = _entry(line.split('\t'))
            if entry:
                entries.append(entry)
        _entries = sorted(entries, key=lambda entry: -len(entry[0]))
    return _entries


def identity():
    _load()
    series = hashlib.sha256(SERIES.read_bytes()).hexdigest()[:4] if SERIES.is_file() else '0000'
    return f'vocab-{_digest}{series}'


def _sheet(series):
    # The series sheet comes first: a series' own reading of a term overrides the general one.
    own = series_entries(series)
    terms = {entry[0] for entry in own}
    return sorted(own + [entry for entry in _load() if entry[0] not in terms], key=lambda entry: -len(entry[0]))


def matches(text, context='', series=None):
    """[(term, thai)] for terms in text whose context rule holds for text plus its passage; inner terms are skipped."""
    passage = text + '\n' + context
    found, covered = [], []
    for term, thai, rule, _ in _sheet(series):
        start = text.find(term)
        if start < 0 or (rule is not None and not rule.search(passage)):
            continue
        span = (start, start + len(term))
        if any(a <= span[0] and span[1] <= b for a, b in covered):
            continue
        covered.append(span)
        found.append((term, thai))
    return found


_THAI = '฀-๿'


def edit(thai, source='', context='', series=None):
    """Editor pass: enforce the term sheet where the model ignored it, drop Thai's non-existent sentence-final
    period, and space a ?/! before the next sentence."""
    sheet = _sheet(series)
    title = _series_titles.get(series or '')
    if thai.strip() and title is not None and source == title[0]:
        return title[1]
    wrongs = {term: (preferred, wrong) for term, preferred, _, wrong in sheet}
    for term, preferred in matches(source, context, series) if source else []:
        aliases = wrongs[term][1]
        if aliases:
            alternatives = sorted({preferred, *aliases}, key=len, reverse=True)
            thai = re.sub('|'.join(map(re.escape, alternatives)), lambda _: preferred, thai)
    # A male speaker's own words (俺, 僕, ぜ, だろ) never carry the female polite particles.
    male = bool(source) and re.search(r'俺|僕|だぜ|ぜ[!！?？]|だろ', source) is not None
    # ...and a female speaker's (あたし, わよ, かしら, のよ) never carry ครับ (ผม stays: it also means hair).
    female = not male and bool(source) and re.search(r'あたし|わよ|わね|かしら|のよ[!！?？。…]|のよ$', source) is not None
    lines = []
    for line in thai.split('\n'):
        # Slash alternatives are a translator's note, not lettering: keep the first reading.
        line = re.sub(rf'([{_THAI}]+)/[{_THAI}]+', r'\1', line)
        if male:
            line = re.sub(r'นะคะ(?=[\s!?！？…]|$)', 'นะ', line)
            line = re.sub(rf'(?<=[{_THAI}])(ค่ะ|คะ)(?=[\s!?！？…]|$)', '', line)
        if female:
            line = re.sub(r'นะครับ(?=[\s!?！？…]|$)', 'นะ', line)
            line = re.sub(rf'(?<=[{_THAI}])ครับ(?=[\s!?！？…]|$)', '', line)
        line = re.sub(rf'(?<=[{_THAI}])\.(?=\s|$)', '', line)
        line = re.sub(rf'([?!？！]+)(?=[{_THAI}])', r'\1 ', line)
        lines.append(re.sub(r'[ \t]{2,}', ' ', line).strip())
    return '\n'.join(lines)


def self_check():
    assert edit('ฉันเลย.') == 'ฉันเลย', edit('ฉันเลย.')
    assert edit('เป็นยังไงบ้าง?คิดว่า') == 'เป็นยังไงบ้าง? คิดว่า'
    assert edit('…ครับ...') == '…ครับ...', 'ellipses survive'
    assert edit('A.cos') == 'A.cos', 'Latin periods survive'
    romance = matches('最愛の執事を攻略する話')
    assert ('攻略', 'พิชิตใจ') in romance and ('執事', 'พ่อบ้าน') in romance, romance
    assert ('攻略', 'พิชิตใจ') not in matches('このダンジョンを攻略する'), 'context rule limits a genre term'
    assert matches('恋愛ポンコツなお嬢様が') == [('恋愛ポンコツ', 'ไม่เอาไหนเรื่องความรัก'), ('お嬢様', 'คุณหนู')]
    fixed = edit('เอาชนะพ่อบ้านผู้เป็นที่รักของฉันให้ได้', '最愛の執事を攻略する')
    assert fixed == 'พิชิตใจพ่อบ้านสุดที่รักของฉันให้ได้', fixed
    assert edit('เอาชนะศัตรู', 'このダンジョンを攻略する') == 'เอาชนะศัตรู', 'replacements follow the context rule'
    assert edit('สาวน้อยที่ไม่เอาไหน', '恋愛ポンコツなお嬢様が') == 'คุณหนูที่ไม่เอาไหน'
    assert edit('คำชม/คำพูดที่ดี') == 'คำชม'
    assert edit('ฉันทำได้ค่ะ!', '俺がやるぜ!') == 'ฉันทำได้!' and edit('ไปกันนะคะ', '行くぞ、だろ') == 'ไปกันนะ'
    assert edit('ฉันทำได้ค่ะ', 'わたしがやる') == 'ฉันทำได้ค่ะ', 'a female speaker keeps her particles'
    assert edit('ฉันไม่รู้ครับ!', 'あたし知らないわよ!') == 'ฉันไม่รู้!' and edit('ไปนะครับ', '行くのよ!') == 'ไปนะ'
    assert edit('ผมไม่รู้ครับ', '僕は知らない') == 'ผมไม่รู้ครับ', 'a male speaker keeps his particles'
    assert ('レン', 'เรน') in matches('レンは?', series='zarame-no-koi') and not matches('レンは?'), 'series names stay in their series'
    title, preferred = 'まだ君を見上げてる', 'ยังคงเงยหน้ามองเธออยู่'
    assert edit('ผิด', title, series='mada-kimi-wo-miageteru') == preferred
    assert edit('ผิด', title, series='zarame-no-koi') == 'ผิด'
    assert edit('ผิด', title) == 'ผิด' and edit('ผิด', title + '続き', series='mada-kimi-wo-miageteru') == 'ผิด'
    assert edit('ผิด', title + '続き') == 'ผิด'
    assert edit('ผิด', '啓太', series='mada-kimi-wo-miageteru') == 'ผิด'
    assert edit('', title, series='mada-kimi-wo-miageteru') == ''



if __name__ == '__main__':
    self_check()
    print('vocabulary self-check passed')
