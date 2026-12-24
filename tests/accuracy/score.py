"""Score a run, and compare it with the base branch: score.py <reference.json> <run.json> [base run.json]

English is scored in words (WER), Korean in characters (CER). Exits 1 when the
error rate is above a fixed ceiling, or when the 95 % interval of the
difference against the base run lies entirely above zero.
"""
import json, re, sys, unicodedata
import jiwer, numpy as np
from whisper_normalizer.english import EnglishTextNormalizer

# Far above the rates measured when this was added: these catch a break, not a drift.
CEILING = {'en': 45.0, 'ko': 20.0}
FILLERS = re.compile(r'\b(mm-?hmm|uh-?huh|mm|hmm|um|uh|yeah)\b')
english = EnglishTextNormalizer()


def tokens(text, language):
    if language == 'en': return english(FILLERS.sub(' ', text.lower())).split()
    return list(re.sub(r'[^0-9a-z\uac00-\ud7a3]', '', unicodedata.normalize('NFKC', text).lower()))


def errors(reference, run, language):
    """Errors counted at each reference token, so two runs can be compared place by place."""
    hypothesis = tokens(' '.join(l['text'] for l in sorted(run['lines'], key=lambda l: l['start'])), language)
    count = np.zeros(len(reference))
    if not hypothesis: return count + 1
    for a in jiwer.process_words(' '.join(reference), ' '.join(hypothesis)).alignments[0]:
        if a.type in ('substitute', 'delete'): count[a.ref_start_idx:a.ref_end_idx] += 1
        elif a.type == 'insert': count[min(a.ref_start_idx, len(count) - 1)] += a.hyp_end_idx - a.hyp_start_idx
    return count


def interval(difference, block=60):
    """95 % interval of the mean difference, resampling blocks because errors come in bursts."""
    k = len(difference) // block
    blocks = difference[:k * block].reshape(k, block).mean(axis=1)
    picks = np.random.default_rng(1).integers(0, k, (4000, k))
    return np.percentile(blocks[picks].mean(axis=1) * 100, [2.5, 97.5])


if __name__ == '__main__':
    run = json.load(open(sys.argv[2], encoding='utf-8'))
    language = run['language']
    lines = [t for at, t in json.load(open(sys.argv[1], encoding='utf-8')) if at < run['seconds']]
    reference = tokens(' '.join(lines), language)
    mine = errors(reference, run, language)
    rate = mine.mean() * 100
    print(f"{run['model']} {language}: {rate:.1f}% errors over {len(reference)} tokens, RTF {run['rtf']:.2f}")
    failed = rate > CEILING[language]
    if failed: print(f'::error::{language} error rate {rate:.1f}% is above the {CEILING[language]:.0f}% ceiling')

    if len(sys.argv) > 3:
        base = json.load(open(sys.argv[3], encoding='utf-8'))
        theirs = errors(reference, base, language)
        low, high = interval(mine - theirs)
        print(f"base: {theirs.mean() * 100:.1f}%, RTF {base['rtf']:.2f}; "
              f"difference {rate - theirs.mean() * 100:+.1f} points [{low:+.1f}, {high:+.1f}]")
        if low > 0:
            print(f'::error::{language} recognition got worse: {low:+.1f} to {high:+.1f} points')
            failed = True
    sys.exit(1 if failed else 0)
