# PC 側常駐プログラム: Teams / Windows のミュート状態をどう読むか（調査メモ）

調査日: 2026-12-19。**実機での確認はまだ。** 各項目に「根拠」と「未確認」を分けて書いています。
出典は末尾。Microsoft Learn の API リファレンスは今回のセッションから開けなかったため、API 名の一部は二次情報（Mumble の PR）経由で、そこは「未確認」と明記しています。

## 結論（先に）

1. **「Windows 11 の通話ミュート（タスクバーのマイク / Win+Alt+K）の現在状態を読む公開 API」は、見つけられませんでした。**
   この機能は、通話するアプリ自身が WinRT の VoIP 通話 API（`Windows.ApplicationModel.Calls` の `VoipCallCoordinator`）に「いまミュート／解除」と通知し、Windows 側のボタンが押されるとアプリに通知が来る仕組みのようです（Mumble の PR の説明による。Microsoft の公式ページは未確認）。
   つまり状態の持ち主は Teams で、**外部プロセスが読む窓口は見つかっていません。**
2. **Teams の外部アプリ向け API（旧サードパーティ会議制御）は 2026-06-30 に廃止**（Message Center MC1266901）。ミュート状態の同期はこれに頼れません。後継の公開デスクトップ API は見つかっていません。
3. **現実的な候補は UI Automation（UIA）で画面上のボタン／アイコンの状態を読む方法**で、ポーリング前提です。確実さは中程度で、実機で試して初めて判断できます。
4. 調べる順番の提案: **(A) Teams ウィンドウのミュートボタンを UIA で読む → (B) タスクバーのマイクアイコンを UIA で読む → (C) 音声セッション（Core Audio）の変化を見る**。まず実機で UIA ツリーをダンプして、どれが取れるか確認するのが最短です。
5. 常駐プログラムは、**調査は Python（uv）、本番は C#（単一 exe を GitHub Actions でビルド）**を提案します。

## 候補ごとの評価

| # | 方法 | 読める情報 | 確実さ | 主な弱点 | 通知かポーリングか |
|---|---|---|---|---|---|
| 1 | 公開 API で Windows の通話ミュート状態を読む | - | 見つからず | 状態はアプリ（Teams）側が持つ。外部から読む窓口は未確認 | - |
| 2 | **Teams ウィンドウのミュートボタンを UIA で読む** | ボタン名「ミュート / ミュート解除」（Mute/Unmute） | 中。MuteAlert という既存の Windhawk mod が同じ方法で Teams などを扱っている（出典 5） | 表示言語でボタン名が変わる（日本語設定は要確認）。Teams の更新で UI が変わると壊れる。会議ウィンドウが無い・最小化中は取れない可能性。ブラウザ版は不可に近い | UIA イベントも使えるが、実績あるツールは 1.5 秒間隔のポーリング。ポーリング推奨 |
| 3 | **タスクバーのマイクアイコンを UIA で読む** | アイコンの名前／ツールチップ（ミュート中か） | 不明（未検証） | 通話中だけ出る。通知領域の UI は公式の「アイコン一覧」API が無い（出典 7）。隠れていると UIA から見えない。Windows 11 の更新で構造が変わりやすい。言語依存 | UIA イベントは理論上可能だが当てにならない。ポーリング |
| 4 | Core Audio でマイクの**デバイス**ミュートを監視（`IAudioEndpointVolume` の通知） | デバイスのミュート状態 | 低（目的に合わない可能性大） | 通話ミュートはデバイスの状態を変えない、という説明がある（Mumble PR の作者）一方、レビュアーは「Windows 全体のマイクも消えるように見える」とも書いていて食い違う。実機で要実験 | 通知あり（コールバック） |
| 5 | Core Audio の**音声セッション**（Teams のキャプチャセッション）の状態を見る | セッションの有無／アクティブか | 低〜中（未検証） | ミュート中でもセッションが残る可能性が高い。「通話中か」の判定には使えるが、ミュート判定には不向きかも | セッション通知あり |
| 6 | Teams の旧サードパーティ API（localhost の WebSocket 等） | ミュート状態ほか | 不可 | 2026-06-30 廃止（出典 1〜3） | - |
| 7 | 自分でトグルの状態を数える（デバイス側で反転して記憶） | 推定値 | 低 | Teams 側で別の方法（画面クリック、別ショートカット）で変えるとズレる。ボード再接続でも初期値不明 | - |

### 補足

- **候補 2・3 は「画面の表示を読む」方法**で、公式に保証された手段ではありません。ただし Windhawk の MuteAlert が、Teams・Slack・Zoom などのボタン名（"mute" / "unmute"）を UIA で拾って状態を判断している実装があり、この方式自体は成立します（出典 5。ソース全体ではなく、一部は要約を読んだだけ）。
- MuteAlert の記述では、ボタンが「Mute」なら今は**ミュート解除中**、「Unmute」なら今は**ミュート中**と判断しています。LED もこの向きで使うのが自然です。
- 同じ資料に「UI Automation の走査は 1.5 秒周期」「ブラウザは非アクティブタブのコントロールが見えない」という制約が出ています。Teams デスクトップ版が前提なら問題は小さいはずです。
- 候補 4 は、Windows の「通話ミュート」とデバイスのミュートは別物、という前提で見ています。**実機で Win+Alt+K を押しながら `IAudioEndpointVolume` の GetMute を見れば 5 分で白黒がつきます。**

