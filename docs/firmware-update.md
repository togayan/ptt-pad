# ファームの更新（ストレージを出さずに、PC から）

ptt-pad のファームは、PttPad（または `tools/pad_check.py`）から、USB の HID だけで更新できます。
RPI-RP2 ドライブ（ストレージ）は出ず、ドライバーも要りません。

## しくみ

フラッシュ（2MB。W55RP20 は 2MiB、RAM は 264KiB）を、次のように分けています。

| 場所 | 大きさ | 中身 |
| --- | --- | --- |
| `0x10000000` | 24K まで | ブートローダー（`bootloader/`。embassy-boot-rp） |
| `0x10006000` | 4K | 入れ替えの状態 |
| `0x10007000` | 128K | ACTIVE: いま動くファーム（`firmware/`） |
| `0x10027000` | 132K | DFU: PC から送られた新しいファームの置き場（ACTIVE + 4K） |

使うのは先頭から約 288K だけで、残りは空きです。値は `bootloader/memory.x` と `firmware/memory.x` にあり、同じにしてあります
（ファームの `mgmt.rs` の `ACTIVE_BASE` / `ACTIVE_SIZE` も同じ値）。

更新の流れ:

1. PttPad が、管理用の HID（Usage Page 0xFF01、64 バイト。キーと LED 用の 0xFF00 とは別のインターフェース）で、新しいファームを送る。
2. ファームは 4096 バイトごとに DFU 領域へ書き、最後に全体の CRC32 と先頭のベクター（スタックと開始位置が ACTIVE の中か）を確かめる。
3. 問題なければ「入れ替え予約」の印を付けて再起動。ブートローダーが ACTIVE と DFU を入れ替える（約 5〜10 秒。その間 USB は出ない）。
4. 新しいファームは、起動して 3 秒動いたら「正常」の印を付ける。付かないまま再起動（ウォッチドッグ 4 秒を含む）すると、
   次の起動でブートローダーが元のファームに戻す。入れ替えの途中で電源が切れても、続きから再開する。

つまり、途中で USB を抜いても、新しいファームが固まっても、前のファームで起動します。

## 初回だけ: ブートローダーを入れる

ブートローダーは PC からは入れられないので、最初の 1 回だけ、今までどおり書き込みモードで UF2 を書きます。

1. `ptt-pad-first-flash.uf2` を用意する（リリースの zip の `firmware\` フォルダ、または Releases の `ptt-pad-first-flash-vX.Y.Z.uf2`）。
2. ptt-pad を書き込みモードにする（PttPad の「動作確認…」→「上級者向け」→「書き込みモード（BOOTSEL）にする…」、
   `PttPad.exe --bootsel`、`pad_check.py bootsel`、またはボードの BOOTSEL ボタンを押しながら USB をつなぐ）。
3. 出てきた RPI-RP2 ドライブに、UF2 をコピーする。自動で再起動する。

これは、ブートローダーとファームが 1 つにまとまった UF2 です。以降は、ドライブを出さずに更新できます。
PttPad は、パッドが古い（更新機能のない）ファームのままだと、「ファームが古いです」と知らせて、この手順を案内します。

## 更新のしかた

- PttPad: トレイのメニューの「⚠ ファームが古いです — 更新…」（古いときだけ出ます）、または「動作確認…」→「上級者向け」→「ファームを更新…」。
  PttPad に同梱の `firmware\ptt-pad-app.bin` を送ります。
- コマンド: `pad_check.py fwinfo`（版を見る）、`pad_check.py fwupdate ptt-pad-app.bin`（送って入れ替える）。

ファームの版は `firmware/Cargo.toml` の `version`（`.bin` の中に `PTTPADFW` + major + minor + patch として入る）です。
ファームを変えて配るときは、この版を上げてください（上げないと、PttPad は「同じ版」と見て、更新を勧めません）。

## うまくいかないとき

- 更新が `CRC` や `形が合いません` で止まる: もう一度やり直す。続くなら、`ptt-pad-app.bin` が壊れていないか確認する。
- 更新後に版が変わらない: 新しいファームが起動しきれず、元に戻った可能性がある。診断情報をコピーして知らせてください。
- ptt-pad が出てこない: BOOTSEL ボタンを押しながら USB をつなぎ、`ptt-pad-first-flash.uf2` を書き込み直す（ROM のブートローダーは壊れません）。

## 開発者向け

- ビルド: `cd bootloader && cargo build --release`、`cd firmware && cargo build --release`（どちらも `thumbv6m-none-eabi`）。
- 画像の作成: `python3 tools/elf2image.py uf2 out.uf2 <ブートローダーの ELF> <ファームの ELF>`、`python3 tools/elf2image.py bin app.bin <ファームの ELF>`。
  CI（`build-uf2`）が `ptt-pad-first-flash.uf2` と `ptt-pad-app.bin` を作ります。
- 管理用 HID の命令は `firmware/src/mgmt.rs` の先頭、PC 側は `host/PadManager.cs` と `tools/pad_check.py`。
