"""Synthesize an original soundtrack (music bed + transition sound design)
for the LumaCraft demo. Pure numpy/scipy synthesis, no external samples.

Usage: python -I scripts/make_soundtrack.py
Reads ../timeline.json, writes ../public/audio/soundtrack.wav
"""
import json
import math
from pathlib import Path

import numpy as np
from scipy import signal

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
TIMELINE = json.loads((ROOT / 'timeline.json').read_text(encoding='utf-8'))
OUT = ROOT / 'public' / 'audio' / 'soundtrack.wav'
OUT.parent.mkdir(parents=True, exist_ok=True)

SR = 48000
BASE_FPS = TIMELINE['baseFps']
TRANS = TIMELINE['transitionDuration']
SCENES = TIMELINE['scenes']

starts = []
cursor = 0
for i, scene in enumerate(SCENES):
    if i > 0:
        cursor -= TRANS
    starts.append(cursor / BASE_FPS)
    cursor += scene['duration']
TOTAL = cursor / BASE_FPS
print(f'total {TOTAL:.2f}s, scenes {len(SCENES)}')

N = int(round(TOTAL * SR))
music = np.zeros((N, 2), dtype=np.float64)
sfx = np.zeros((N, 2), dtype=np.float64)
rng = np.random.default_rng(20261214)


def mtof(m):
    return 440.0 * (2.0 ** ((m - 69) / 12.0))


def add_mono(buf, start_s, sig, gain=1.0, pan=0.0):
    if sig.ndim == 2:
        add_stereo(buf, start_s, sig, gain)
        return
    i0 = int(round(start_s * SR))
    if i0 >= len(buf):
        return
    if i0 < 0:
        sig = sig[-i0:]
        i0 = 0
    n = min(len(sig), len(buf) - i0)
    if n <= 0:
        return
    s = sig[:n] * gain
    ang = (pan + 1.0) * math.pi / 4.0
    buf[i0:i0 + n, 0] += s * math.cos(ang)
    buf[i0:i0 + n, 1] += s * math.sin(ang)


def add_stereo(buf, start_s, sig2, gain=1.0):
    i0 = int(round(start_s * SR))
    if i0 >= len(buf):
        return
    if i0 < 0:
        sig2 = sig2[-i0:]
        i0 = 0
    n = min(len(sig2), len(buf) - i0)
    if n <= 0:
        return
    buf[i0:i0 + n, 0] += sig2[:n, 0] * gain
    buf[i0:i0 + n, 1] += sig2[:n, 1] * gain


def env_asr(n, attack, release):
    e = np.ones(n)
    a = min(int(attack * SR), n)
    r = min(int(release * SR), n - a) if n > a else 0
    if a > 0:
        e[:a] = 0.5 - 0.5 * np.cos(np.linspace(0, math.pi, a))
    if r > 0:
        e[-r:] *= 0.5 + 0.5 * np.cos(np.linspace(0, math.pi, r))
    return e


def bandpass(sig, lo, hi, order=2):
    sos = signal.butter(order, [lo, hi], btype='band', fs=SR, output='sos')
    return signal.sosfilt(sos, sig)


