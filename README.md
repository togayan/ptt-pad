# ptt-pad

Teams やAIアシスタント用の物理プッシュトゥトーク（PTT）ボタン。RP2040 + Rust (Embassy)。

現在の動作:

- **外付けのタクトスイッチ（または BOOTSEL ボタン）を押すと、PC に Win+Alt+K（Windows 11 の会議ミュート切り替え）が送られます。**
  ボードは USB キーボードとして認識されます。
  （Windows 11 の通話ミュート機能に対応した Teams では、Teams が背面にあってもミュートが切り替わります。対応していない Teams（個人用など）では効かないので、その場合は Ctrl+Shift+M を使う必要があります。）
- **PC から LED を制御できます。** キーボードとは別にベンダー定義の HID インターフェース（ドライバー不要）があり、
  出力レポート 1 バイト（0 = 通話外、1 = ミュート中、2 = 話せる）を送ると、**話せる時（ミュート解除中）だけ外付け LED が点灯**します。
  ボタンを押した瞬間にはファームが LED を先に切り替え（通話外のときは変えません）、あとから PC が送る状態で答え合わせします。
  押した直後の 2 秒間は、古い状態で LED が戻らないよう PC からの状態を無視します。
  Teams の実際のミュート状態を読んで LED に送る PC 側プログラム（PttPad）は `host/` にあります（下の「PC 側の常駐プログラム」）。

## フォルダ構成

```
firmware/  ボードのファーム (Rust / Embassy)
host/      PC 側の常駐プログラム PttPad (C# / .NET)
tools/     動作確認用スクリプト (LED 点灯テストなど)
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
4. 自動で再起動して、キーボードとして認識されます

## 使い方

会議中にスイッチを押すと、ミュートが切り替わります。話せる時だけ LED が点灯します。
BOOTSEL ボタンも同じように使えます（外付けスイッチだけにしたい場合は `firmware/src/main.rs` の `USE_BOOTSEL` を `false` に）。
（BOOTSEL を押したまま挿すと書き込みモードに入るので、動作確認は挿したあとに押してください。）

## 外付けスイッチ

- **GP16**（基板の 21 番ピン）と **GND**（23 番ピン）の間にタクトスイッチを 1 個つなぎます（21 番の隣は GND ではなく GP17 なので、GND は 2 つ先の 23 番です）。
- 内蔵プルアップを使うので、外付けの抵抗は不要です（押すと Low）。チャタリングはファームで吸収します。
- LED は GP14（19 番ピン）と GND（18 番ピン）で、スイッチとは基板の反対側になります。
- **注意**: GP16〜GP21 は基板上の W5500（イーサネット）の SPI と共用です。ファームは W5500 を使いませんが、GP16 は W5500 の MISO にあたるため、スイッチが効かない・誤作動する場合は、W5500 と無関係な **GP22（29 番ピン、隣の 28 番が GND）** に変えてください（`PIN_16` を `PIN_22` に）。
- ピンを変えるときは `firmware/src/main.rs` の `Input::new(p.PIN_16, ...)` の `PIN_16` を変えます。
- ピン番号は Pico と同じ配置の前提で、実物（W55RP20-EVB-PICO）は未確認です。

## 外付け LED

- 仮のピン: **GP14**（基板の 19 番ピン）。隣の 18 番ピンが GND なので、
  `GP14 → 330Ω前後の抵抗 → LED のアノード、LED のカソード → GND` とつなげば、短い配線で済みます。
  W5500 が使う GP16〜21 と、ボード上 LED の GP25 を避けた選択です（ピン配置は Pico と同じ前提で、実物は未確認）。
- 別のピンにするときは `firmware/src/main.rs` の `Output::new(p.PIN_14, ...)` の `PIN_14` を変えるだけです。
  LED を電源側につないで Low で点灯させたい場合は `LED_ACTIVE_HIGH` を `false` にします。
- 電源投入直後と通話外のときは消灯です（点灯するのは話せる時だけ）。

### PC からの点灯テスト

Python と hidapi を使います（ボードをキーボードとして挿した状態で実行）。

```
pip install hidapi
python tools/led_test.py live    # 点灯（話せる = ミュート解除中）
python tools/led_test.py muted   # 消灯（ミュート中）
python tools/led_test.py idle    # 消灯（通話外）
python tools/led_test.py blink   # 点滅。Ctrl+C で終了
```

自作の常駐プログラムからは、VID `0x1209` / PID `0x0001` の、usage page `0xFF00` のインターフェースに
`[0x00, 状態]`（先頭はレポート ID の 0、状態は 0 = 通話外、1 = ミュート中、2 = 話せる）を書き込みます。

## PC 側の常駐プログラム（PttPad）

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

### 設定（任意）

`PttPad.exe` と同じフォルダに `ptt-pad.json` を置くと、既定値を上書きできます。
ボタン名が日本語表示などで合わない場合は、診断の結果を見て `MutedButtonPattern`（「いまミュート中」を示すボタン名の正規表現）と
`UnmutedButtonPattern` を直します。

```json
{
  "PollIntervalMs": 300,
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
