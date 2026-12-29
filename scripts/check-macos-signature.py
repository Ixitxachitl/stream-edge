# SPDX-License-Identifier: GPL-3.0-or-later
"""Fails unless a program is for Apple Silicon and its code signature matches
it, page by page. Works on any system, unlike codesign.

check-macos-signature.py PROGRAM"""
import hashlib
import struct
import sys

data = open(sys.argv[1], "rb").read()
magic, cpu, _, _, commands = struct.unpack("<5I", data[:20])
if magic != 0xFEEDFACF or cpu != 0x0100000C:
    sys.exit("not an arm64 macOS program")

at, signature = 32, None
for _ in range(commands):
    command, size = struct.unpack("<2I", data[at:at + 8])
    if command == 0x1D:  # LC_CODE_SIGNATURE
        start, length = struct.unpack("<2I", data[at + 8:at + 16])
        signature = data[start:start + length]
    at += size
if signature is None:
    sys.exit("not signed")

checked = 0
for i in range(struct.unpack(">I", signature[8:12])[0]):
    blob = signature[struct.unpack(">I", signature[16 + 8 * i:20 + 8 * i])[0]:]
    if struct.unpack(">I", blob[:4])[0] != 0xFADE0C02:  # a code directory
        continue
    hashes, pages, limit = (struct.unpack(">I", blob[o:o + 4])[0] for o in (16, 28, 32))
    size, kind, page = blob[36], blob[37], 1 << blob[39]
    digest = {1: hashlib.sha1, 2: hashlib.sha256}[kind]
    if limit != start:
        sys.exit("the signature doesn't cover the whole program")
    for n in range(pages):
        if digest(data[n * page:min((n + 1) * page, limit)]).digest()[:size] != blob[hashes + n * size:hashes + (n + 1) * size]:
            sys.exit(f"the signature doesn't match page {n}")
    checked += pages
if not checked:
    sys.exit("the signature is empty")
print(f"Signed, {checked} pages match")