# ----------------------------------------------------------------------------
# Scene styles
# ----------------------------------------------------------------------------
STYLES = {
    'PolicyIntro':   dict(pad=0.95, bright=0.55, bass='long',  bass_g=0.30, kick='none', kick_g=0.0,  hats=0.0,  hats16=False, arp='quarter', arp_g=0.30, bell=0.55, snare=0.0),
    'Scenario':      dict(pad=0.82, bright=0.75, bass='long',  bass_g=0.32, kick='half', kick_g=0.22, hats=0.35, hats16=False, arp='eighth',  arp_g=0.55, bell=0.35, snare=0.0),
    'Intro':         dict(pad=0.80, bright=0.85, bass='eighth', bass_g=0.36, kick='four', kick_g=0.46, hats=0.65, hats16=False, arp='eighth',  arp_g=0.85, bell=0.85, snare=0.35),
    'PainPoint':     dict(pad=0.78, bright=0.45, bass='pulse', bass_g=0.36, kick='half', kick_g=0.28, hats=0.22, hats16=False, arp='quarter', arp_g=0.25, bell=0.05, snare=0.0),
    'Camera':        dict(pad=0.72, bright=0.80, bass='eighth', bass_g=0.40, kick='four', kick_g=0.46, hats=0.62, hats16=False, arp='eighth',  arp_g=0.78, bell=0.40, snare=0.30),
    'Gallery':       dict(pad=0.72, bright=0.78, bass='eighth', bass_g=0.40, kick='four', kick_g=0.46, hats=0.66, hats16=False, arp='eighth',  arp_g=0.74, bell=0.40, snare=0.30),
    'Editor':        dict(pad=0.80, bright=0.70, bass='long',  bass_g=0.32, kick='half', kick_g=0.28, hats=0.32, hats16=False, arp='eighth',  arp_g=0.55, bell=0.60, snare=0.0),
    'HuaweiCompare': dict(pad=0.68, bright=0.82, bass='eighth', bass_g=0.42, kick='four', kick_g=0.48, hats=0.68, hats16=False, arp='eighth',  arp_g=0.82, bell=0.55, snare=0.32),
    'Transfer':      dict(pad=0.70, bright=0.80, bass='eighth', bass_g=0.42, kick='four', kick_g=0.48, hats=0.72, hats16=False, arp='eighth',  arp_g=0.78, bell=0.35, snare=0.32),
    'Remote':        dict(pad=0.80, bright=0.68, bass='long',  bass_g=0.32, kick='half', kick_g=0.28, hats=0.32, hats16=False, arp='eighth',  arp_g=0.52, bell=0.50, snare=0.0),
    'Grade':         dict(pad=0.70, bright=0.84, bass='eighth', bass_g=0.42, kick='four', kick_g=0.48, hats=0.68, hats16=False, arp='eighth',  arp_g=0.86, bell=0.58, snare=0.32),
    'Compare':       dict(pad=0.68, bright=0.85, bass='eighth', bass_g=0.44, kick='four', kick_g=0.52, hats=0.84, hats16=True,  arp='eighth',  arp_g=0.90, bell=0.42, snare=0.36),
    'Video':         dict(pad=0.68, bright=0.85, bass='eighth', bass_g=0.44, kick='four', kick_g=0.52, hats=0.88, hats16=True,  arp='eighth',  arp_g=0.86, bell=0.35, snare=0.36),
    'Workflow':      dict(pad=0.64, bright=0.86, bass='eighth', bass_g=0.44, kick='four', kick_g=0.50, hats=0.82, hats16=True,  arp='sixteenth', arp_g=0.95, bell=0.52, snare=0.34),
    'ModelManager':  dict(pad=0.64, bright=0.86, bass='eighth', bass_g=0.44, kick='four', kick_g=0.50, hats=0.80, hats16=True,  arp='eighth',  arp_g=0.88, bell=0.55, snare=0.32),
    'MultiEnd':      dict(pad=0.86, bright=0.66, bass='long',  bass_g=0.34, kick='half', kick_g=0.30, hats=0.36, hats16=False, arp='eighth',  arp_g=0.55, bell=0.62, snare=0.0),
    'OldPhone':      dict(pad=0.92, bright=0.60, bass='long',  bass_g=0.32, kick='half', kick_g=0.24, hats=0.24, hats16=False, arp='quarter', arp_g=0.38, bell=0.78, snare=0.0),
    'Cloud':         dict(pad=0.96, bright=0.55, bass='long',  bass_g=0.28, kick='none', kick_g=0.0,  hats=0.0,  hats16=False, arp='quarter', arp_g=0.28, bell=0.88, snare=0.0),
    'Outro':         dict(pad=0.95, bright=0.70, bass='long',  bass_g=0.32, kick='half', kick_g=0.22, hats=0.20, hats16=False, arp='quarter', arp_g=0.42, bell=0.92, snare=0.0),
}

scene_windows = []
for i, scene in enumerate(SCENES):
    end = starts[i] + scene['duration'] / BASE_FPS
    if i < len(SCENES) - 1:
        end_next = starts[i + 1]
        end = max(end, end_next)
    scene_windows.append((starts[i], end, scene['name']))
# The visible scene i actually runs until its own nominal end; transitions overlap.
nominal = []
for i, scene in enumerate(SCENES):
    nominal.append((starts[i] + (TRANS / BASE_FPS if i > 0 else 0), starts[i] + scene['duration'] / BASE_FPS, scene['name']))
# Simpler: at time t pick the latest scene whose (start + transition) <= t.

