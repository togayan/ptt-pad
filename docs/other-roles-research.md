# ボタンの役目を増やす: PC 側（PttPad）でできるかの調査メモ

調査日: 2026-12-19。**実装はしていません。実機での確認もまだです。**
確かさは次の 3 段階で書きます。

- **公式**: 公式ドキュメント（のページか、その検索結果の抜粋）に書いてある
- **推測**: 公式の記述や一般的な Windows の仕組みからの推測。試すまで分からない
- **未確認**: 調べたが根拠が取れなかった

**この調査の限界**: このセッションのネットワークでは、`code.visualstudio.com`、`support.microsoft.com`、`learn.microsoft.com`、`academy.claude.com` などのページ本体を開けませんでした。
そのため、VS Code と Microsoft の記述は検索結果の抜粋に基づき、キー割り当ての細部は版によって変わるので「実機で要確認」としています。Claude のサポート記事 2 本は本文を読めています。

## 結論（4 つの役目ごとに一行）

| # | 役目 | 起動・切り替え (a) | 状態の読み取り (b) |
|---|---|---|---|
| 2-a | VS Code（Copilot チャット） | できそう（ショートカットを送る。押している間だけ押し続ければ PTT になる）。キーは版で変わる。確かさ: 公式（細部は要確認） | 公式の方法は見つからず。UI Automation（UIA）でマイクボタンを読めるかは推測 |
| 2-b | Microsoft 365 Copilot アプリ | できそう（Win+C か Copilot キーの長押しで音声）。確かさ: 公式（検索抜粋） | 公式の方法は見つからず。UIA は未確認 |
| 2-c | Claude デスクトップ（Windows） | キー操作は公式に見つからず。画面のボタン（音声モード）を UIA で押す形になりそう。確かさ: 未確認 | 公式の方法は無し。UIA で「Stop」ボタンなどを見る形は推測 |
| 3 | Windows の音声入力（Win+H） | できる（Win+H を送る。もう一度押すと止まる）。確かさ: 公式（トグル）。送信が効くかは推測 | 公式 API は見つからず。UIA で音声入力バーを見る形は未確認 |
| 4 | PC 全体のマイクミュート | **できる**（Core Audio の API）。確かさ: 公式 | **できる**（取得と変化の通知が公式 API で可能）。確かさ: 公式 |

一番確実なのは **4（PC 全体のマイクミュート）**。ミュート状態を公式 API で取得でき、変化の通知も受けられるので、ランプは確実に「声が届いている」と一致させられます。
2・3 は「起動」はキー送信でほぼできそうですが、**「今聞いているか」を確実に読む公式の手段は見つかりませんでした**。UIA で画面の表示を読む形になり、Teams のときと同じ弱点（言語・更新に弱い）があります。

## 役目ごとの詳細

### 4. PC 全体のマイクを切る（既定のマイクをミュート）

- **操作**（公式）: Core Audio の `IAudioEndpointVolume`（`SetMute` / `GetMute`）で、既定の録音デバイスのミュートを切り替えられます。
  `RegisterControlChangeNotify` で、ミュートが変わったとき（自分や他のアプリが `SetMute` を呼んだとき）のコールバックも受けられます。
- **既定デバイスの切り替え**（公式 API として既知）: `IMMDeviceEnumerator` と `IMMNotificationClient` で、既定のマイクが変わったことを検知できます。今回は本文を取得できていないので、実装前に確認します。
- **押している間だけ話せる（PTT）**: 普段はミュートにしておき、押している間だけ `SetMute(false)` にして、離したら `SetMute(true)` に戻す形になります（推測。API 的には問題なし）。
- **弱点**:
  - デバイスやドライバーによっては、ハードウェア側のミュートがあり、`QueryHardwareSupport` で調べる必要があります（公式）。
  - 排他モードのアプリには効かない場合があります（公式の説明の範囲）。
  - 他のアプリや Windows の設定からミュートを解除されることがありますが、通知でランプは追従できます。
  - Teams の通話ミュート（役目 1）とは別の仕組みです。同時に使うと、デバイスがミュートのまま Teams で話せない、という状態になり得ます。
- **実装の目安**: C# から COM を呼ぶ形。NuGet の外部パッケージを使わない方針なら、必要な COM インターフェースだけを自前で宣言（数十〜百行程度）。NAudio などのライブラリを使う案もあります。

### 3. Windows の音声入力（Win+H）

