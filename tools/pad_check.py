#!/usr/bin/env python3
"""ptt-pad 4 キー版の動作確認ツール（ハードとファームの確認用）。

使い方（Python 3 と hidapi が必要。uv があれば pip なしで実行できる）:
    uv run --with hidapi tools/pad_check.py test         # 一通りの対話確認（まずこれ）
    uv run --with hidapi tools/pad_check.py watch        # 押した/離したをリアルタイム表示
    uv run --with hidapi tools/pad_check.py echo         # 押している間だけ、そのキーの LED を点ける
    uv run --with hidapi tools/pad_check.py led 2 on     # キー2 の LED を点灯 (on / off / blink / fast)
    uv run --with hidapi tools/pad_check.py led all off  # 全部消灯
    uv run --with hidapi tools/pad_check.py chase        # 順番に点灯を繰り返す (Ctrl+C で終了)
    uv run --with hidapi tools/pad_check.py bootsel      # 書き込みモード（UF2 ドライブが出る状態）にする。-y で確認なし

pip の場合:  pip install hidapi  のあと  python tools/pad_check.py test

HID の形（ファームの firmware/src/main.rs と同じ）:
    キー番号は、前面から見て左から 1, 2, 3, 4。
    入力 1 バイト: bit0..bit3 = キー1..キー4 が押されている, bit4 = BOOTSEL
    出力 4 バイト: キー1..キー4 の LED  0 = 消灯, 1 = 点灯, 2 = ゆっくり点滅, 3 = 速い点滅
    書き込みモード命令: 出力が [0xB0, 0x07, 0xF0, 0xA5] のとき、USB ブートローダーへ再起動する
"""
import argparse
import sys
import time

try:
    import hid  # pip install hidapi
except ImportError:
    sys.exit("hidapi が必要です:  pip install hidapi   （または  uv run --with hidapi ...）")

VID, PID = 0x1209, 0x0001
VENDOR_USAGE_PAGE = 0xFF00
KEY_COUNT = 4
BOOTSEL_BIT = 4
MODES = {"off": 0, "on": 1, "blink": 2, "fast": 3}
BOOT_COMMAND = [0xB0, 0x07, 0xF0, 0xA5]  # ファームの BOOT_COMMAND と同じ
MODE_NAMES = {v: k for k, v in MODES.items()}


class Pad:
    def __init__(self):
        self.dev = None
        self.leds = [0] * KEY_COUNT
        for info in hid.enumerate(VID, PID):
            if info["usage_page"] == VENDOR_USAGE_PAGE:
                self.dev = hid.device()
                self.dev.open_path(info["path"])
                self.dev.set_nonblocking(False)
                return
        sys.exit(
            "ptt-pad が見つかりません。USB に挿さっているか、4 キー版のファームが書き込まれているか確認してください。\n"
            "（古い 1 キー版のファームのままだと、このツールとは通信できません）"
        )

    def set_leds(self, modes):
        """modes: 4 つの値 (0..3)。"""
        self.leds = list(modes)
        # 先頭の 0 はレポート ID（使わないので 0）
        self.dev.write([0x00] + self.leds)

    def set_led(self, index, mode):
        leds = list(self.leds)
        leds[index] = mode
        self.set_leds(leds)

    def read_state(self, timeout_ms=100):
        """押されているキーのビットマスクを返す。タイムアウトなら None。"""
        data = self.dev.read(8, timeout_ms)
        if not data:
            return None
        # 環境によって先頭にレポート ID (0) が付くことがあるので、最後の 1 バイトを使う
        return data[-1]

    def close(self):
        try:
            self.set_leds([0] * KEY_COUNT)
        except Exception:
            pass
        self.dev.close()


def key_names(mask):
    names = [f"キー{i + 1}" for i in range(KEY_COUNT) if mask & (1 << i)]
    if mask & (1 << BOOTSEL_BIT):
        names.append("BOOTSEL")
    return ", ".join(names) if names else "(なし)"


def cmd_watch(pad, _args):
    print("押した/離したを表示します。Ctrl+C で終了。")
    prev = None
    t0 = time.time()
    while True:
        mask = pad.read_state()
        if mask is None or mask == prev:
            continue
        stamp = f"{time.time() - t0:8.3f}s"
        if prev is None:
            print(f"{stamp}  現在の状態: {key_names(mask)}")
        else:
            for bit in range(KEY_COUNT + 1):
                now, before = bool(mask & (1 << bit)), bool(prev & (1 << bit))
                if now != before:
                    name = "BOOTSEL" if bit == BOOTSEL_BIT else f"キー{bit + 1}"
                    print(f"{stamp}  {name} を{'押した' if now else '離した'}    [押されている: {key_names(mask)}]")
        prev = mask


def cmd_echo(pad, _args):
    print("押している間だけ、そのキーの LED が点きます（PC を経由する往復の確認）。Ctrl+C で終了。")
    while True:
        mask = pad.read_state()
        if mask is None:
            continue
        modes = [MODES["on"] if mask & (1 << i) else MODES["off"] for i in range(KEY_COUNT)]
        if modes != pad.leds:
            pad.set_leds(modes)


