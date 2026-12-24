#!/usr/bin/env python3
"""ELF から RP2040 用の書き込みイメージを作る（標準ライブラリだけ）。

  elf2image.py bin  <出力.bin> <入力.elf>             フラッシュに置かれる内容を、先頭から隙間なく並べた .bin
  elf2image.py uf2  <出力.uf2> <入力.elf> [<入力.elf> ...]   UF2（複数の ELF をまとめて 1 つに。ブートローダー + ファーム）
  elf2image.py crc  <入力.bin>                          .bin の CRC-32（PC からの更新で照合する値）

フラッシュ（0x10000000 以降）に載る PT_LOAD だけを使う。ELF の位置（物理アドレス）がそのまま書き込み先になる。
"""
import struct
import sys
import zlib

FLASH_BASE = 0x10000000
FLASH_END = 0x10000000 + 16 * 1024 * 1024
RP2040_FAMILY = 0xE48BFF56


def segments(path):
    """[(アドレス, バイト列)] — フラッシュに載る PT_LOAD（中身のあるもの）。"""
    d = open(path, 'rb').read()
    if d[:4] != b'\x7fELF' or d[4] != 1:
        raise SystemExit(f'{path}: 32 ビット ELF ではありません')
    e_phoff, = struct.unpack_from('<I', d, 0x1C)
    e_phentsize, e_phnum = struct.unpack_from('<HH', d, 0x2A)
    out = []
    for i in range(e_phnum):
        p_type, p_offset, p_vaddr, p_paddr, p_filesz, p_memsz, p_flags, p_align = struct.unpack_from(
            '<8I', d, e_phoff + i * e_phentsize)
        if p_type != 1 or p_filesz == 0:
            continue
        if not (FLASH_BASE <= p_paddr < FLASH_END):
            continue
        out.append((p_paddr, d[p_offset:p_offset + p_filesz]))
    out.sort()
    return out


def image(path):
    """(先頭アドレス, 隙間を 0xFF で埋めた内容)。"""
    segs = segments(path)
    if not segs:
        raise SystemExit(f'{path}: フラッシュに載る内容がありません')
    base = segs[0][0]
    buf = bytearray()
    for addr, data in segs:
        off = addr - base
        if off < len(buf):
            raise SystemExit(f'{path}: セグメントが重なっています')
        buf += b'\xff' * (off - len(buf))
        buf += data
    return base, bytes(buf)


def uf2_blocks(chunks):
    """chunks: [(アドレス, バイト列)]。256 バイトごとのブロックに分けて UF2 にする。

    RP2040 の ROM は、UF2 の 16 ブロック（= 4096 バイトのセクター）ごとに 1 回だけセクターを消す。
    そのため、使うセクターは端まで 0xFF のブロックで埋めて、必ず 16 ブロックそろえる
    （そろっていないと、別の領域の端のセクターを後から消して、先に書いた内容を壊すことがある）。
    """
    pages = {}
    for addr, data in chunks:
        for i in range(0, len(data), 256):
            part = data[i:i + 256]
            part += b'\xff' * (256 - len(part))
            pages[(addr + i) // 256] = part
    for sector in {p // 16 for p in pages}:
        for k in range(16):
            pages.setdefault(sector * 16 + k, b'\xff' * 256)
    ordered = sorted(pages.items())
    out = bytearray()
    n = len(ordered)
    for k, (page, part) in enumerate(ordered):
        hdr = struct.pack('<8I', 0x0A324655, 0x9E5D5157, 0x00002000, page * 256, 256, k, n, RP2040_FAMILY)
        out += hdr + part + b'\x00' * (476 - 256) + struct.pack('<I', 0x0AB16F30)
    return bytes(out)


def main(argv):
    if len(argv) >= 4 and argv[1] == 'bin':
        base, data = image(argv[3])
        open(argv[2], 'wb').write(data)
        print(f'{argv[2]}: 0x{base:08x} から {len(data)} バイト')
    elif len(argv) >= 4 and argv[1] == 'uf2':
        chunks = []
        for elf in argv[3:]:
            base, data = image(elf)
            chunks.append((base, data))
            print(f'{elf}: 0x{base:08x} から {len(data)} バイト')
        chunks.sort()
        open(argv[2], 'wb').write(uf2_blocks(chunks))
    elif len(argv) == 3 and argv[1] == 'crc':
        print(f'{zlib.crc32(open(argv[2], "rb").read()) & 0xFFFFFFFF:08x}')
    else:
        raise SystemExit(__doc__)


if __name__ == '__main__':
    main(sys.argv)