- **起動・停止**（公式）: Win+H で音声入力（ディクテーション）のツールバーが開き、マイクボタンをもう一度押すか、「入力を停止」と言うか、Win+H をもう一度押すと止まります。つまり**トグル**です。
- **PttPad から**（推測）: `SendInput` で Win+H を送る形。ハードウェアのキーボードと同じに効くか、Win キー系の合成入力が環境で制限されないかは、試すまで分かりません。
- **前提**（公式）: 文字を入力できる場所にフォーカスが必要です。設定で Win+H が無効のことがあります（アクセシビリティ設定）。
- **状態の読み取り**: 公式の API は見つかりませんでした（Microsoft Q&A でも、組み込みの音声入力の状態を取る方法は示されていません）。
  音声入力のバーを UIA で見る案（「聞き取り中」の表示、マイクアイコンの状態）は**未確認**です。実機で UIA ツリーを調べる必要があります。
- **PTT にできるか**: トグルなので、「押している間だけ」にするには、押したときに Win+H で開始、離したときにもう一度 Win+H で停止、という形になります。状態がズレたとき（UI を見ないと分からない）が弱点です。

### 2-a. AI への音声入力: VS Code（Copilot のチャット／エージェント）

- **機能**（公式、検索抜粋）: VS Code Speech 拡張機能が必要。音声チャット（`Voice: Start Voice Chat`、1.87 時点の記述では Ctrl+I）、ディクテーション（ショートカットを**長押しすると PTT**）、チャット入力欄のマイクボタン、`toggleSpeechToText` コマンドがあります。新しい「Voice Mode」（設定 `agents.voice.enabled`）の記事もあります。
- **PttPad から**（推測）: VS Code のウィンドウを前面に出してから、ショートカットを送る。**押している間だけキーを押し続ける**ことで、長押し PTT に合わせられます。
  キー割り当ては版で変わるので、実機の「キーボード ショートカット」（Ctrl+K Ctrl+S）で `voice` / `speech` を検索して確認します（公式の案内）。
- **前面に出す**: Windows は他のアプリを勝手に前面に出すことを制限します。PttPad 自身が入力を受けた直後なら通りやすいですが、確実ではありません（推測）。
- **状態の読み取り**: 公式の外部向け API は見つかりませんでした。VS Code は Electron なので UIA でボタンを見られる可能性はありますが、マイクボタンが「録音中」を名前や状態に出すかは**未確認**です。
- **長押しの弱点**: 前面のウィンドウが VS Code でないとキーが別のアプリに届きます。

### 2-b. AI への音声入力: Microsoft 365 Copilot アプリ

- **起動・音声**（公式、検索抜粋）: Win+C か Copilot キーの**長押し**で、アプリが音声を開始します。オプトインの「Hey Copilot」でも開始できます。個人向けの Copilot アプリは、設定で長押しの動作を選びます。
- **PttPad から**（推測）: Win+C を、押している間だけ押し続ける形（長押し PTT）。Copilot キーの実体のキーコードは今回確認していません。
- **状態の読み取り**: 公式の API は見つかりませんでした。UIA で「聞いている」表示が見えるかは**未確認**です。
- **弱点**: アプリのバージョンや展開状況で、動きが違うという注記があります（公式の抜粋）。

### 2-c. AI への音声入力: Claude デスクトップ（Windows）

- **公式の記述**（サポート記事 2 本を読みました）:
  - 音声モードは、チャット右下の「サウンドウェーブ」ボタンで開始し、「Stop」ボタンで終わります（キーの記述なし）。
  - 「Push-to-talk モード」は、画面上のボタンを押している間だけ話す形で、キーボードのキーではありません。
  - クイックエントリ（Option のダブルタップなど）と、Caps Lock のディクテーションは **Mac 専用**です。記事に「Quick entry is currently only available for macOS users」とあります。
  - Windows のキーボードショートカット、グローバルホットキー、`claude://` などの URL、コマンドラインは、記事に見つかりませんでした。
- **Windows での音声モード**: 記事は「Claude Desktop」と書くだけで Windows を名指ししておらず、Windows で使えるかは記事からは確認できません（**未確認**）。デスクトップで音声のショートカットが無い、という GitHub の issue（Windows 10 の報告）はあります。
- **PttPad から**（推測）: ウィンドウを前面に出し、UIA で「サウンドウェーブ」ボタンを Invoke（クリック相当）する形。Invoke は「クリック」なので、画面上のボタンを「押している間」にはできません（PTT モードは使えず、ハンズフリーを開始して、離したら「Stop」を Invoke する形になる）。
- **状態の読み取り**: 公式の方法は無し。「Stop」ボタンが見えるかどうかで、音声モード中かを判断する形は推測です。

