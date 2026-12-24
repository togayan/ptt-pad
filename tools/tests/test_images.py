#!/usr/bin/env python3
"""イメージ作成と送信の決まりの確認（python3 -I tools/tests/test_images.py）。"""
import importlib.util
import os
import struct
import sys

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")
spec = importlib.util.spec_from_file_location("e", os.path.join(ROOT, "elf2image.py"))
e = importlib.util.module_from_spec(spec)
spec.loader.exec_module(e)


def blocks(uf2):
    out = []
    for i in range(0, len(uf2), 512):
        h = struct.unpack("<8I", uf2[i:i + 32])
        out.append((h[3], h[5], h[6], uf2[i + 32:i + 288]))
    return out


# ブートローダー（8340 バイト）と、別の領域のアプリ: どのセクターも 16 ブロックそろい、順番が昇順
uf2 = e.uf2_blocks([(0x10000000, b"\x11" * 8340), (0x10007000, b"\x22" * 22848)])
bl = blocks(uf2)
addrs = [b[0] for b in bl]
assert addrs == sorted(addrs) and len(set(addrs)) == len(addrs), "アドレスが昇順で重複なし"
assert all(b[2] == len(bl) for b in bl) and [b[1] for b in bl] == list(range(len(bl))), "番号"
sectors = {}
for a, *_ in bl:
    sectors.setdefault(a // 4096, []).append(a)
assert all(len(v) == 16 for v in sectors.values()), "全セクターが 16 ブロック"
# 内容: データの後ろは 0xFF、元のデータは保たれる
page = {b[0]: b[3] for b in bl}
assert page[0x10002000][:148] == b"\x11" * 148 and page[0x10002000][148:] == b"\xff" * 108
assert page[0x10002100] == b"\xff" * 256
assert page[0x10007000] == b"\x22" * 256

# 送信: 56 バイトずつ、4096 バイトの境界をまたがない（pad_check.py と PadManager.cs と同じ式）
for size in (22848, 4096, 4100, 8192, 56):
    off = 0
    while off < size:
        n = min(56, size - off, 4096 - off % 4096)
        assert n > 0 and (off % 4096) + n <= 4096
        off += n
    assert off == size
print("OK")
