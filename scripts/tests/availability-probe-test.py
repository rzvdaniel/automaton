#!/usr/bin/env python3
"""The probe's summary finds the longest gap in a recorded list (#2735)."""
import http.server
import importlib.util
import io
import threading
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


def steady(name, count, status=200):
    return [f"{i * 1000} {name} {status}" for i in range(count)]


assert probe.problems(steady("api", 30) + steady("store", 30), ["api", "store"]) == []
one_failed = steady("api", 30) + ["30000 api 502", "31000 api 200"]
assert probe.problems(one_failed, ["api"]) == ["api failed 1 request(s), away for up to 2.0 s"], probe.problems(one_failed, ["api"])
assert probe.problems(steady("private-app", 30, 401), ["private-app"])[0].startswith("private-app failed 30 request(s)")
assert probe.problems(steady("api", 30), ["api", "private-app"]) == ["private-app gave only 0 good answers, so nothing is proven"]
assert probe.problems(steady("api", 30, 429), ["api"]) == ["api gave only 0 good answers, so nothing is proven"]
assert probe.problems(steady("studio", 30) + ["30000 public-app 0"], ["studio"]) == []


class PrivateApp(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200 if self.headers.get("Cookie") == "sign-in=yes" else 401)
        self.end_headers()

    def log_message(self, *_):
        pass


server = http.server.HTTPServer(("127.0.0.1", 0), PrivateApp)
threading.Thread(target=server.serve_forever, daemon=True).start()
out = io.StringIO()
url = f"http://127.0.0.1:{server.server_port}/"
probe.ask("with", url, out, threading.Lock(), "sign-in=yes")
probe.ask("without", url, out, threading.Lock())
server.shutdown()
assert [line.split()[1:] for line in out.getvalue().splitlines()] == [["with", "200"], ["without", "401"]], out.getvalue()
print("ok")
