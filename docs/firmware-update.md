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
2. ファームは 4096 バイトごとに DFU 領域へ書き、最後に全体の CRC32、先頭のベクター（スタックと開始位置が ACTIVE の中か）、**署名**を確かめる。
3. すべて通ったときだけ「入れ替え予約」の印を付けて再起動。署名が無い・合わないものは、予約しない（＝入れ替わらない）。ブートローダーが ACTIVE と DFU を入れ替える（約 5〜10 秒。その間 USB は出ない）。
4. 新しいファームは、起動して 3 秒動いたら「正常」の印を付ける。付かないまま再起動（ウォッチドッグ 4 秒を含む）すると、
   次の起動でブートローダーが元のファームに戻す。入れ替えの途中で電源が切れても、続きから再開する。

つまり、途中で USB を抜いても、新しいファームが固まっても、前のファームで起動します。

## 署名（安全のため）

PC から送った更新は、**署名付きのものだけ**を ptt-pad が受け付けます（ed25519。送ったイメージ全体の SHA-512 に署名し、
ファームに入れた公開鍵 `firmware/update-pubkey.hex` で確かめます。embassy-boot の ed25519 検証と同じ方式）。
署名の確認は、予約を付ける前に、いま動いているファームがします。ブートローダーは、予約の付いたものを入れ替えるだけで、
予約を付けられるのは署名の確認を通ったときだけです。

- **BOOTSEL はボタンだけ**: PC のソフトから書き込みモードに入る命令は、ファームにも PttPad にもありません（PR #11 のものは外しました）。
  ボタンを押せる人（基板に触れる人）は信用する前提です。RP2040 の BOOTSEL は ROM にあって止められず、押せば署名なしのファームも、
  ブートローダーごと書き換えられます。それも拒みたいなら、セキュアブートのある RP2350 系に替える必要があります（今は不要としています）。
- 署名の鍵が入っていないファーム（`update-pubkey.hex` が全部 0 のまま）は、どの更新も受け付けません（`fwinfo` に「署名の鍵: 未設定」と出ます）。
- 古い版への戻し（ロールバックの防止）はしていません。署名のある古い版を送れば、古い版が入ります。

### 鍵の持ち方

- 署名には `tools/sign_image.py`（標準ライブラリだけの Python。ed25519 は RFC 8032 の実装）を使います。
- **秘密鍵**は、リポジトリに入れません（`*.key` は .gitignore 済み）。置き場所は 2 つ:
  - GitHub の **Environment「release」の Secrets** `PTT_PAD_SIGNING_KEY`（秘密鍵の 16 進 64 文字）。リポジトリ全体の Secrets には**置きません**
    （リポジトリ全体の Secrets は、どのブランチのワークフローからも読めるので、ワークフローを書き換えたブランチを push すると取り出せてしまいます）。
  - 作った人の手元のバックアップ（パスワード管理ソフトなど）。なくすと、署名付きの更新ができなくなります（そのときは BOOTSEL で、新しい鍵を入れたファームを書き込み直します）。
- **公開鍵**は、`firmware/update-pubkey.hex` に入れます（公開してよい値です）。
- 署名するのは、リリースの `sign` ジョブ（`.github/workflows/release.yml`）だけです。このジョブだけが Environment「release」を使い、
  Environment の設定で「v* タグからだけ」「本人の承認があるときだけ」動きます。ブランチへの push や PR のビルド（`build-uf2`）は、鍵に触れず、署名なしで続きます
  （その `ptt-pad-app.bin` は、ptt-pad に更新として受け付けられません）。
- `sign` ジョブはタグの時点のコード（`tools/sign_image.py`）を、鍵を持った状態で動かします。だから、v* タグを作れる人を本人だけにします（下の設定 4）。

### GitHub の画面での設定（本人が行う。1 回だけ）

1. **Environment を作る**: リポジトリの Settings → Environments → New environment → 名前は `release`。
2. **承認者**: その Environment の「Required reviewers」に本人を入れる（Save）。リリースのたびに、承認のボタンを押すまで `sign` ジョブは止まります。
   自分が作った実行を自分で承認できるように、「Prevent self-review」は**オフ**のままにします（承認者が本人 1 人のため）。
3. **デプロイ元を v\* タグに絞る**: 同じ画面の「Deployment branches and tags」→「Selected branches and tags」→ Add → 種類は **Tag**、パターンは `v*`。
   （ブランチの実行や、v* 以外のタグの実行は、この Environment を使えません。）
4. **v\* タグの保護**: Settings → Rules → Rulesets → New ruleset → New tag ruleset。Target tags に `v*` を入れ、
   Restrict creations（作成を制限）、Restrict updates（更新を制限）、Restrict deletions（削除を制限）をオンにする。Bypass list には、本人（リポジトリの管理者）だけを入れる。
   これで、v* タグを作れるのは本人だけになります（クラウドの開発セッションの push では、タグを作れません）。
