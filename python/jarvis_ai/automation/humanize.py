"""Natural motion and timing. No stealth, fingerprint spoofing or anti-bot tricks.

The goal is to behave like a careful assistant: read first, move smoothly, pause
on targets and type with a varied rhythm. Sites can still detect automation.
"""
from __future__ import annotations

import math
import random
import time
from dataclasses import dataclass


@dataclass
class Timing:
    move_step_ms: tuple[float, float] = (7.0, 16.0)
    hover_ms: tuple[float, float] = (55.0, 150.0)
    press_ms: tuple[float, float] = (45.0, 110.0)
    read_ms: tuple[float, float] = (90.0, 260.0)
    key_ms: tuple[float, float] = (38.0, 92.0)
    punctuation_ms: tuple[float, float] = (110.0, 260.0)
    space_ms: tuple[float, float] = (55.0, 135.0)
    scroll_pause_ms: tuple[float, float] = (70.0, 170.0)


DEFAULT_TIMING = Timing()


def _ease(t: float) -> float:
    # Smooth acceleration and deceleration, similar to a hand on a mouse.
    return t * t * (3.0 - 2.0 * t)


def _lerp(a: float, b: float, t: float) -> float:
    return a + (b - a) * t


def bezier_path(start: tuple[float, float], end: tuple[float, float], rng: random.Random | None = None, *, steps: int | None = None, curve: float = 0.14) -> list[tuple[float, float]]:
    """Return a curved path of pixel points, excluding the start point."""
    rng = rng or random.Random()
    dx, dy = end[0] - start[0], end[1] - start[1]
    dist = math.hypot(dx, dy)
    if dist < 1.0:
        return [end]
    n = steps or max(8, min(30, round(10 + dist / 70.0) + rng.randint(-1, 2)))
    # Bend to one side of the straight line, with a small natural offset.
    nx, ny = -dy / dist, dx / dist
    bend = dist * curve * rng.uniform(0.35, 1.0) * rng.choice((-1.0, 1.0))
    c1 = (start[0] + dx * 0.28 + nx * bend, start[1] + dy * 0.28 + ny * bend)
    c2 = (start[0] + dx * 0.72 + nx * bend * 0.65, start[1] + dy * 0.72 + ny * bend * 0.65)
    # Micro-control at the end so the pointer lands gently, not with a snap.
    overshoot_x = -nx * rng.uniform(-1.2, 1.2)
    overshoot_y = dy * rng.uniform(-0.002, 0.002)
    c2 = (c2[0] + overshoot_x, c2[1] + overshoot_y)
    points: list[tuple[float, float]] = []
    for i in range(1, n + 1):
        t = _ease(i / n)
        u = 1.0 - t
        x = u * u * u * start[0] + 3 * u * u * t * c1[0] + 3 * u * t * t * c2[0] + t * t * t * end[0]
        y = u * u * u * start[1] + 3 * u * u * t * c1[1] + 3 * u * t * t * c2[1] + t * t * t * end[1]
        points.append((round(x, 1), round(y, 1)))
    points[-1] = (round(end[0], 1), round(end[1], 1))
    return points


def _is_grapheme_start(text: str, index: int) -> bool:
    """Keep combining marks with the character before them."""
    import unicodedata

    if index <= 0:
        return True
    ch = text[index]
    return not (unicodedata.combining(ch) or ch in "\u200d\ufe0f" or text[index - 1] == "\u200d")


def typing_plan(text: str, rng: random.Random | None = None, timing: Timing = DEFAULT_TIMING) -> list[tuple[str, float]]:
    """Return (text chunk, delay before sending it) with a varied human rhythm."""
    rng = rng or random.Random()
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    chunks: list[str] = []
    for i, ch in enumerate(text):
        if _is_grapheme_start(text, i):
            chunks.append(ch)
        else:
            chunks[-1] += ch
    plan: list[tuple[str, float]] = []
    prev = ""
    for ch in chunks:
        if ch == "\n":
            delay = rng.uniform(*timing.punctuation_ms) * 1.2
        elif ch in ".,;:!?…":
            delay = rng.uniform(*timing.punctuation_ms)
        elif ch == " ":
            delay = rng.uniform(*timing.space_ms)
        else:
            delay = rng.uniform(*timing.key_ms)
            # Doubled letters and frequent bigrams flow a little faster.
            if ch.lower() in "aeiourstn" and prev.lower() in "etaoinshr":
                delay *= rng.uniform(0.78, 0.95)
            if prev and ch.isupper() and prev.islower():
                delay *= rng.uniform(1.05, 1.3)
        plan.append((ch, max(5.0, delay) / 1000.0))
        prev = ch
    return plan


def reading_delay(rng: random.Random | None = None, timing: Timing = DEFAULT_TIMING, factor: float = 1.0) -> float:
    return rng.uniform(*timing.read_ms) * factor / 1000.0 if rng else timing.read_ms[0] * factor / 1000.0


def scroll_plan(distance_px: float, rng: random.Random | None = None) -> list[int]:
    """Split a scroll into wheel notches (120 units each), like several flicks."""
    rng = rng or random.Random()
    notches = max(1, int(round(abs(distance_px) / 100.0)))
    sign = 1 if distance_px >= 0 else -1
    chunks: list[int] = []
    left = notches
    while left > 0:
        take = min(left, rng.randint(2, 5))
        chunks.append(sign * take)
        left -= take
    return chunks


def sleep_seconds(seconds: float) -> None:
    if seconds > 0:
        time.sleep(seconds)
