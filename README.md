# ptt-pad

Teams やAIアシスタント用の物理プッシュトゥトーク（PTT）ボタン。RP2040 + Rust (Embassy)。

現在の動作（**4 キー版**）:

- 4 つのキー（押しボタン + LED）と BOOTSEL ボタンの「押した／離した」を、USB の HID（ベンダー定義、ドライバー不要）で PC に送ります。
  **ファームはキー操作（Win+Alt+K など）を送りません。** 各キーの役目は PC 側のソフトが決める設計です。
- PC から出力レポートを送ると、キーごとの LED を点灯・消灯・点滅できます。
- PC のソフトが無くても、ハードの確認ができます。起動時に LED が順番に点灯し、PC から最初の指示が来るまでは、押している間そのキーの LED が点きます。
- PC 側: 動作確認ツール `tools/pad_check.py`（Python）があります。常駐プログラム PttPad は **4 キー版への対応が途中**です（下の「PC 側の常駐プログラム」）。

> **v0.1.x からの変更**: HID の形を変えたので、v0.1.x 系の PttPad・`led_test.py` とは互換がありません（キーボードとしては認識されなくなりました）。
> ファームと PC 側ソフトは、必ず 4 キー版どうしで使ってください。

## フォルダ構成

```
firmware/  ボードのファーム (Rust / Embassy)
host/      PC 側の常駐プログラム PttPad (C# / .NET)
tools/     動作確認ツール (pad_check.py)
docs/      調査メモ
```

## ダウンロード（Releases）

[Releases](../../releases) の最新版から、ログインなしで落とせます（リポジトリ公開後）。

- `ptt-pad-vX.Y.Z.uf2` … ボードに書き込むファーム
- `PttPad-win-x64-vX.Y.Z.zip` … PC 側の常駐プログラム（展開して `PttPad.exe` を実行）

`vX.Y.Z` のタグを push する（または GitHub の Releases 画面で新しいタグ付きのリリースを作る）と、GitHub Actions が両方をビルドして Releases に添付します。

## UF2 の落とし方（Actions から）

1. GitHub のこのリポジトリの **Actions** タブを開く
2. 一番上（最新）の `build-uf2` の実行をクリック
3. 下の **Artifacts** にある `ptt-pad-uf2` をクリックして zip をダウンロード
4. zip を展開すると `ptt-pad.uf2` が出てきます

（ダウンロードにはGitHubへのログインが必要です。緑のチェックが付いた実行を選んでください。）

## 書き込み手順

1. ボードの **BOOTSEL ボタンを押したまま** USB で PC に挿す
2. `RPI-RP2` というドライブが現れたらボタンを離す
3. `ptt-pad.uf2` をそのドライブにコピーする
4. 自動で再起動します（LED が順番に点灯します）。PC には「HID デバイス」として認識されます（ドライバー不要）

### ケースを開けずに書き込みモードにする

この版以降のファームが書き込まれていれば、BOOTSEL ボタンを押さなくても、PC から命令を送って書き込みモード（`RPI-RP2` ドライブが出る状態）にできます。
命令を送ると、4 つの LED が一度全部点灯して、USB ブートローダーで再起動します。

- PttPad: トレイのメニュー「ファーム書き込みモードにする（BOOTSEL）」、または `PttPad.exe --bootsel`（確認なしは `--yes` も付ける）
- Python: `uv run --with hidapi tools/pad_check.py bootsel`（確認なしは `-y`）

**この機能を入れる最初の 1 回だけは、BOOTSEL ボタンを押して書き込む必要があります。** ファームが古いと、命令を送っても何も起きません。

## 配線

Pico のピン番号（W55RP20-EVB-PICO は Pico と同じ配置の前提で、実物は未確認）。前面から見て、キー1 が左端、キー4 が右端。

| キー | LED | スイッチ | GND |
|---|---|---|---|
| キー1（左端） | 19 番ピン GP14 | 20 番ピン GP15 | 18 番ピン |
| キー2 | 11 番ピン GP8 | 12 番ピン GP9 | 13 番ピン |
| キー3 | 6 番ピン GP4 | 7 番ピン GP5 | 8 番ピン |
| キー4（右端） | 1 番ピン GP0 | 2 番ピン GP1 | 3 番ピン |

