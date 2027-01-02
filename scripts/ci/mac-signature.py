#!/usr/bin/env python3
"""Fails unless a Mac program is signed up to its last byte: macOS on Apple chips stops an unsigned program at once."""
import struct, sys

LC_CODE_SIGNATURE = 0x1D
data = open(sys.argv[1], "rb").read()
if data[:4] != b"\xcf\xfa\xed\xfe":
    sys.exit(f"{sys.argv[1]} is not a 64-bit Mac program")
offset, signature = 32, None
for _ in range(struct.unpack_from("<I", data, 16)[0]):
    command, size = struct.unpack_from("<II", data, offset)
    if command == LC_CODE_SIGNATURE:
        signature = struct.unpack_from("<II", data, offset + 8)
    offset += size
if not signature or sum(signature) != len(data) or data[signature[0]:signature[0] + 4] != b"\xfa\xde\x0c\xc0":
    sys.exit(f"{sys.argv[1]} has no complete signature")
print(f"{sys.argv[1]}: signed Mac program, {len(data)} bytes")
