"""Record the LumaCraft before/after divider demo (real primary screen).

State expected before running (verified by detection, never guessed):
  app maximized, 100% fit, divider parked at the far right.
The script ABORTS instead of dragging if the grip ring is not found.

Recorded sequence:
  1. slow right -> left sweep across the whole photo (phase 1, approved)
  2. settle exactly in the middle, release
  3. wheel-zoom at the photo center (~249%)
  4. phase 2: large left -> right -> center nudge of the divider
"""

from __future__ import annotations

import ctypes
import subprocess
import time
import sys

from PIL import ImageGrab

FFMPEG = r"D:\softwares\ffmpeg\bin\ffmpeg.exe"
OUT = r"D:\AI\ICT\demo\public\compare_demo.mp4"
DURATION = 32

SCREEN_W, SCREEN_H = 2560, 1440
CONTENT_LEFT, CONTENT_RIGHT = 770.0, 1350.0
CONTENT_CENTER = ((CONTENT_LEFT + CONTENT_RIGHT) / 2.0, 703.5)
ZOOM_NOTCHES = 8
NUDGE = 220  # physical px, phase-2 amplitude per side

user32 = ctypes.windll.user32
try:
    ctypes.windll.shcore.SetProcessDpiAwareness(2)
except Exception:
    user32.SetProcessDPIAware()


def move(x: float, y: float) -> None:
    user32.SetCursorPos(int(round(x)), int(round(y)))


def mouse_down() -> None:
    user32.mouse_event(0x0002, 0, 0, 0, 0)


def mouse_up() -> None:
    user32.mouse_event(0x0004, 0, 0, 0, 0)


def wheel(notches: int) -> None:
    user32.mouse_event(0x0800, 0, 0, ctypes.c_int(120 * notches), 0)


def ease(t: float) -> float:
    return t * t * (3.0 - 2.0 * t)


def glide(start, end, duration: float, steps: int = 160) -> None:
    x0, y0 = start
    x1, y1 = end
    begin = time.perf_counter()
    for i in range(1, steps + 1):
        t = i / steps
        e = ease(t)
        move(x0 + (x1 - x0) * e, y0 + (y1 - y0) * e)
        delay = begin + duration * t - time.perf_counter()
        if delay > 0:
            time.sleep(delay)