def style_at(t):
    idx = 0
    for i, (s, e, name) in enumerate(scene_windows):
        if t >= s + (TRANS / BASE_FPS if i > 0 else 0) - 1e-6:
            idx = i
    return STYLES[scene_windows[idx][2]], scene_windows[idx][2]


def window_at(t):
    idx = 0
    for i, w in enumerate(scene_windows):
        if t >= w[0] + (TRANS / BASE_FPS if i > 0 else 0) - 1e-6:
            idx = i
    return scene_windows[idx]


OUTRO_START = [s for s, e, n in scene_windows if n == 'Outro'][0]

CHORDS = [
    {'bass': 38, 'pad': [50, 57, 64, 69], 'arp': [62, 65, 69, 72, 74, 77]},        # Dm9
    {'bass': 34, 'pad': [46, 53, 57, 62, 65], 'arp': [58, 62, 65, 69, 70, 74]},    # Bbmaj7
    {'bass': 41, 'pad': [53, 57, 60, 64, 69], 'arp': [60, 65, 69, 72, 76, 77]},    # Fmaj7
    {'bass': 36, 'pad': [48, 55, 62, 64, 67], 'arp': [60, 62, 64, 67, 72, 74]},    # Cadd9
]
OUTRO_CHORD = {'bass': 38, 'pad': [50, 57, 62, 66, 69, 74], 'arp': [62, 66, 69, 74, 78, 81]}