- スイッチ: 片側を GPIO、もう片側を GND につなぎます。内蔵プルアップを使うので外付けの抵抗は不要です（押すと Low）。
- LED: `GPIO → 330Ω前後の抵抗 → LED のアノード、カソード → GND`。点灯の向きを逆にしたい場合は `LED_ACTIVE_HIGH` を `false` にします。
- ピンを変えるときは `firmware/src/main.rs` の `main()` 内の `Output::new(p.PIN_..)` / `Input::new(p.PIN_..)` を変えます。
- BOOTSEL ボタンも、入力として PC に送られます（bit4）。不要なら `USE_BOOTSEL` を `false` に。
- ボード上の LED（GP25）は使いません。

## 動作確認（ハードとファーム）

1. UF2 を書き込む（上の手順）。挿すと、**LED が左から右へ（キー1→4 の順に）一度ずつ点灯**します（ここまでで LED の配線は確認できます）。
2. PC のソフトを起動する前は、**キーを押している間だけ、そのキーの LED が点きます**（スイッチと LED の確認）。
3. PC から確認ツールを使います（Python 3 が必要。`uv` があれば pip 不要）。

```
uv run --with hidapi tools/pad_check.py test     # LED とスイッチを一通り確認（まずこれ）
uv run --with hidapi tools/pad_check.py watch    # 押した/離したをリアルタイム表示
uv run --with hidapi tools/pad_check.py echo     # 押している間だけ、そのキーの LED を点ける（PC 経由）
uv run --with hidapi tools/pad_check.py led 2 blink   # キー2 の LED を点滅 (on / off / blink / fast)
uv run --with hidapi tools/pad_check.py led all off   # 全部消灯
```

`pip` の場合は `pip install hidapi` のあと `python tools/pad_check.py test` です。
`test` は、LED の点灯・点滅を目で見て答え、続けて各キーを押して、押下と離しを確認します。最後に OK / NG の一覧が出ます。
「ptt-pad が見つかりません」と出る場合は、USB を挿し直し、4 キー版のファームが書き込まれているか確認してください。

### HID の形（自作ソフト向け）

VID `0x1209` / PID `0x0001`、usage page `0xFF00` のインターフェース。レポート ID は使いません。

- 入力 1 バイト（ボード → PC）: bit0〜bit3 = キー1〜4 が押されている、bit4 = BOOTSEL。変化したときと 1 秒ごとに送ります。
- 出力 4 バイト（PC → ボード）: キー1〜4 の LED。`0` = 消灯、`1` = 点灯、`2` = ゆっくり点滅（1 Hz）、`3` = 速い点滅（4 Hz）。
  hidapi で書くときは先頭にレポート ID の `0` を付けて `[0x00, k1, k2, k3, k4]`。
- 書き込みモード命令: 出力が `[0x00, 0xB0, 0x07, 0xF0, 0xA5]`（先頭の 0 はレポート ID）のとき、USB ブートローダーへ再起動します。
  LED の値は `0`〜`3` だけなので、LED の指示とは取り違えません（LED の値に `3` より大きいものを含む出力は、LED としては無視します）。
- PC から最初の出力レポートを受けると、LED は PC の指示だけに従います（それまでは押している間だけ点灯）。

## PC 側の常駐プログラム（PttPad）

キーが押されると PttPad がショートカットを送ります（ボード自体はキー番号を送るだけです）。

| キー（既定） | 押したとき | LED |
|---|---|---|
| `TeamsKey`（4・右端） | Win+Alt+K（Teams のミュート切り替え）。ミュート中から話せる状態にするとき、音声入力が開いていれば先に Esc で閉じる | Teams が話せる間、点灯 |
| `VoiceKey`（3） | Windows の音声入力（Win+H）。閉じている → 開いて聞き取り開始／聞き取り中 → Esc で閉じる／開いたまま止まっている → 再開 | 聞き取り中は点灯、開いたまま止まっている間はゆっくり点滅 |