5. **Secrets**: その Environment の「Environment secrets」→ Add secret → 名前 `PTT_PAD_SIGNING_KEY`、値は秘密鍵の中身（下の手順 1 で作ったファイルの 64 文字）。
   リポジトリ全体の「Repository secrets」には入れないでください。

設定のあとでも、`sign` ジョブは Environment の設定を毎回見ます。設定が足りなくて動かないときは、Actions の実行画面に理由が出ます。

### 鍵を作る（最初の 1 回）

1. 手元で `python3 tools/sign_image.py keygen`。`ptt-pad-signing.key`（秘密鍵）ができ、公開鍵（16 進 64 文字）が表示されます。
   秘密鍵のファイルは、リポジトリのフォルダの外に移して、バックアップを取る。チャットや issue には貼らない。
2. 公開鍵（表示された 64 文字だけ。公開してよい）を、開発のセッションに渡す。`firmware/update-pubkey.hex` に入れてコミットします（秘密鍵は渡さない）。
3. 上の「GitHub の画面での設定」の 5 で、秘密鍵を Environment「release」の Secrets に入れる。
4. 公開鍵を入れてビルドした `ptt-pad-first-flash.uf2` を、BOOTSEL ボタンで書き込む（初回の手順は次の節）。
5. 手元で署名して試すとき（CI を使わない確認）: `python3 tools/sign_image.py sign ptt-pad-app.bin --key ptt-pad-signing.key`（`ptt-pad-app.sig` ができる）。
   木曜のような実機の確認は、これで足ります（タグを切らなくてよい）。

## 初回だけ: ブートローダーを入れる

ブートローダーは PC からは入れられないので、最初の 1 回（と、ブートローダーが壊れたとき）は、**ケースを開けて BOOTSEL ボタン**で UF2 を書きます。

1. `ptt-pad-first-flash.uf2` を用意する（リリースの zip の `firmware\` フォルダ、または Releases の `ptt-pad-first-flash-vX.Y.Z.uf2`）。
2. 基板の BOOTSEL ボタンを押したまま USB でつなぎ、`RPI-RP2` ドライブが出たらボタンを離す。
3. ドライブに UF2 をコピーする。自動で再起動する。

これは、ブートローダーとファーム（と公開鍵）が 1 つにまとまった UF2 です。以降は、ドライブを出さずに更新できます。
PttPad は、パッドが古い（更新機能のない）ファームのままだと、「ファームが古いです」と知らせて、この手順を案内します。

## 更新のしかた

- PttPad: トレイのメニューの「⚠ ファームが古いです — 更新…」（古いときだけ出ます）、または「動作確認…」→「ファーム」→「ファームを更新…」。
  PttPad に同梱の `firmware\ptt-pad-app.bin` と、その署名 `ptt-pad-app.sig` を送ります。
- コマンド: `pad_check.py fwinfo`（版を見る）、`pad_check.py fwupdate ptt-pad-app.bin`（同じ場所の `.sig` と一緒に送って入れ替える）。

ファームの版は `firmware/Cargo.toml` の `version`（`.bin` の中に `PTTPADFW` + major + minor + patch として入る）です。
ファームを変えて配るときは、この版を上げてください（上げないと、PttPad は「同じ版」と見て、更新を勧めません）。

## うまくいかないとき

- 更新が `CRC` や `形が合いません` で止まる: もう一度やり直す。続くなら、`ptt-pad-app.bin` が壊れていないか確認する。
- 更新後に版が変わらない: 新しいファームが起動しきれず、元に戻った可能性がある。診断情報をコピーして知らせてください。
- 状態 7（署名が合わない）: `.sig` が違う `.bin` のものか、鍵が違う。状態 8（鍵が未設定）: 公開鍵の入っていないファームなので、鍵を入れた UF2 を BOOTSEL ボタンで書く。
- ptt-pad が出てこない: BOOTSEL ボタンを押しながら USB をつなぎ、`ptt-pad-first-flash.uf2` を書き込み直す（ROM のブートローダーは壊れません）。

## 開発者向け

- ビルド: `cd bootloader && cargo build --release`、`cd firmware && cargo build --release`（どちらも `thumbv6m-none-eabi`）。
- 画像の作成: `python3 tools/elf2image.py uf2 out.uf2 <ブートローダーの ELF> <ファームの ELF>`、`python3 tools/elf2image.py bin app.bin <ファームの ELF>`。
  CI（`build-uf2`）が `ptt-pad-first-flash.uf2` と `ptt-pad-app.bin`（署名なし）を作ります。署名付きの `ptt-pad-app.sig` は、リリースの `sign` ジョブだけが作ります。
- 管理用 HID の命令は `firmware/src/mgmt.rs` の先頭、PC 側は `host/PadManager.cs` と `tools/pad_check.py`。
