#!/usr/bin/env python3
"""The probe's summary finds the longest gap in a recorded list (#2735)."""
import importlib.util
from pathlib import Path

path = Path(__file__).resolve().parents[1] / "ci" / "availability-probe.py"
spec = importlib.util.spec_from_file_location("probe", path)
probe = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)


def rec(rows):
    return [f"{ts} app {status}" for ts, status in rows]


one_gap = rec([(0, 200), (200, 200), (400, 0), (600, 503), (800, 0), (1000, 200), (1200, 200)])
assert probe.summarize(one_gap) == {"app": (800, 3, 0)}, probe.summarize(one_gap)

no_gap = rec([(0, 200), (200, 200), (400, 301), (600, 200)])
assert probe.summarize(no_gap) == {"app": (0, 0, 0)}, probe.summarize(no_gap)

gap_at_end = rec([(0, 200), (200, 200), (400, 0), (600, 0), (800, 0)])
assert probe.summarize(gap_at_end) == {"app": (600, 3, 0)}, probe.summarize(gap_at_end)

two = ["0 a 200", "200 a 0", "400 a 200", "0 b 200", "200 b 200"]
assert probe.summarize(two) == {"a": (400, 1, 0), "b": (0, 0, 0)}

limited = rec([(0, 200), (200, 429), (400, 429), (600, 502), (800, 429), (1000, 200)])
assert probe.summarize(limited) == {"app": (1000, 1, 3)}, probe.summarize(limited)
assert 3 * 60 / probe.INTERVAL < 200
print("ok")
