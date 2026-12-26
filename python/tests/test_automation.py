import random
import unittest

from jarvis_ai.automation.browser import BrowserError, checked_url
from jarvis_ai.automation.geometry import GeometryError, fit_size, grid_to_pixel, pixel_to_grid, region_rect
from jarvis_ai.automation.humanize import bezier_path, scroll_plan, typing_plan, Timing
from jarvis_ai.automation.safety import MovementWatch, distance, moved_during_action, pointer_mode
from jarvis_ai.connectors.http_api import ApiConnector, NotionConnector


class GeometryTests(unittest.TestCase):
    def test_grid_maps_edges_inside_the_same_display(self):
        bounds = {"x": -1920, "y": 100, "width": 1920, "height": 1080}
        self.assertEqual(grid_to_pixel(bounds, 0, 0), (-1920, 100))
        self.assertEqual(grid_to_pixel(bounds, 1000, 1000), (-1, 1179))
        self.assertEqual(grid_to_pixel(bounds, 500, 500), (-960, 640))
        for x in (0, 1, 333, 777, 999, 1000):
            px, py = grid_to_pixel(bounds, x, x)
            self.assertTrue(bounds["x"] <= px < bounds["x"] + bounds["width"])
            self.assertTrue(bounds["y"] <= py < bounds["y"] + bounds["height"])

    def test_out_of_range_and_zero_size_are_rejected(self):
        with self.assertRaises(GeometryError):
            grid_to_pixel({"x": 0, "y": 0, "width": 100, "height": 100}, 1001, 0)
        with self.assertRaises(GeometryError):
            grid_to_pixel({"x": 0, "y": 0, "width": 0, "height": 100}, 0, 0)
        with self.assertRaises(GeometryError):
            region_rect({"x": 0, "y": 0, "width": 100, "height": 100}, 0, 0, 0, 10)

    def test_region_and_fit_helpers(self):
        region = region_rect({"x": 0, "y": 0, "width": 1000, "height": 500}, 100, 100, 500, 500)
        self.assertEqual(region, {"x": 100, "y": 50, "width": 501, "height": 251})
        self.assertEqual(fit_size(2880, 1620), (1440, 810))
        self.assertEqual(fit_size(800, 600), (800, 600))
        self.assertEqual(pixel_to_grid({"x": 0, "y": 0, "width": 1000, "height": 500}, 500, 250), (500, 500))


class SafetyTests(unittest.TestCase):
    def test_drift_is_measured_from_the_target(self):
        self.assertEqual(pointer_mode(None, True), "standard")
        self.assertFalse(moved_during_action("standard", (100, 100), (105, 100)))
        self.assertTrue(moved_during_action("standard", (100, 100), (111, 100)))
        self.assertTrue(moved_during_action("sensitive", (100, 100), (106, 100)))
        self.assertGreater(distance((0, 0), (3, 4)), 4.9)

    def test_movement_watch_detects_takeover(self):
        now = [0.0]
        watch = MovementWatch("standard", clock=lambda: now[0])
        self.assertFalse(watch.moved((10, 10)))
        now[0] = 2.0
        self.assertFalse(watch.moved((13, 12)))
        now[0] = 3.0
        self.assertTrue(watch.moved((30, 30)))


class HumanizeTests(unittest.TestCase):
    def test_bezier_path_starts_after_origin_and_ends_at_target(self):
        rng = random.Random(7)
        start, end = (100.0, 200.0), (640.0, 420.0)
        path = bezier_path(start, end, rng)
        self.assertGreaterEqual(len(path), 8)
        self.assertEqual(path[-1], end)
        self.assertNotEqual(path[0], start)
        # Curved, not a straight line: at least one interior point leaves the line.
        def off_line(p):
            return abs((end[0] - start[0]) * (start[1] - p[1]) - (start[0] - p[0]) * (end[1] - start[1]))
        self.assertTrue(any(off_line(p) > 1 for p in path[:-1]))
        self.assertEqual(bezier_path(start, end, random.Random(7)), path)
        self.assertEqual(bezier_path(start, start, rng), [start])

    def test_typing_plan_has_varied_delays_and_keeps_combining_marks(self):
        rng = random.Random(3)
        timing = Timing()
        text = "Hello, café! e\u0301 ok"
        plan = typing_plan(text, rng, timing)
        self.assertEqual("".join(chunk for chunk, _ in plan), text)
        self.assertTrue(any("e\u0301" == chunk for chunk, _ in plan))
        delays = [d for _, d in plan]
        self.assertEqual(len(set(delays)), len(delays))
        self.assertTrue(all(d > 0 for d in delays))
        comma = next(d for chunk, d in plan if chunk == ",")
        self.assertGreaterEqual(comma, timing.punctuation_ms[0] / 1000.0)
        normalized = typing_plan("a\r\nb", random.Random(5))
        self.assertNotIn("\r", "".join(chunk for chunk, _ in normalized))
        self.assertIn("\n", [chunk for chunk, _ in normalized])

    def test_scroll_plan_sums_to_requested_direction(self):
        plan = scroll_plan(870, random.Random(2))
        self.assertEqual(sum(plan), 9)
        self.assertTrue(all(2 <= abs(n) <= 5 for n in plan))
        self.assertEqual(sum(scroll_plan(-300, random.Random(2))), -3)


class BrowserPureTests(unittest.TestCase):
    def test_only_web_urls_are_allowed(self):
        self.assertEqual(checked_url("https://example.org/path?q=1"), "https://example.org/path?q=1")
        self.assertEqual(checked_url("http://127.0.0.1:8080/"), "http://127.0.0.1:8080/")
        for bad in ("file:///C:/secret.txt", "javascript:alert(1)", "data:text/html,hi", "https://user:pw@example.org", "https://example.org/a b", "", "chrome://settings"):
            with self.assertRaises(BrowserError, msg=bad):
                checked_url(bad)

    def test_api_connector_requires_credentials(self):
        conn = ApiConnector()
        with self.assertRaises(Exception) as ctx:
            conn._need("token")
        self.assertEqual(ctx.exception.code, "needs_auth")


if __name__ == "__main__":
    unittest.main()
