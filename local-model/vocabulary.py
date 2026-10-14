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


def _load():
    global _entries, _digest
    if _entries is None:
        data = PATH.read_bytes() if PATH.is_file() else b''
        _digest = hashlib.sha256(data).hexdigest()[:8]
        entries = []
        for line in data.decode('utf-8').splitlines():
            if not line.strip() or line.startswith('#'):
                continue
            fields = line.split('\t')
            if len(fields) < 2 or not fields[0].strip() or not fields[1].strip():
                continue
            context = re.compile(fields[2]) if len(fields) > 2 and fields[2].strip() else None
            wrong = [item.strip() for item in fields[3].split('|') if item.strip()] if len(fields) > 3 else []
            entries.append((fields[0].strip(), fields[1].strip(), context, sorted(wrong, key=len, reverse=True)))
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


def edit(thai, source='', context=''):
    """Editor pass: enforce the term sheet where the model ignored it, drop Thai's non-existent sentence-final
    period, and space a ?/! before the next sentence."""
    wrongs = {term: (preferred, wrong) for term, preferred, _, wrong in _load()}
    for term, preferred in matches(source, context) if source else []:
        if preferred in thai:
            continue
        for candidate in wrongs[term][1]:
            if candidate in thai:
                thai = thai.replace(candidate, preferred, 1)
                break
    lines = []
    for line in thai.split('\n'):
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


if __name__ == '__main__':
    self_check()
    print('vocabulary self-check passed')