## 設計への影響（実装前に決めること）

- **押したことの伝え方**: 今のファームは、押すと Win+Alt+K を**ファームが直接**送ります。役目を PttPad の設定で変えられるようにするなら、ファームはキー送信ではなく、**「ボタン N が押された／離された」を PC に伝える**形（HID の入力レポート）に変え、PttPad が役目に応じた操作をする形が自然です。
  PttPad が動いていないときのために、ファームの直接送信は残す選択もあります。
- **ランプの意味**: 4 つの役目で、いずれも「声が届いている」を `PC → ボード` の状態（今は 0 / 1 / 2）で表せます。ボタン（ランプ）ごとの状態を送れるよう、レポートに番号を加えます。
- **確実さの順**: 4（確実）> 3 ≒ 2-b（起動はできそう、状態は未確認）> 2-a > 2-c。
- **共通の弱点**: 前面に出す操作の制限、管理者権限で動くアプリへの `SendInput` の制限（UIPI）、表示言語、アプリ更新での UI 変更。

## 実機で確認する手順（次の一歩）

1. **4**: 既定のマイクで `GetMute` / `SetMute` と変化の通知が動くか（短い C# の試作で確認）。
2. **3**: Win+H を `SendInput` で送ってバーが出るか。出ている間の UIA ツリー（Accessibility Insights で）を、聞き取り中と停止中で比べる。
3. **2-a**: VS Code のキー割り当て（`voice` / `speech`）と、長押しで開始・離して停止になるか。マイクボタンの UIA の名前と状態を、録音中と停止中で比べる。
4. **2-b**: Win+C 長押しで音声が始まり、離して止まるか（設定による）。
5. **2-c**: Windows 版で音声モードが使えるか。「サウンドウェーブ」ボタンと「Stop」ボタンの UIA 名を調べる。

## 出典

- VS Code: Voice support — https://code.visualstudio.com/docs/configure/accessibility/voice （検索結果の抜粋。本文は未取得）
- VS Code 1.86 / 1.87 の記事（Voice Start Voice Chat、長押し） — https://visualstudiomagazine.com/Articles/2024/02/02/vs-code-1-86.aspx?p=1 ／ https://visualstudiomagazine.com/articles/2024/02/29/vs-code-1-87.aspx?p=1
- VS Code 1.137 の Voice Mode の記事 — https://www.neowin.net/news/visual-studio-code-1137-adds-voice-mode-and-automations/ （見出しのみ）
- Microsoft 365 Copilot: 音声チャットのヘルプ — https://support.microsoft.com/en-us/microsoft-365-copilot/use-your-voice-to-chat-with-microsoft-365-copilot ／ Windows でのアクセス — https://support.microsoft.com/en-us/microsoft-365-copilot/access-microsoft-365-copilot-on-windows （検索結果の抜粋。本文は未取得）
- Claude: Use voice mode — https://support.claude.com/en/articles/11101966-use-voice-mode （本文を確認）
- Claude: Use quick entry with Claude Desktop on Mac — https://support.claude.com/en/articles/12626668-use-quick-entry-with-claude-desktop-on-mac （本文を確認。Windows は対象外と明記）
- Claude Desktop に音声ショートカットが無いという要望（GitHub issue） — https://claudeissues.com/issue/59400-feature-desktop-app-expose-a-configurable-keyboard-shortcut-for-voice-dictation
- Windows 音声入力（Win+H）: https://support.microsoft.com/en-us/windows/hardware/input-devices/open-the-dictation-toolbar ／ 状態を取る方法の質問（有効な回答なし） https://learn.microsoft.com/en-us/answers/questions/1611117/how-to-get-system-win-h-voice-input-status-result
- Core Audio: IAudioEndpointVolume::RegisterControlChangeNotify — https://learn.microsoft.com/en-us/windows/win32/api/endpointvolume/nf-endpointvolume-iaudioendpointvolume-registercontrolchangenotify ／ Endpoint Volume Controls — https://learn.microsoft.com/en-us/windows/win32/coreaudio/endpoint-volume-controls
