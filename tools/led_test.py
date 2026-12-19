#!/usr/bin/env python3
"""ptt-pad の LED を PC から点灯・消灯するテスト用スクリプト。

使い方:
    pip install hidapi
    python tools/led_test.py on      # ミュート中 = LED 点灯
    python tools/led_test.py off     # ミュート解除 = LED 消灯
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


def send(dev, muted):
    # 先頭の 0 はレポート ID（使わないので 0）、次の 1 バイトがミュート状態
    dev.write([0x00, 1 if muted else 0])


def main():
    cmd = sys.argv[1] if len(sys.argv) > 1 else ""
    if cmd not in ("on", "off", "blink"):
        sys.exit(__doc__)
    dev = open_vendor_interface()
    if cmd == "blink":
        state = False
        try:
            while True:
                state = not state
                send(dev, state)
                time.sleep(0.5)
        except KeyboardInterrupt:
            send(dev, False)
    else:
        send(dev, cmd == "on")


if __name__ == "__main__":
    main()