- 音声入力を始めるとき、Teams が話せる状態なら、先に Win+Alt+K でミュートします。
- 音声入力が止まったまま開いている状態が `VoiceAutoCloseSeconds`（既定 30 秒）続くと、PttPad が Esc で閉じます。
- 音声入力の「開いているか」は、TextInputHost の小窓（Xaml_WindowedPopupClass。142x82 と 307x519 の 2 つ、explorer の子ウィンドウ）の **cloak / uncloak のイベント**（SetWinEventHook）で見ます。ウィンドウの列挙では子ウィンドウが取れないためです。PttPad の起動時にすでに開いていた場合は、「閉じている」とみなします（次の開閉で直ります）。
- 「聞き取り中か」は、既定の録音デバイスで **TextInputHost のオーディオセッションが Active か**（WASAPI）で見ます。Active = 聞き取り中（マイクが青）、Inactive = 止まっている（マイクが灰色）または閉じている。マイクのボタンは UI Automation では読めませんでした。
- 録音デバイスが読めないときは、「開いている = 聞き取り中」として動きます（ランプは開いている間点灯）。
- Esc はフォーカスのある窓に届くため、音声入力の入力先の窓が前にあることが前提です。効くかどうかは下の「確認診断」で確かめてください。

Teams の通話画面のミュートボタンを UI Automation で読み（約 0.3 秒ごと）、状態をボードの LED に送ります（変化したときと、1 秒ごとの再送）。
タスクトレイに常駐します（アイコン: 灰 = 通話外、緑 = 解除中、赤 = ミュート中）。
調査メモは [docs/pc-side-mute-state.md](docs/pc-side-mute-state.md)。**実際に読めるかは環境（Teams のバージョンや表示言語）によるため**、まず診断モードで確認してください。

### 落とし方・起動

1. Actions の最新の `build-host` の実行を開き、Artifacts の `PttPad-win-x64` をダウンロードして展開
2. `PttPad.exe` をダブルクリック（.NET 11 のデスクトップランタイムが必要。自己完結ではありません）
3. ボードを挿した状態で、Teams の会議に入ってミュートを切り替える

### 診断モード（読めない・ズレるとき）

Teams の窓の UI Automation ツリーと、ミュートボタン候補の名前・状態をファイルに書き出します。

1. 会議に入り、**ミュート中**にして、トレイアイコンを右クリック →「診断を保存: ミュート中」
2. **解除**にして →「診断を保存: 解除中」
3. 通話外（会議を抜けた状態）で →「診断を保存: 通話外」
4. 「ログ・診断のフォルダを開く」で `diagnose-*.txt` を確認

コマンドからは `PttPad.exe --diagnose muted` のようにも実行できます（`--raw` を付けると名前を全部出します）。

- 既定ではボタン類以外の「名前」は文字数だけ書き、会議名や参加者名が出ないようにしています。
  ただし**ボタンの名前や、タスクバーのマイク関連の名前は出る**ので、共有・公開する前に必ず中身を確認してください。