def parse_keys(text):
    if text == "all":
        return list(range(KEY_COUNT))
    n = int(text)
    if not 1 <= n <= KEY_COUNT:
        sys.exit(f"キーは 1〜{KEY_COUNT} か all を指定してください")
    return [n - 1]


def cmd_led(pad, args):
    mode = MODES[args.mode]
    leds = list(pad.leds)
    for i in parse_keys(args.key):
        leds[i] = mode
    pad.set_leds(leds)
    print("LED を設定しました: " + ", ".join(f"キー{i + 1}={MODE_NAMES[m]}" for i, m in enumerate(leds)))
    print("（LED はこのコマンドが終わったあとも、そのままです。消すには  led all off ）")


def cmd_chase(pad, _args):
    print("順番に点灯を繰り返します。Ctrl+C で終了。")
    while True:
        for i in range(KEY_COUNT):
            modes = [0] * KEY_COUNT
            modes[i] = 1
            pad.set_leds(modes)
            time.sleep(0.25)


def wait_for(pad, predicate, timeout):
    """predicate(mask) が True になるまで待つ。成功したら True。"""
    end = time.time() + timeout
    while time.time() < end:
        mask = pad.read_state(50)
        if mask is not None and predicate(mask):
            return True
    return False


def cmd_test(pad, _args):
    results = []

    print("== 1. LED の確認 ==")
    print("各キーの LED を順番に点灯します。目で見て、点いたかを答えてください。")
    for i in range(KEY_COUNT):
        modes = [0] * KEY_COUNT
        modes[i] = 1
        pad.set_leds(modes)
        ans = input(f"  キー{i + 1} の LED は点いていますか？ [y/n] ").strip().lower()
        results.append((f"キー{i + 1} の LED 点灯", ans.startswith("y")))
    pad.set_leds([0] * KEY_COUNT)

    print("\n== 2. 点滅の確認 ==")
    pad.set_leds([MODES["blink"], MODES["fast"], MODES["blink"], MODES["fast"]])
    ans = input("  キー1・3 がゆっくり、キー2・4 が速く点滅していますか？ [y/n] ").strip().lower()
    results.append(("点滅（ゆっくり/速い）", ans.startswith("y")))
    pad.set_leds([0] * KEY_COUNT)

    print("\n== 3. スイッチの確認 ==")
    print("指示されたキーを押してください（15 秒以内）。押している間、そのキーの LED が点きます。")
    for i in range(KEY_COUNT):
        print(f"  キー{i + 1} を押してください...", end="", flush=True)
        ok = wait_for(pad, lambda m, i=i: m & (1 << i), 15)
        if ok:
            pad.set_led(i, MODES["on"])
            released = wait_for(pad, lambda m, i=i: not m & (1 << i), 15)
            pad.set_leds([0] * KEY_COUNT)
            print(" 押しを検出" + ("、離しも検出" if released else "（離しを検出できませんでした）"))
            results.append((f"キー{i + 1} の押下", True))
            results.append((f"キー{i + 1} の離し", released))
        else:
            print(" 検出できませんでした")
            results.append((f"キー{i + 1} の押下", False))

    print("\n== 結果 ==")
    failed = 0
    for name, ok in results:
        print(f"  [{'OK' if ok else 'NG'}] {name}")
        failed += 0 if ok else 1
    print("\nすべて OK です。" if failed == 0 else f"\nNG が {failed} 件あります。配線（LED・スイッチ・GND）を確認してください。")


def cmd_bootsel(pad, args):
    if not args.yes:
        ans = input("ptt-pad を書き込みモード（USB ブートローダー）で再起動します。RPI-RP2 ドライブが出ます。よろしいですか？ [y/N] ")
        if ans.strip().lower() not in ("y", "yes"):
            print("やめました。")
            return
    pad.dev.write([0x00] + BOOT_COMMAND)
    print("命令を送りました。数秒後に RPI-RP2 のドライブが出ます。UF2 をコピーしてください。")


def main():
    parser = argparse.ArgumentParser(description="ptt-pad 4 キー版の動作確認ツール")
    sub = parser.add_subparsers(dest="cmd", required=True)
    sub.add_parser("test", help="LED とスイッチの一通りの確認")
    sub.add_parser("watch", help="押した/離したを表示")
    sub.add_parser("echo", help="押している間だけ、そのキーの LED を点ける")
    sub.add_parser("chase", help="LED を順番に点灯")
    p = sub.add_parser("bootsel", help="書き込みモード（UF2 ドライブが出る状態）で再起動")
    p.add_argument("-y", "--yes", action="store_true", help="確認しない")
    p = sub.add_parser("led", help="LED を設定")
    p.add_argument("key", help="1〜4 または all")
    p.add_argument("mode", choices=list(MODES))
    args = parser.parse_args()

    pad = Pad()
    try:
        {"test": cmd_test, "watch": cmd_watch, "echo": cmd_echo, "chase": cmd_chase, "led": cmd_led, "bootsel": cmd_bootsel}[args.cmd](pad, args)
    except KeyboardInterrupt:
        print()
    finally:
        if args.cmd == "bootsel":
            try:
                pad.dev.close()  # 再起動するので、消灯の書き込みはしない
            except Exception:
                pass
        elif args.cmd == "led":
            pad.dev.close()  # led コマンドは消灯せずに終わる
        else:
            pad.close()


if __name__ == "__main__":
    main()
