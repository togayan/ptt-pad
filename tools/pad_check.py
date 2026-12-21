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
    uv run --with hidapi tools/pad_check.py fwinfo       # ファームのバージョンと、更新できるか（管理用 HID）
    uv run --with hidapi tools/pad_check.py fwupdate app.bin   # 新しいファームを HID で送って入れ替える（ストレージは出ない）

pip の場合:  pip install hidapi  のあと  python tools/pad_check.py test

HID の形（ファームの firmware/src/main.rs と同じ）:
    キー番号は、前面から見て左から 1, 2, 3, 4。
    入力 1 バイト: bit0..bit3 = キー1..キー4 が押されている, bit4 = BOOTSEL
    出力 4 バイト: キー1..キー4 の LED  0 = 消灯, 1 = 点灯, 2 = ゆっくり点滅, 3 = 速い点滅
    書き込みモード命令: 出力が [0xB0, 0x07, 0xF0, 0xA5] のとき、USB ブートローダーへ再起動する
"""
import argparse
import struct
import sys
import time
import zlib

try:
    import hid  # pip install hidapi
except ImportError:
    sys.exit("hidapi が必要です:  pip install hidapi   （または  uv run --with hidapi ...）")

VID, PID = 0x1209, 0x0001
VENDOR_USAGE_PAGE = 0xFF00
MGMT_USAGE_PAGE = 0xFF01  # 管理用 HID（バージョン確認と更新。firmware/src/mgmt.rs）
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


def open_mgmt():
    for info in hid.enumerate(VID, PID):
        if info["usage_page"] == MGMT_USAGE_PAGE:
            dev = hid.device()
            dev.open_path(info["path"])
            return dev
    return None


def mgmt(dev, cmd, timeout_ms=3000, reply=True):
    """64 バイトのコマンドを送り、同じ種類の返事（64 バイト）を待つ。"""
    dev.write([0x00] + list(cmd) + [0] * (64 - len(cmd)))
    if not reply:
        return None
    end = time.time() + timeout_ms / 1000
    while time.time() < end:
        r = dev.read(64, 200)
        if r and r[0] == cmd[0]:
            return bytes(r)
    return None


def cmd_fwinfo(_args):
    dev = open_mgmt()
    if dev is None:
        print("管理用 HID が見つかりません。ファームが古い（更新機能なし）か、ptt-pad が見つかりません。")
        print("古いなら、初回だけ BOOTSEL で ptt-pad-first-flash の UF2 を書き込んでください。")
        return 1
    r = mgmt(dev, [0x01])
    if r is None or r[1] != 0:
        print("返事がありません。")
        return 1
    swap = {0: "通常", 1: "入れ替え直後（確認待ち）", 2: "元に戻した直後", 3: "DFU 待ち"}.get(r[11], str(r[11]))
    print(f"ファーム {r[3]}.{r[4]}.{r[5]}  プロトコル {r[2]}  更新できる: {'はい' if r[6] & 1 else 'いいえ'}  最大サイズ {struct.unpack('<I', r[7:11])[0]} バイト  状態: {swap}")
    return 0


def cmd_fwupdate(args):
    data = open(args.file, "rb").read()
    data += b"\xff" * (-len(data) % 4)
    dev = open_mgmt()
    if dev is None:
        print("管理用 HID が見つかりません（ファームが古い、または未接続）。")
        return 1
    if not args.yes:
        ans = input(f"{args.file}（{len(data)} バイト）を ptt-pad に書き込みます。10〜30 秒かかり、その間キーは使えません。よろしいですか？ [y/N] ")
        if ans.strip().lower() not in ("y", "yes"):
            print("やめました。")
            return 0
    crc = zlib.crc32(data) & 0xFFFFFFFF
    r = mgmt(dev, [0x10] + list(struct.pack("<II", len(data), crc)))
    if r is None or r[1] != 0:
        print(f"開始できません（状態 {None if r is None else r[1]}）")
        return 1
    off = 0
    while off < len(data):
        n = min(56, len(data) - off)
        end = off + n
        wait = end % 4096 == 0 or end == len(data)
        r = mgmt(dev, [0x11] + list(struct.pack("<I", off)) + [n] + list(data[off:end]), timeout_ms=8000, reply=wait)
        off = end
        if wait:
            if r is None or r[1] != 0 or struct.unpack("<I", r[2:6])[0] != off:
                print(f"送信に失敗しました（{off} バイト目、状態 {None if r is None else r[1]}）")
                return 1
            print(f"\r{off * 100 // len(data)}%", end="", flush=True)
    print()
    r = mgmt(dev, [0x12], timeout_ms=8000)
    if r is None or r[1] != 0:
        print(f"仕上げに失敗しました（状態 {None if r is None else r[1]}）")
        return 1
    print("入れ替えを予約しました。ptt-pad が再起動して入れ替えます（約 10〜30 秒）。そのあと fwinfo で版を確認してください。")
    return 0


def main():
    parser = argparse.ArgumentParser(description="ptt-pad 4 キー版の動作確認ツール")
    sub = parser.add_subparsers(dest="cmd", required=True)
    sub.add_parser("test", help="LED とスイッチの一通りの確認")
    sub.add_parser("watch", help="押した/離したを表示")
    sub.add_parser("echo", help="押している間だけ、そのキーの LED を点ける")
    sub.add_parser("chase", help="LED を順番に点灯")
    p = sub.add_parser("bootsel", help="書き込みモード（UF2 ドライブが出る状態）で再起動")
    p.add_argument("-y", "--yes", action="store_true", help="確認しない")
    sub.add_parser("fwinfo", help="ファームのバージョンと、更新できるか")
    p = sub.add_parser("fwupdate", help="新しいファーム（app.bin）を HID で送って入れ替える")
    p.add_argument("file", help="ptt-pad-app.bin")
    p.add_argument("-y", "--yes", action="store_true", help="確認しない")
    p = sub.add_parser("led", help="LED を設定")
    p.add_argument("key", help="1〜4 または all")
    p.add_argument("mode", choices=list(MODES))
    args = parser.parse_args()

    if args.cmd == "fwinfo":
        sys.exit(cmd_fwinfo(args))
    if args.cmd == "fwupdate":
        sys.exit(cmd_fwupdate(args))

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
