#!/usr/bin/env python3
"""Requests per second and the slowest 1% of answers for one URL (#2735). Prints one line: rps p99_ms failed."""
import sys
import threading
import time
import urllib.request

url, seconds, workers = sys.argv[1], float(sys.argv[2]), int(sys.argv[3])
latencies, failed, lock = [], [0], threading.Lock()
end = time.time() + seconds


def work():
    while time.time() < end:
        started = time.time()
        try:
            with urllib.request.urlopen(url, timeout=30) as response:
                response.read()
            elapsed = (time.time() - started) * 1000
            with lock:
                latencies.append(elapsed)
        except Exception:
            with lock:
                failed[0] += 1


threads = [threading.Thread(target=work) for _ in range(workers)]
[t.start() for t in threads]
[t.join() for t in threads]
latencies.sort()
p99 = latencies[int(len(latencies) * 0.99) - 1] if len(latencies) >= 100 else (latencies[-1] if latencies else 0)
print(f"{len(latencies) / seconds:.0f} {p99:.0f} {failed[0]}")
