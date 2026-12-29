#!/usr/bin/env python3
"""Asks addresses every second on new connections and reports how long each was away (#2735).

  availability-probe.py probe --out FILE NAME=URL [NAME=URL ...]   runs until it gets SIGTERM
  availability-probe.py summary FILE                                prints one markdown row per address
"""
import argparse
import signal
import sys
import threading
import time
import urllib.request

# The API, the store and an app behind the API's tunnel share 200 requests a minute per visitor; 3 addresses a second stay below it.
INTERVAL = 1.0
TIMEOUT = 2.0


def good(status):
    return 200 <= status < 400


def summarize(lines):
    """Per address: (longest time without a good answer in ms, failed requests, requests refused by the rate limit). A recording is 'ms name status' lines."""
    records = {}
    for line in lines:
        parts = line.split()
        if len(parts) == 3:
            records.setdefault(parts[1], []).append((int(parts[0]), int(parts[2])))
    result = {}
    for name, rows in sorted(records.items()):
        rows.sort()
        previous_good = rows[0][0]
        longest = failed = refused = 0
        gap_open = False
        for ts, status in rows:
            if status == 429:
                refused += 1
                continue
            if good(status):
                if gap_open:
                    longest = max(longest, ts - previous_good)
                    gap_open = False
                previous_good = ts
            else:
                failed += 1
                gap_open = True
        if gap_open:
            longest = max(longest, rows[-1][0] - previous_good)
        result[name] = (longest, failed, refused)
    return result


def ask(name, url, out, lock):
    status = 0
    try:
        request = urllib.request.Request(url, headers={"Connection": "close"})
        with urllib.request.urlopen(request, timeout=TIMEOUT) as response:
            status = response.status
    except urllib.error.HTTPError as error:
        status = error.code
    except Exception:
        status = 0
    with lock:
        out.write(f"{int(time.time() * 1000)} {name} {status}\n")
        out.flush()


def probe(path, targets):
    stop = threading.Event()
    signal.signal(signal.SIGTERM, lambda *_: stop.set())
    signal.signal(signal.SIGINT, lambda *_: stop.set())
    lock = threading.Lock()
    with open(path, "w", encoding="utf-8") as out:
        while not stop.is_set():
            for name, url in targets:
                threading.Thread(target=ask, args=(name, url, out, lock), daemon=True).start()
            stop.wait(INTERVAL)
        time.sleep(TIMEOUT + 0.2)


def main():
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="command", required=True)
    p = sub.add_parser("probe")
    p.add_argument("--out", required=True)
    p.add_argument("targets", nargs="+")
    s = sub.add_parser("summary")
    s.add_argument("file")
    args = parser.parse_args()
    if args.command == "probe":
        probe(args.out, [t.split("=", 1) for t in args.targets])
        return
    with open(args.file, encoding="utf-8") as handle:
        for name, (longest, failed, refused) in summarize(handle).items():
            print(f"{name}\t{longest / 1000:.1f}\t{failed}\t{refused}")


if __name__ == "__main__":
    sys.exit(main())
