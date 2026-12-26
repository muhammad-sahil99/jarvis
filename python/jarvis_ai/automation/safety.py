"""Input guards adapted from OpenSky's pointer and input-guard techniques.

These checks stop the agent when another hand or process is using the input,
and stop clicks that drifted away from the target. The worker session normally
has no human at its keyboard, so this is a safety net rather than a UX feature.
"""
from __future__ import annotations

import math
import time
from dataclasses import dataclass

DISTANCE_LIMITS = {"sensitive": 5.0, "standard": 10.0, "controller": 16.0}


class InputPaused(RuntimeError):
    """The action stopped because the target or input changed."""


def pointer_mode(value: str | None, windows: bool = True) -> str:
    if value in DISTANCE_LIMITS:
        return value
    return "standard" if windows else "sensitive"


def distance(a: tuple[float, float], b: tuple[float, float]) -> float:
    return math.hypot(a[0] - b[0], a[1] - b[1])


def moved_during_action(mode: str, expected: tuple[float, float], current: tuple[float, float]) -> bool:
    """Always measure from the intended point; an accepted drift never compounds."""
    return distance(expected, current) > DISTANCE_LIMITS[pointer_mode(mode)]


class MovementWatch:
    """Detect a takeover while waiting for a slow model or tool."""

    def __init__(self, mode: str = "standard", clock=time.monotonic):
        self.mode = pointer_mode(mode)
        self.clock = clock
        self.origin: tuple[float, float] | None = None
        self.anchor: tuple[float, float] | None = None
        self.previous = self.clock()

    def moved(self, point: tuple[float, float]) -> bool:
        now = self.clock()
        if self.origin is None:
            self.origin = self.anchor = point
            self.previous = now
            return False
        limit = max(6.0, DISTANCE_LIMITS[self.mode])
        assert self.anchor is not None and self.origin is not None
        offset = distance(self.anchor, point)
        if offset > limit:
            return True
        if self.mode == "controller":
            if distance(self.origin, point) > 64:
                return True
            allowance = min(150.0, max(0.0, (now - self.previous) * 1000.0)) / 40.0
            self.previous = now
            fraction = min(1.0, allowance / offset) if offset else 0.0
            self.anchor = (
                self.anchor[0] + (point[0] - self.anchor[0]) * fraction,
                self.anchor[1] + (point[1] - self.anchor[1]) * fraction,
            )
        return False


def foreground_ok(actual: int | None, expected: int | None, passing: bool = False) -> bool:
    """A transient focus handoff (taskbar) is tolerated, a different app is not."""
    if expected is None:
        return True
    if actual == expected:
        return True
    return passing and actual is not None


@dataclass
class GuardResult:
    ok: bool
    detail: str = ""
