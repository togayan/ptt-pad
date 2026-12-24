#!/usr/bin/env python3
"""版番号が揃っているかを確かめる（docs/versioning.md）。

  check_versions.py [タグ]   例: check_versions.py v0.2.2

firmware/Cargo.toml、firmware/Cargo.lock の ptt-pad、host/PttPad.csproj の版が同じで、
タグを渡したときはその番号とも同じなら成功。違えば、どこが違うかを表示して失敗する。
タグの "-rc1" のような後ろの部分は、比べるときに外す。
"""
import os
import re
import sys

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")

PLACES = [
    ("firmware/Cargo.toml", r'^\[package\][^\[]*?^version\s*=\s*"([^"]+)"'),
    ("firmware/Cargo.lock", r'^name = "ptt-pad"\r?\nversion = "([^"]+)"'),
    ("host/PttPad.csproj", r"^\s*<Version>([^<]+)</Version>"),
]


def read_versions(root=ROOT):
    out = {}
    for path, pattern in PLACES:
        with open(os.path.join(root, path), encoding="utf-8-sig") as f:
            m = re.search(pattern, f.read(), re.M | re.S if "package" in pattern else re.M)
        out[path] = m.group(1).strip() if m else None
    return out


def main(argv):
    versions = read_versions()
    if len(argv) > 1:
        tag = argv[1]
        m = re.fullmatch(r"v(\d+\.\d+\.\d+)(-[0-9A-Za-z.]+)?", tag)
        if not m:
            sys.exit(f"タグは vX.Y.Z の形にしてください: {tag}")
        want, label = m.group(1), f"タグ {tag}"
    else:
        want, label = versions["firmware/Cargo.toml"], "firmware/Cargo.toml"

    bad = {p: v for p, v in versions.items() if v != want}
    for p, v in versions.items():
        print(f"{p}: {v or '版が見つかりません'}")
    if bad:
        sys.exit(f"版が揃っていません（{label} は {want}）: {', '.join(bad)}。直し方は docs/versioning.md")
    print(f"版は揃っています（{want}）")


if __name__ == "__main__":
    main(sys.argv)
