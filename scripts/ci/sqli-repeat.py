#!/usr/bin/env python3
"""Repeats one SQL injection request of the full scan (#2442): exit 0 when the attack shows its effect again, 1 when it does not.

  sqli-repeat.py URI METHOD PARAM ATTACK [EVIDENCE]     the API key comes from CI_API_KEY

The effect is a 5xx answer, the evidence text in the body, or a delay of SLOW_SECONDS; the same request with the benign value must not show it.
"""
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

ROUNDS = 3
SLOW_SECONDS = 5


def with_param(uri, param, value):
    parts = urllib.parse.urlsplit(uri)
    query = [(k, value if k == param else v) for k, v in urllib.parse.parse_qsl(parts.query, keep_blank_values=True)]
    if param and param not in [k for k, _ in query]:
        query.append((param, value))
    return urllib.parse.urlunsplit(parts._replace(query=urllib.parse.urlencode(query)))


def shows_effect(send, uri, method, param, value, evidence):
    started = time.monotonic()
    status, body = send(with_param(uri, param, value) if method.upper() == "GET" else uri, method, {param: value} if param and method.upper() != "GET" else None)
    return status >= 500 or time.monotonic() - started >= SLOW_SECONDS or bool(evidence and evidence in body)


def repeats(send, uri, method, param, attack, evidence="", benign="1"):
    if shows_effect(send, uri, method, param, benign, evidence):
        return False
    return sum(shows_effect(send, uri, method, param, attack, evidence) for _ in range(ROUNDS)) == ROUNDS


def http_send(url, method, form):
    data = urllib.parse.urlencode(form).encode() if form else None
    request = urllib.request.Request(url, data=data, method=method.upper(), headers={"Authorization": "Bearer " + os.environ.get("CI_API_KEY", "")})
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, response.read(100000).decode("utf-8", "replace")
    except urllib.error.HTTPError as error:
        return error.code, error.read(100000).decode("utf-8", "replace")
    except OSError:
        return 0, ""


if __name__ == "__main__":
    if len(sys.argv) < 5:
        sys.exit("Usage: sqli-repeat.py URI METHOD PARAM ATTACK [EVIDENCE]")
    uri, method, param, attack = sys.argv[1:5]
    sys.exit(0 if repeats(http_send, uri, method, param, attack, sys.argv[5] if len(sys.argv) > 5 else "") else 1)