def chord_at(t):
    if t >= OUTRO_START - 1e-6:
        return OUTRO_CHORD
    return CHORDS[int(t // 2.0) % 4]


# ----------------------------------------------------------------------------
# Instruments
# ----------------------------------------------------------------------------
def pad_voice(note, dur, bright, seed):
    n = int(dur * SR)
    t = np.arange(n) / SR
    local = np.random.default_rng(seed)
    out = np.zeros(n)
    for det, amp in [(-0.0013, 0.58), (0.0012, 0.46)]:
        f = mtof(note) * (1 + det)
        vibr = 1 + 0.0016 * np.sin(2 * np.pi * 0.19 * t + local.uniform(0, 6.28))
        phase = 2 * np.pi * f * np.cumsum(vibr) / SR
        out += amp * (np.sin(phase) + 0.42 * np.sin(2 * phase + 0.4) + 0.16 * bright * np.sin(3 * phase + 0.9))
    return out


def bass_note(note, dur, attack=0.01, release=0.08):
    n = int(dur * SR)
    t = np.arange(n) / SR
    f = mtof(note)
    sig = np.sin(2 * np.pi * f * t) + 0.38 * np.sin(2 * np.pi * 2 * f * t) + 0.14 * np.sin(2 * np.pi * 3 * f * t)
    return sig * env_asr(n, attack, release) * np.exp(-t / (dur * 1.6 + 0.05))


def pluck(note, dur=0.32):
    n = int(dur * SR)
    t = np.arange(n) / SR
    f = mtof(note)
    phase = 2 * np.pi * f * t
    sig = np.sin(phase) + 0.45 * np.sin(2 * phase) * np.exp(-t / 0.05) + 0.20 * np.sin(3 * phase) * np.exp(-t / 0.03)
    env = (1 - np.exp(-t / 0.004)) * np.exp(-t / 0.095)
    return sig * env


def bell(note, dur=2.4):
    n = int(dur * SR)
    t = np.arange(n) / SR
    f = mtof(note)
    sig = np.sin(2 * np.pi * f * t) + 0.35 * np.sin(2 * np.pi * 2.01 * f * t) * np.exp(-t / 0.6) + 0.16 * np.sin(2 * np.pi * 3.02 * f * t) * np.exp(-t / 0.35)
    env = (1 - np.exp(-t / 0.005)) * np.exp(-t / 0.85)
    return sig * env


def kick():
    n = int(0.32 * SR)
    t = np.arange(n) / SR
    f = 46 + 85 * np.exp(-t / 0.032)
    phase = 2 * np.pi * np.cumsum(f) / SR
    body = np.sin(phase) * np.exp(-t / 0.11)
    click = bandpass(rng.standard_normal(n), 1800, 5200) * np.exp(-t / 0.004) * 0.25
    return body + click


def snare():
    n = int(0.22 * SR)
    t = np.arange(n) / SR
    noise = bandpass(rng.standard_normal(n), 1100, 5200)
    body = np.sin(2 * np.pi * 185 * t) * np.exp(-t / 0.045)
    return (noise * np.exp(-t / 0.065) * 0.9 + body * 0.5)


def hat(open_=False):
    dur = 0.18 if open_ else 0.055
    n = int(dur * SR)
    t = np.arange(n) / SR
    noise = signal.sosfilt(signal.butter(2, 7200, btype='high', fs=SR, output='sos'), rng.standard_normal(n))
    return noise * np.exp(-t / (0.075 if open_ else 0.018))


def impact():
    dur = 2.4
    n = int(dur * SR)
    t = np.arange(n) / SR
    f = 36 + 50 * np.exp(-t / 0.09)
    boom = np.sin(2 * np.pi * np.cumsum(f) / SR) * np.exp(-t / 0.55)
    thump = signal.sosfilt(signal.butter(2, 180, btype='low', fs=SR, output='sos'), rng.standard_normal(n)) * np.exp(-t / 0.18) * 0.7
    shimmer = np.zeros(n)
    for note, amp in [(74, 0.25), (81, 0.18), (86, 0.12)]:
        shimmer += amp * np.sin(2 * np.pi * mtof(note) * t) * (1 - np.exp(-t / 0.02)) * np.exp(-t / 0.9)
    return (boom * 0.85 + thump + shimmer) * env_asr(n, 0.004, 0.4)


def riser(dur=1.6):
    n = int(dur * SR)
    t = np.arange(n) / SR
    p = t / dur
    noise = rng.standard_normal(n)
    band = signal.sosfilt(signal.butter(2, [500, 4500], btype='band', fs=SR, output='sos'), noise)
    sweep = np.sin(2 * np.pi * np.cumsum(180 + 520 * p ** 2) / SR)
    env = p ** 2.2 * (1 - np.clip((p - 0.94) / 0.06, 0, 1))
    return (band * 0.8 + sweep * 0.25) * env


def whoosh(dur=0.78, direction=1):
    n = int(dur * SR)
    t = np.arange(n) / SR
    p = t / dur
    noise = rng.standard_normal(n)
    lo = bandpass(noise, 220, 800)
    mid = bandpass(noise, 700, 2400)
    hi = bandpass(noise, 2000, 6200)
    env = np.sin(np.pi * p) ** 1.5
    w_lo = np.clip(1 - p * 1.7, 0, 1)
    w_mid = np.exp(-((p - 0.48) / 0.24) ** 2)
    w_hi = np.clip((p - 0.25) * 2.2, 0, 1) * (1 - np.clip((p - 0.82) * 5, 0, 1))
    sig = (lo * w_lo * 0.8 + mid * w_mid + hi * w_hi * 0.9) * env
    sig /= 2.2
    pan = direction * (p * 1.2 - 0.6)
    ang = (pan + 1) * math.pi / 4
    return np.stack([sig * np.cos(ang), sig * np.sin(ang)], axis=1)


# ----------------------------------------------------------------------------
# Arrangement loop
# ----------------------------------------------------------------------------
bar_idx = 0
t = 0.0
while t < TOTAL - 0.02:
    if t < OUTRO_START <= t + 2.0:
        seg_end = OUTRO_START
    else:
        seg_end = min(t + 2.0, TOTAL)
    seg_len = seg_end - t
    st, scene_name = style_at(t + 0.01)
    chord = chord_at(t + 0.01)
    bright = st['bright']

    # Emphasize the outro hit slightly differently: quieter kick under full pad
    pad_gain = 0.050 * st['pad']
    for j, note in enumerate(chord['pad']):
        note_dur = seg_len + 0.75
        voice = pad_voice(note, note_dur, bright, seed=bar_idx * 17 + j * 5 + int(note))
        env = env_asr(len(voice), 0.55 if seg_len >= 1.9 else 0.25, 0.8)
        pan = [-0.55, 0.45, -0.28, 0.6, 0.0, 0.32][j % 6]
        add_mono(music, t, voice * env, pad_gain, pan)

    # Bass
    bass_root = chord['bass']
    if st['bass'] == 'long':
        dur = max(0.4, seg_len - 0.06)
        sig = bass_note(bass_root, dur, attack=0.06, release=0.22)
        add_mono(music, t, sig, st['bass_g'] * 0.58, 0.0)
    elif st['bass'] == 'pulse':
        for k in range(int(round(seg_len / 0.25))):
            if k % 2 == 0 or k == 7:
                sig = bass_note(bass_root, 0.2, attack=0.008, release=0.05)
                add_mono(music, t + k * 0.25, sig, st['bass_g'] * 0.58 * (1.0 if k % 4 == 0 else 0.8), 0.0)
    else:  # eighth groove
        pattern = [1.0, 0.0, 0.72, 0.0, 0.95, 0.78, 0.0, 0.66]
        for k, vel in enumerate(pattern):
            if vel <= 0:
                continue
            note = bass_root + (12 if k == 5 else 0)
            sig = bass_note(note, 0.23, attack=0.006, release=0.05)
            add_mono(music, t + k * 0.25, sig, st['bass_g'] * 0.58 * vel, 0.0)

    # Drums
    if st['kick'] == 'four':
        for k in range(4):
            add_mono(music, t + k * 0.5, kick(), st['kick_g'] * 0.78 * (1.0 if k == 0 else 0.86), 0.0)
    elif st['kick'] == 'half':
        add_mono(music, t, kick(), st['kick_g'] * 0.78, 0.0)
        add_mono(music, t + 1.0, kick(), st['kick_g'] * 0.78 * 0.85, 0.0)

    if st['snare'] > 0:
        for k in (1, 3):
            add_mono(music, t + k * 0.5, snare(), 0.17 * st['snare'], 0.05)

    if st['hats'] > 0:
        for k in range(8):
            tt = t + k * 0.25
            vel = 0.55 if k % 2 == 1 else 0.32
            add_mono(music, tt, hat(open_=(k == 7)), 0.16 * st['hats'] * vel, -0.3 if k % 2 else 0.3)
        if st['hats16']:
            for k in range(16):
                tt = t + k * 0.125 + 0.0625
                add_mono(music, tt, hat(False), 0.085 * st['hats'] * (0.8 if k % 2 == 0 else 0.55), 0.34 if k % 2 else -0.34)

    # Arpeggio / plucks
    pool = chord['arp']
    arp_g = st['arp_g']
    arp_mode = st['arp']
    seq = [0, 2, 4, 1, 3, 5, 2, 4, 1, 3, 5, 2, 4, 0, 3, 5]
    if arp_mode == 'quarter':
        step, count = 0.5, int(round(seg_len / 0.5))
    elif arp_mode == 'eighth':
        step, count = 0.25, int(round(seg_len / 0.25))
    else:
        step, count = 0.125, int(round(seg_len / 0.125))
    for k in range(count):
        if arp_mode == 'eighth' and k % 8 == 1 and bar_idx % 2 == 0:
            continue
        if arp_mode == 'sixteenth' and k % 4 == 3 and bar_idx % 2 == 1:
            continue
        note = pool[seq[(k + bar_idx * 3) % len(seq)] % len(pool)]
        if scene_name in ('PainPoint',):
            note = pool[k % 2]
        vel = 1.0 if k % (8 if step == 0.125 else 4) == 0 else 0.72
        sig = pluck(note + 12, 0.34)
        gain = 0.235 * arp_g * vel * (0.8 if arp_mode == 'sixteenth' else 1.0)
        pan = 0.55 * (1 if k % 2 == 0 else -1)
        add_mono(music, t + k * step, sig, gain, pan)
        # ping-pong echo
        add_mono(music, t + k * step + 0.375, sig, gain * 0.30, -pan)
        add_mono(music, t + k * step + 0.75, sig, gain * 0.13, pan)

    # Bells
    if st['bell'] > 0 and seg_len >= 1.9:
        if bar_idx % 2 == 0 or scene_name in ('Intro', 'Outro', 'Cloud'):
            note = pool[(bar_idx * 2 + 3) % len(pool)] + 24
            bsig = bell(note, 2.6)
            pan = 0.55 if bar_idx % 4 == 0 else -0.5
            add_mono(music, t + 0.02, bsig, 0.105 * st['bell'], pan)
            add_mono(music, t + 0.4, bsig, 0.045 * st['bell'], -pan)

    t = seg_end
    bar_idx += 1

# ----------------------------------------------------------------------------
# Sound design: whooshes on every scene transition, impacts, risers, chimes
# ----------------------------------------------------------------------------
for i in range(1, len(SCENES)):
    center = starts[i] + (TRANS / BASE_FPS) / 2.0
    w = whoosh(0.8, direction=1 if i % 2 == 0 else -1)
    add_stereo(sfx, center - 0.4, w, 0.30 if SCENES[i]['transitionIn']['type'] != 'flip' else 0.36)

scene_start = {name: (s + (TRANS / BASE_FPS if i > 0 else 0)) for i, (s, e, name) in enumerate(scene_windows)}
# segment start = nominal visual start (sequence start) for impact alignment
seq_start = {scene['name']: starts[i] for i, scene in enumerate(SCENES)}

# Riser + impact into the brand intro
add_mono(sfx, scene_start['Intro'] - 1.55, riser(1.6), 0.22, 0.0)
add_mono(sfx, scene_start['Intro'], impact(), 0.50, 0.0)
for k, note in enumerate([74, 77, 81, 86]):
    add_mono(sfx, scene_start['Intro'] + 0.02 + k * 0.07, bell(note, 2.2), 0.16, (-0.5 + k * 0.33))

# Feature-section soft impacts
for name, g in [('Workflow', 0.34), ('MultiEnd', 0.30), ('Cloud', 0.22)]:
    add_mono(sfx, scene_start[name], impact(), g, 0.0)
    add_mono(sfx, scene_start[name] + 0.05, bell(81, 2.4), 0.10, 0.3)

# Riser into Workflow
add_mono(sfx, scene_start['Workflow'] - 1.3, riser(1.35), 0.16, -0.1)

# Outro resolve
add_mono(sfx, scene_start['Outro'], impact(), 0.42, 0.0)
for k, note in enumerate([74, 78, 81, 86, 90]):
    add_mono(sfx, scene_start['Outro'] + 0.03 + k * 0.085, bell(note, 3.0), 0.17, (-0.5 + k * 0.25))

# Soft tick accents while the comparison numbers count up
hwa = scene_start['HuaweiCompare']
for k in range(10):
    add_mono(sfx, hwa + 0.42 + k * 0.075, hat(False), 0.10 * (1 - k * 0.06), 0.2 if k % 2 else -0.2)

# Subtle startup chime on the policy page
for k, note in enumerate([62, 69, 74]):
    add_mono(sfx, 0.25 + k * 0.11, bell(note, 2.8), 0.10, (-0.3 + k * 0.3))

# ----------------------------------------------------------------------------
# Mix & master
# ----------------------------------------------------------------------------
def rms_db(x):
    return 20 * math.log10(max(1e-9, float(np.sqrt(np.mean(x ** 2)))))

def peak_db(x):
    return 20 * math.log10(max(1e-9, float(np.max(np.abs(x)))))

print('music rms/peak dB', round(rms_db(music), 2), round(peak_db(music), 2))
print('sfx   rms/peak dB', round(rms_db(sfx), 2), round(peak_db(sfx), 2))

# music sits around -21 dBFS RMS, sfx transients around -14..-8 dBFS peak
mix = music * 0.62 + sfx * 0.9
# master tone shaping: trim sub rumble, lift presence and air so it translates on laptop speakers
sos_hp = signal.butter(2, 34, btype='high', fs=SR, output='sos')
sos_presence = signal.butter(1, 1600, btype='high', fs=SR, output='sos')
low_band = signal.sosfilt(signal.butter(2, 110, btype='low', fs=SR, output='sos'), mix, axis=0)
presence_band = signal.sosfilt(sos_presence, mix, axis=0)
mix = signal.sosfilt(sos_hp, mix, axis=0) - 0.5 * low_band + 0.85 * presence_band
# gentle master fade-in and fade-out
fade_in = int(0.25 * SR)
fade_out = int(1.4 * SR)
mix[:fade_in] *= np.linspace(0, 1, fade_in)[:, None]
mix[-fade_out:] *= (np.linspace(1, 0, fade_out) ** 1.5)[:, None]
# soft limiter
mix = np.tanh(mix * 1.05) / 1.05
peak = float(np.max(np.abs(mix)))
if peak > 0.92:
    mix *= 0.92 / peak
print('mix peak dB', round(peak_db(mix), 2), 'rms dB', round(rms_db(mix), 2))

pcm = np.clip(mix * 32767.0, -32768, 32767).astype(np.int16)
import wave
with wave.open(str(OUT), 'wb') as wf:
    wf.setnchannels(2)
    wf.setsampwidth(2)
    wf.setframerate(SR)
    wf.writeframes(pcm.tobytes())
print('wrote', OUT, f'{OUT.stat().st_size/1024/1024:.1f} MB', f'{TOTAL:.2f}s')
