"""Screen geometry shared by the desktop and browser controllers.

Coordinates sent by a model use a 0..1000 grid for each display, as in OpenSky.
The driver maps them to physical pixels inside the target display only.
"""
from __future__ import annotations


class GeometryError(ValueError):
    pass


def grid_to_pixel(bounds: dict, x: float, y: float, grid: int = 1000) -> tuple[int, int]:
    """Map a grid point to an inclusive pixel inside bounds, never the next display."""
    w, h = int(bounds["width"]), int(bounds["height"])
    if w <= 0 or h <= 0:
        raise GeometryError("The display has no usable size.")
    gx, gy = float(x), float(y)
    if not (0 <= gx <= grid and 0 <= gy <= grid):
        raise GeometryError("The point is outside the 0..1000 grid.")
    px = int(bounds["x"]) + min(w - 1, round(gx * w / grid))
    py = int(bounds["y"]) + min(h - 1, round(gy * h / grid))
    return px, py


def pixel_to_grid(bounds: dict, px: float, py: float, grid: int = 1000) -> tuple[int, int]:
    w, h = int(bounds["width"]), int(bounds["height"])
    if w <= 0 or h <= 0:
        raise GeometryError("The display has no usable size.")
    gx = round((px - int(bounds["x"])) * grid / w)
    gy = round((py - int(bounds["y"])) * grid / h)
    return max(0, min(grid, gx)), max(0, min(grid, gy))


def region_rect(bounds: dict, x: float, y: float, w: float, h: float, grid: int = 1000) -> dict:
    """Convert a normalized region to pixel bounds, clamped inside the display."""
    if w <= 0 or h <= 0:
        raise GeometryError("The region must have an area.")
    x0, y0 = grid_to_pixel(bounds, x, y, grid)
    x1, y1 = grid_to_pixel(bounds, min(grid, x + w), min(grid, y + h), grid)
    left = min(x0, x1)
    top = min(y0, y1)
    return {"x": left, "y": top, "width": max(1, abs(x1 - x0) + 1), "height": max(1, abs(y1 - y0) + 1)}


def fit_size(width: int, height: int, longest: int = 1440) -> tuple[int, int]:
    """Scale a screenshot down so its longest side is at most `longest` pixels."""
    if width <= 0 or height <= 0:
        raise GeometryError("The image has no usable size.")
    scale = min(1.0, float(longest) / max(width, height))
    return max(1, round(width * scale)), max(1, round(height * scale))
