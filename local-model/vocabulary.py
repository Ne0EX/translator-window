"""Translator and editor rules applied around the model, the way a translator's term sheet and an editor's pass work.

Vocabulary: preferred Thai for Japanese terms, each optionally limited to passages whose context matches, supplied to
the model through Hy-MT2's documented terminology template. Editor: deterministic Thai typesetting rules applied to
every translation.
"""

import hashlib
import re
from pathlib import Path

PATH = Path(__file__).with_name('vocabulary-ja-th.tsv')
_entries = None
_digest = None


def _entry(fields):
    if len(fields) < 2 or not str(fields[0]).strip() or not str(fields[1]).strip():
        return None
    context = re.compile(fields[2]) if len(fields) > 2 and str(fields[2]).strip() else None
    wrong = [item.strip() for item in fields[3].split('|') if item.strip()] if len(fields) > 3 else []
    return fields[0].strip(), fields[1].strip(), context, sorted(wrong, key=len, reverse=True)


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
    return f'vocab-{_digest}'


def matches(text, context=''):
    """[(term, thai)] for terms in text whose context rule holds for text plus its passage; inner terms are skipped."""
    passage = text + '\n' + context
    found, covered = [], []
    for term, thai, rule, _ in _load():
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


def edit(thai, source='', context='', terms=True):
    """Editor pass: enforce the term sheet where the model ignored it, drop Thai's non-existent sentence-final
    period, and space a ?/! before the next sentence."""
    wrongs = {term: (preferred, wrong) for term, preferred, _, wrong in _load()} if terms else {}
    for term, preferred in matches(source, context) if source and terms else []:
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
    assert edit('คำชม/คำพูดที่ดี') == 'คำชม'
    assert edit('ฉันทำได้ค่ะ!', '俺がやるぜ!') == 'ฉันทำได้!' and edit('ไปกันนะคะ', '行くぞ、だろ') == 'ไปกันนะ'
    assert edit('ฉันทำได้ค่ะ', 'わたしがやる') == 'ฉันทำได้ค่ะ', 'a female speaker keeps her particles'
    assert edit('ฉันไม่รู้ครับ!', 'あたし知らないわよ!') == 'ฉันไม่รู้!' and edit('ไปนะครับ', '行くのよ!') == 'ไปนะ'
    assert edit('ผมไม่รู้ครับ', '僕は知らない') == 'ผมไม่รู้ครับ', 'a male speaker keeps his particles'
    # A short kana term must not fire inside a longer word: どいてっ (move aside) is not いてっ (ouch).
    assert not any(term == 'いてっ' for term, _ in matches('そこどいてっ')), matches('そこどいてっ')
    assert ('いてっ', 'โอ๊ย') in matches('いてっ!') and ('いてっ', 'โอ๊ย') in matches('あ、いてっ')



if __name__ == '__main__':
    self_check()
    print('vocabulary self-check passed')