- ログと診断は `%LOCALAPPDATA%\ptt-pad\` に保存されます。ログにウィンドウタイトルは書きません。

### 音声入力（Win+H）パネルの診断

Windows の音声入力パネルを、UI Automation で見つけられるか・開いているか・聞き取り中かが読めるかを調べます（**読むだけで、何も操作しません**）。

```
PttPad.exe --diagnose-voicetyping 名前 --watch 60 --interval 2
```

- `--watch 秒数`: その間、`--interval` 秒ごと（既定 2 秒）に、パネルのボタンの名前・トグル状態を記録します。省略すると 1 回だけ書き出します。
- `--raw`: ボタン以外の名前も全部出します（共有前に必ず中身を確認）。
- 終わるとダイアログでファイルの場所が出ます。保存先は `%LOCALAPPDATA%\ptt-pad\diagnose-voicetyping-*.txt` です。

**ガイド付き（おすすめ）**: `PttPad.exe --diagnose-voicetyping guided --guided`

画面の右上に案内のウィンドウが出て、手順（メモ帳を前に出す → Win+H で開く → 聞き取り中 → 話す → 黙って待つ → もう一度 Win+H → … → Esc で閉じる）を 1 つずつ指示します。
操作が終わるたびに **Enter**（または案内の「次へ」）を押すと、記録に時刻付きの印が入り、その時点の TextInputHost などのウィンドウの中身（ボタンの名前・AutomationId・トグル状態・有効/無効）も書き出します。
イベントの記録は手順の間ずっと続きます。案内のウィンドウはフォーカスを奪わないので、メモ帳に文字を入れたまま進められます。
このツールが見るのは「Enter キーが押されたかどうか」だけです（他のキーや入力内容は見ません）。出力は `diagnose-voicetyping-guided-*.txt` です。

時間で記録する場合の手順の例（メモ帳などの文字を入れられる窓を前に出しておく）:

1. パネルを出す前: `PttPad.exe --diagnose-voicetyping closed`
2. `PttPad.exe --diagnose-voicetyping session --watch 60` を実行し、60 秒の間に
   Win+H でパネルを開く → マイクを押して聞き取り中にする → もう一度押して止める → Esc で閉じる
   （各操作は 10 秒くらい間を空けると、記録のどの時点か分かりやすいです）
3. 「ログ・診断のフォルダを開く」で、ファイルを確認

出力には次が入ります。

- UIA のルート直下のウィンドウ一覧と、候補（TextInputHost などのプロセス）のツリー
- **Win32 で直接列挙した全ウィンドウ**（隠れたものも。プロセス名・クラス名・表示/cloak 状態・位置・スタイル・z-band）と、候補の子ウィンドウ・UIA の中身
- `--watch` 中は、ウィンドウの作成・破棄・表示・非表示・前面化・フォーカス、UIA のフォーカス変化を**時刻付き**で記録（Win+H を押した時に何が現れて消えるかを見るため）

候補はプロセス名で決めます（タイトルでは判定しません）。クリップボード履歴などが同じ窓に入っていることがあるので、既定ではボタン以外の名前を伏せています。

### 音声入力の確認診断（Win+H を PttPad から送って効くか）

```
PttPad.exe --diagnose-voicetyping 名前 --probe
```

案内に従ってメモ帳を前に出し、Enter を押すたびに、PttPad が **実際に Win+H / Esc を送り**、2 秒後にパネルが開閉したか、小窓の cloak 状態とオーディオセッションが読めたかを記録します。
閉じている・聞き取り中（マイクが青）・止まっている（マイクが灰色）の 3 状態で読み取りを残します。出力は `diagnose-voicetyping-probe-*.txt` です。
小窓の cloak 状態（開閉）と、録音デバイスのオーディオセッション（TextInputHost が Active か）を、3 状態で残します。

### 設定（任意）

`PttPad.exe` と同じフォルダに `ptt-pad.json` を置くと、既定値を上書きできます。
ボタン名が日本語表示などで合わない場合は、診断の結果を見て `MutedButtonPattern`（「いまミュート中」を示すボタン名の正規表現）と
`UnmutedButtonPattern` を直します。`TeamsKey` は Teams のキー（前面から見て左から 1〜4、既定は右端の 4）、`VoiceKey` は Win+H（音声入力）のキー（既定 3、0 で使わない。TeamsKey と同じにはできません）です。音声入力の小窓のプロセス名・クラス名（`VoiceHostProcess`、`VoiceWindowClass`）は `host/Config.cs` を見てください。

```json
{
  "PollIntervalMs": 300,
  "TeamsKey": 4,
  "VoiceKey": 3,
  "VoiceAutoCloseSeconds": 30,
  "ResendIntervalMs": 1000,
  "MutedButtonPattern": "unmute|ミュート\\s*解除",
  "UnmutedButtonPattern": "mute|ミュート"
}
```

### 開発メモ（PttPad）

- `host/`（C#、`net11.0-windows`、win-x64、WinForms + WPF の UIAutomationClient）。HID は外部ライブラリなしで Windows API を直接呼びます。
- 手元で .NET 11 が無い場合は `dotnet build host -p:PttTfm=net10.0-windows` で別の TFM を指定できます。

## 開発メモ

- ファームのビルド: `cd firmware && cargo build --release`（`thumbv6m-none-eabi` ターゲットが必要）
- 今後: PC 側の常駐プログラム（Teams の実ミュート状態の取得）、外付けボタン（押している間だけ PTT / 短押しでトグル）、外付け LED、PC 側常駐プログラム

## ライセンス

MIT License（[LICENSE](LICENSE)）。