def detect_grip(expected, half, size_min, size_max):
    img = ImageGrab.grab()
    px = img.load()
    w, h = img.size
    ex, ey = expected
    x0, x1 = max(0, int(ex - half)), min(w, int(ex + half))
    y0, y1 = max(0, int(ey - half)), min(h, int(ey + half))
    pts = []
    for y in range(y0, y1, 2):
        for x in range(x0, x1, 2):
            r, g, b = px[x, y][:3]
            # Accent ring only: saturated blue-violet (HSV), which excludes
            # the low-saturation blue shadows on white shirts/plaid.
            mx = max(r, g, b)
            mn = min(r, g, b)
            if mx >= 200 and mn >= 40:
                sat = (mx - mn) / mx
                if sat >= 0.45 and b == mx:
                    hue = 240 + 60 * (r - g) / (mx - mn)
                    if 200 <= hue <= 265:
                        pts.append((x, y))
    if not pts:
        return None
    cell = 8
    grid = {}
    for x, y in pts:
        grid.setdefault((x // cell, y // cell), []).append((x, y))
    seen = set()
    clusters = []
    for key in grid:
        if key in seen:
            continue
        stack = [key]
        seen.add(key)
        comp = []
        while stack:
            k = stack.pop()
            comp.extend(grid[k])
            for dx in (-1, 0, 1):
                for dy in (-1, 0, 1):
                    nk = (k[0] + dx, k[1] + dy)
                    if nk in grid and nk not in seen:
                        seen.add(nk)
                        stack.append(nk)
        clusters.append(comp)
    best = None
    for c in clusters:
        xs = [p[0] for p in c]
        ys = [p[1] for p in c]
        cw = max(xs) - min(xs)
        ch = max(ys) - min(ys)
        if cw < size_min or ch < size_min or cw > size_max or ch > size_max:
            continue
        if abs(cw - ch) > max(6, cw * 0.18):
            continue
        cx = (min(xs) + max(xs)) / 2.0
        cy = (min(ys) + max(ys)) / 2.0
        # Grip center is white but the "< >" glyphs sit on it, so require a
        # white fraction in a small patch instead of a single white pixel.
        rad = max(3, int(min(cw, ch) * 0.2))
        white = 0
        total = 0
        for dy in range(-rad, rad + 1):
            for dx in range(-rad, rad + 1):
                if dx * dx + dy * dy > rad * rad:
                    continue
                rr, gg, bb = px[int(cx) + dx, int(cy) + dy][:3]
                total += 1
                if min(rr, gg, bb) >= 200:
                    white += 1
        if total == 0 or white / total < 0.10:
            continue
        dist = (cx - ex) ** 2 + (cy - ey) ** 2
        if best is None or dist < best[0]:
            best = (dist, cx, cy, cw, ch)
    if best is None:
        return None
    return best[1], best[2], best[3], best[4]


def enum_windows():
    EnumProc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    wins = []

    def cb(hwnd, lparam):
        n = user32.GetWindowTextLengthW(hwnd)
        if n:
            buf = ctypes.create_unicode_buffer(n + 1)
            user32.GetWindowTextW(hwnd, buf, n + 1)
            wins.append((hwnd, buf.value))
        return True

    user32.EnumWindows(EnumProc(cb), 0)
    return wins


START = time.perf_counter()


def log(message: str) -> None:
    print(f"[{time.perf_counter() - START:.2f}s] {message}", flush=True)


def main() -> int:
    wins = enum_windows()
    term = next((h for h, t in wins if "华为" in t or "ICT" in t), None)
    app = next((h for h, t in wins if t.startswith("LumaCraft")), None)
    if term:
        user32.ShowWindow(term, 6)
    if app:
        user32.ShowWindow(app, 3)
        user32.SetForegroundWindow(app)
    time.sleep(0.8)
    if app and user32.GetForegroundWindow() != app:
        user32.SetCursorPos(600, 18)
        user32.mouse_event(0x0002, 0, 0, 0, 0)
        time.sleep(0.05)
        user32.mouse_event(0x0004, 0, 0, 0, 0)
        time.sleep(0.4)

    # Expected start: fit zoom + divider at the far right.
    found = detect_grip((CONTENT_RIGHT - 12, 706.0), 90, 18, 60)
    if found is None:
        log("prep: reset fit view")
        user32.SetCursorPos(498, 184)
        time.sleep(0.15)
        mouse_down()
        time.sleep(0.05)
        mouse_up()
        time.sleep(1.0)
        hub = detect_grip(CONTENT_CENTER, 90, 18, 60)
        if hub is None:
            log("ABORT: divider grip not found after fit; no drag performed")
            return 2
        hx, hy, hw, hh = hub
        log(f"prep grip {hx:.1f},{hy:.1f} ({hw:.0f}x{hh:.0f})")
        move(hx, hy)
        time.sleep(0.15)
        mouse_down()
        time.sleep(0.08)
        glide((hx, hy), (CONTENT_RIGHT + 500, hy), 0.9)
        mouse_up()
        time.sleep(0.8)
        found = detect_grip((CONTENT_RIGHT - 12, 706.0), 90, 18, 60)
        if found is None:
            log("ABORT: grip did not reach the right edge")
            return 2
    gx, gy, cw, ch = found
    log(f"grip verified at {gx:.1f},{gy:.1f} ({cw:.0f}x{ch:.0f})")

    cmd = [
        FFMPEG, "-y", "-v", "error",
        "-f", "gdigrab", "-framerate", "30",
        "-offset_x", "0", "-offset_y", "0",
        "-video_size", f"{SCREEN_W}x{SCREEN_H}",
        "-i", "desktop",
        "-c:v", "libx264", "-preset", "veryfast", "-crf", "18",
        "-pix_fmt", "yuv420p", "-movflags", "+faststart",
        "-t", str(DURATION), OUT,
    ]
    proc = subprocess.Popen(cmd, stdin=subprocess.DEVNULL, creationflags=0x08000000)
    log("recording started")
    time.sleep(1.5)

    found = detect_grip((gx, gy), 60, 18, 60)
    if found is not None:
        gx, gy = found[0], found[1]
    move(gx, gy)
    time.sleep(0.25)
    mouse_down()
    time.sleep(0.1)

    log("phase 1: slow right -> left")
    glide((gx, gy), (CONTENT_LEFT - 160, gy), 8.5)
    time.sleep(0.7)

    log("settle in the middle")
    glide((CONTENT_LEFT - 160, gy), (CONTENT_CENTER[0], gy), 2.6)
    time.sleep(0.25)
    mouse_up()
    time.sleep(0.5)

    log("zoom at photo center")
    move(*CONTENT_CENTER)
    time.sleep(0.6)
    for _ in range(ZOOM_NOTCHES):
        wheel(1)
        time.sleep(0.18)
    time.sleep(0.8)

    found = detect_grip(CONTENT_CENTER, 220, 40, 220)
    if found is None:
        log("ABORT phase 2: zoomed grip not found; leaving slider centered")
        proc.wait(timeout=DURATION + 15)
        return 3
    mx, my, mw, mh = found
    log(f"zoomed grip {mx:.1f},{my:.1f} ({mw:.0f}x{mh:.0f})")

    move(mx, my)
    time.sleep(0.2)
    mouse_down()
    time.sleep(0.12)
    log("phase 2: large nudge left")
    glide((mx, my), (mx - NUDGE, my), 2.3)
    time.sleep(0.45)
    log("phase 2: large nudge right")
    glide((mx - NUDGE, my), (mx + NUDGE, my), 3.6)
    time.sleep(0.45)
    log("phase 2: back to center")
    glide((mx + NUDGE, my), (mx, my), 2.3)
    time.sleep(0.2)
    mouse_up()
    log("done, waiting for encoder")
    proc.wait(timeout=DURATION + 15)
    log(f"exit code {proc.returncode}")
    return proc.returncode


if __name__ == "__main__":
    code = main()
    wins = enum_windows()
    term = next((h for h, t in wins if "华为" in t or "ICT" in t), None)
    if term:
        user32.ShowWindow(term, 9)
        user32.SetForegroundWindow(term)
    sys.exit(code)
