#!/usr/bin/env python3
"""Print the code of a one-time password link: after the #, or in the query of releases before 0.2.261."""
import sys
from urllib.parse import parse_qs, urlsplit

link = urlsplit(sys.argv[1] if len(sys.argv) > 1 else "")
print(parse_qs(link.fragment or link.query).get("code", [""])[0])
