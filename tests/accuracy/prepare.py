"""Build the test audio: prepare.py <en|ko> <downloads dir> <output dir>

en: AMI meetings, one distant microphone, 200 s from each of nine meetings.
ko: FLEURS sentences read aloud, laid end to end and played into a simulated
    room (0.5 s reverberation, noise at -15 dB). Not a real meeting.
Both are CC BY 4.0 and fixed by seed, so every run scores the same audio.
"""
import csv, io, json, os, re, sys, tarfile, urllib.request
import numpy as np, pyarrow.parquet as pq, soundfile as sf
from scipy.signal import fftconvolve

RATE = 16000
MINUTES = 30
AMI = 'https://huggingface.co/datasets/edinburghcstr/ami/resolve/main/sdm/test-0000{}-of-00004.parquet'
FLEURS = 'https://huggingface.co/datasets/google/fleurs/resolve/main/data/ko_kr/'


def fetch(url, folder, name):
    path = os.path.join(folder, name)
    if not os.path.exists(path):
        os.makedirs(folder, exist_ok=True)
        print('downloading', url)
        urllib.request.urlretrieve(url, path + '.part')
        os.replace(path + '.part', path)
    return path


def english(downloads, rng):
    audio, marks, text, offset, each = [], [], [], 0, 200
    for shard in (0, 2):
        path = fetch(AMI.format(shard), downloads, f'ami-{shard}.parquet')
        index = pq.read_table(path, columns=['meeting_id', 'begin_time']).to_pylist()
        for meeting in sorted({r['meeting_id'] for r in index}):
            begin = min(r['begin_time'] for r in index if r['meeting_id'] == meeting) + 120
            rows = [r for r in pq.read_table(path, filters=[('meeting_id', '=', meeting)]).to_pylist()
                    if r['begin_time'] >= begin and r['end_time'] <= begin + each]
            rows.sort(key=lambda r: r['begin_time'])
            x, used, last = np.zeros(each * RATE), np.zeros(each * RATE, bool), None
            if offset: marks.append(offset)
            for r in rows:
                samples, _ = sf.read(io.BytesIO(r['audio']['bytes']))
                at = int((r['begin_time'] - begin) * RATE)
                n = min(len(samples), len(x) - at)
                x[at:at + n], used[at:at + n] = samples[:n], True
                if r['end_time'] - r['begin_time'] > 1.5:      # a turn, not an "mm-hmm"
                    if last not in (None, r['speaker_id']): marks.append(offset + r['begin_time'] - begin)
                    last = r['speaker_id']
                text.append((offset + r['begin_time'] - begin, r['text']))
            # Stretches the dataset leaves out get that microphone's own noise floor.
            frames = [np.sqrt(np.mean(x[k:k + 320] ** 2)) for k in range(0, len(x) - 320, 320) if used[k:k + 320].all()]
            x[~used] = rng.normal(0, np.percentile(frames, 5), (~used).sum())
            audio.append(x)
            offset += each
    return np.concatenate(audio), marks, text


def korean(downloads, rng):
    tsv = fetch(FLEURS + 'test.tsv', downloads, 'fleurs-ko.tsv')
    rows = {r[1]: r for r in csv.reader(open(tsv, encoding='utf-8'), delimiter='\t', quoting=csv.QUOTE_NONE)}
    tar = tarfile.open(fetch(FLEURS + 'audio/test.tar.gz', downloads, 'fleurs-ko.tar.gz'))
    files = sorted((m for m in tar.getmembers() if m.name.endswith('.wav')), key=lambda m: m.name)
    rng.shuffle(files)
    audio, marks, text, seen, position = [], [], [], set(), 0
    for member in files:
        row = rows.get(member.name.split('/')[-1])
        if row is None or row[0] in seen: continue
        seen.add(row[0])
        s, _ = sf.read(io.BytesIO(tar.extractfile(member).read()))
        s = s / (np.sqrt(np.mean(s ** 2)) + 1e-9) * 0.05 * 10 ** (rng.uniform(-6, 3) / 20)
        if position: marks.append(position / RATE)
        # The reference glosses names in brackets that nobody reads out.
        text.append((position / RATE, re.sub(r'\([^)]*\)', ' ', row[2])))
        gap = np.zeros(int(rng.uniform(.1, .6) * RATE))
        audio += [s, gap]
        position += len(s) + len(gap)
        if position > MINUTES * 60 * RATE: break
    dry = np.concatenate(audio)
    n = RATE // 2
    room = rng.normal(size=n) * np.exp(-6.9 * np.arange(n) / n)
    room *= .7 / np.sqrt((room ** 2).sum())
    room[0] = 1
    wet = fftconvolve(dry, room)[:len(dry)]
    noise = np.fft.rfft(rng.normal(size=len(wet))) / np.maximum(np.fft.rfftfreq(len(wet), 1 / RATE), 60) ** .8
    noise = np.fft.irfft(noise, len(wet))
    wet += noise / np.sqrt(np.mean(noise ** 2)) * np.sqrt(np.mean(wet ** 2)) * 10 ** (-15 / 20)
    return wet * .02 / np.sqrt(np.mean(wet ** 2)), marks, text


if __name__ == '__main__':
    language, downloads, out = sys.argv[1:4]
    os.makedirs(out, exist_ok=True)
    audio, marks, text = {'en': english, 'ko': korean}[language](downloads, np.random.default_rng(7))
    sf.write(f'{out}/{language}.wav', audio, RATE, subtype='PCM_16')
    json.dump(marks, open(f'{out}/{language}.marks.json', 'w'))
    json.dump(text, open(f'{out}/{language}.reference.json', 'w', encoding='utf-8'), ensure_ascii=False)
    print(language, f'{len(audio) / RATE:.0f} s, {len(marks)} marks, {len(text)} reference lines')