## 通知かポーリングか

- **ポーリングを前提にするのが現実的です。** UIA にはプロパティ変更・構造変更のイベント購読があります（出典 6）が、「実際には変わっていないのにイベントが来ることがある」「確認してから動くべき」と書かれていて、Teams（WebView2）やタスクバーでどこまで届くかは未検証です。
- 0.5〜1 秒間隔で状態を読み、**変化があったときだけ LED の出力レポート（`[0x00, 0 or 1]`）を送る**形なら、CPU 負荷は小さく、遅延も LED 用途なら十分です。
- Core Audio（候補 4・5）はコールバックで通知が来ます。

## 常駐プログラムの言語

| 案 | 長所 | 短所 |
|---|---|---|
| **Python（uv）** | 慣れている。`uiautomation` や `pywinauto` で UIA ツリーを手早く調べられる。`hidapi` は `tools/led_test.py` で実績あり | 利用する PC に Python/uv を入れられるとは限らない。常駐・配布が面倒 |
| **C#（.NET）** | Windows の UIA（COM / `System.Windows.Automation`）と WinRT が素直。**GitHub Actions で単一 exe（自己完結）にして落とすだけ**にでき、Rust 環境が不要という今の方針と合う。タスクトレイ常駐も書きやすい | 言語を 1 つ増やす |
| Rust | ファームと同じ言語 | UIA/COM の記述が重く、今回の調査段階には不向き |

**提案:** 調査フェーズは Python で UIA ツリーのダンプと状態読み取りを試す。使える方式が決まったら、本番は C# の単一 exe に書き直し、HID は VID `0x1209` / PID `0x0001` の usage page `0xFF00` へ書く。
導入先の PC によっては、ソフトを入れる制約（実行ファイルの許可、常駐の可否）があり得ます。

## 実機での確認手順（次の一歩）

実装の前に、次の 3 つを 15〜30 分で確認すると、方式が決められます。

1. **UIA ツリーの確認（候補 2・3）**: 「Accessibility Insights for Windows」（無料）か、Windows SDK の `inspect.exe` を使い、Teams の会議中に、ミュート／解除の両方で次を記録する。
   - Teams ウィンドウ内のマイクのボタン（名前、ToggleState の有無、IsOffscreen）
   - タスクバー／通知領域のマイクアイコン（名前、ツールチップ、見える条件）
   - Teams を最小化／背面にしたとき、それらがまだ取れるか
   - 表示言語（日本語かどうか）でボタン名がどうなるか
2. **デバイスのミュート（候補 4）**: Win+Alt+K を押して、サウンド設定のマイクの「ミュート」状態や `GetMute` が変わるか。
3. **Teams の音声セッション（候補 5）**: ミュート中／解除中で、Teams のキャプチャセッションの状態が変わるか。

## 未確認・限界

- Microsoft Learn の `VoipCallCoordinator` 等の公式ページは今回開けておらず、API 名は Mumble の PR の説明に基づく（`MuteStateChanged` などの細部は未確認）。
- 外部プロセスが他アプリの通話ミュート状態を読めるか、は「見つからなかった」までで、「不可能」と確認したわけではありません。
- 個人用 Teams は Windows 通話ミュートに非対応（実機確認済み）なので、そのような Teams では候補 2 だけが使える可能性があります。
- MuteAlert のソースは約 5000 行のうち、全文を読めたのは一部です（残りは要約）。

## 出典

1. Microsoft Message Center MC1266901 — Teams: Retirement of legacy third-party meeting and call control APIs（2026-06-30 廃止）
   https://mc.merill.net/message/MC1266901 ／ https://learn.microsoft.com/en-us/answers/questions/5866166/retirement-of-legacy-third-party-meeting-and-call
2. Windows Forum — Teams と Stream Deck の連携が API 廃止で終了
   https://windowsforum.com/windows-news.4/teams-stream-deck-controls-end-after-june-30-api-retirement.442758/
3. Neowin — Microsoft kills off Teams integration plugin
   https://www.neowin.net/news/microsoft-kills-off-teams-integration-plugin-without-proper-notice-leaving-users-furious/
4. Mumble PR #7136 — Universal Mute ボタン対応（WinRT の VoIP API を使う実装例）
   https://github.com/mumble-voip/mumble/pull/7136
5. MuteAlert（Windhawk mod）— タスクバーの通話ミュート操作を UIA と Core Audio で実現
   https://github.com/MuteAlert/windhawk
6. UI Automation Events Overview（Microsoft Learn）
   https://learn.microsoft.com/en-ie/Windows/Win32/winauto/uiauto-eventsoverview
7. Raymond Chen, The Old New Thing, 2025-09-29（通知領域アイコンに公式のオブジェクトモデルは無い）
   https://devblogs.microsoft.com/oldnewthing/20250929-00/
8. IAudioEndpointVolume::RegisterControlChangeNotify（Microsoft Learn）
   https://learn.microsoft.com/en-us/windows/win32/api/endpointvolume/nf-endpointvolume-iaudioendpointvolume-registercontrolchangenotify
9. PowerToys Video Conference Mute（Microsoft Learn。「グローバルなマイクミュート API を使う」との記述だが仕組みの詳細は不明）
   https://learn.microsoft.com/windows/powertoys/video-conference-mute
