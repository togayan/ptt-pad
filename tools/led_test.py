#!/usr/bin/env python3
"""ptt-pad の LED を PC から点灯・消灯するテスト用スクリプト。

使い方:
    pip install hidapi
    python tools/led_test.py live    # 話せる (ミュート解除中) = LED 点灯
    python tools/led_test.py muted   # ミュート中 = LED 消灯
    python tools/led_test.py idle    # 通話外 = LED 消灯
    python tools/led_test.py blink   # 点滅 (Ctrl+C で終了)
"""
import sys
import time

import hid  # pip install hidapi

VID, PID = 0x1209, 0x0001
VENDOR_USAGE_PAGE = 0xFF00


def open_vendor_interface():
    # キーボード側のインターフェースは OS が占有するので、ベンダー定義 (0xFF00) のほうを探す
    for info in hid.enumerate(VID, PID):
        if info["usage_page"] == VENDOR_USAGE_PAGE:
            dev = hid.device()
            dev.open_path(info["path"])
            return dev
    sys.exit("ptt-pad が見つかりません（USB に挿さっているか、ファームが書き込まれているか確認してください）")


STATES = {"idle": 0, "muted": 1, "live": 2}


def send(dev, state):
    # 先頭の 0 はレポート ID（使わないので 0）、次の 1 バイトが状態 (0 = 通話外, 1 = ミュート中, 2 = 話せる)
    dev.write([0x00, state])


def main():
    cmd = sys.argv[1] if len(sys.argv) > 1 else ""
    if cmd not in ("live", "muted", "idle", "blink"):
        sys.exit(__doc__)
    dev = open_vendor_interface()
    if cmd == "blink":
        lit = False
        try:
            while True:
                lit = not lit
                send(dev, STATES["live"] if lit else STATES["muted"])
                time.sleep(0.5)
        except KeyboardInterrupt:
            send(dev, STATES["idle"])
    else:
        send(dev, STATES[cmd])


if __name__ == "__main__":
    main()
