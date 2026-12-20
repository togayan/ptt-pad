using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace PttPad;

/// <summary>タスクトレイ常駐。Teams のミュート状態と Windows の音声入力の状態を読んで LED に送り、キーが押されたらショートカットを送る。</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly Config _cfg;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _statusItem;
    private readonly Thread _worker;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly SynchronizationContext _ui;
    private readonly Icon _iconOff = MakeIcon(Color.Gray);
    private readonly Icon _iconUnmuted = MakeIcon(Color.SeaGreen);
    private readonly Icon _iconMuted = MakeIcon(Color.Crimson);

    public TrayApp(Config cfg)
    {
        _cfg = cfg;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();

        _statusItem = new ToolStripMenuItem("起動中…") { Enabled = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("診断を保存: ミュート中", null, (_, _) => RunDiagnose("muted"));
        menu.Items.Add("診断を保存: 解除中", null, (_, _) => RunDiagnose("unmuted"));
        menu.Items.Add("診断を保存: 通話外", null, (_, _) => RunDiagnose("nocall"));
        menu.Items.Add("ログ・診断のフォルダを開く", null, (_, _) => OpenFolder());
        menu.Items.Add("ファーム書き込みモードにする（BOOTSEL）", null, (_, _) => RunBootsel(_cfg, confirm: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("終了", null, (_, _) => ExitThread());

        _tray = new NotifyIcon
        {
            Icon = _iconOff,
            Text = "ptt-pad",
            ContextMenuStrip = menu,
            Visible = true,
        };

        if (_cfg.VoiceKey != 0) _panelWatcher = new VoiceTypingWin32.PanelWatcher(_cfg.VoiceHostProcess, _cfg.VoiceWindowClass);

        _worker = new Thread(Loop) { IsBackground = true, Name = "ptt-pad-poll" };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    // 音声入力の小窓の開閉を追う（イベントのフックは、メッセージループのある UI スレッドで作る）
    private readonly VoiceTypingWin32.PanelWatcher? _panelWatcher;
    private readonly ConcurrentQueue<(int Key, bool Down)> _keys = new();
    private readonly AutoResetEvent _wake = new(false);

    private void Loop()
    {
        var reader = new MuteReader(_cfg);
        var voice = _panelWatcher != null ? new VoiceReader(_cfg, _panelWatcher) : null;
        var pres = new Presentation();
        using var hid = new HidLed(_cfg.VendorId, _cfg.ProductId);
        hid.KeyChanged += (k, down) => { _keys.Enqueue((k, down)); _wake.Set(); };

        bool? confirmed = null;      // Teams: 確定した状態（true = ミュート中, false = 話せる, null = 通話外）
        bool? candidate = null;      // 変化の候補（2 回連続で同じなら確定）
        var candidateCount = 0;
        var initialized = false;     // 最初の状態が確定したか
        var sentOk = false;          // LED を送れたか
        byte[] lastLeds = new byte[4];
        long lastSentTick = 0;       // 最後に送った時刻 (Environment.TickCount64)
        var wasConnected = false;

        // キー・モード
        var presentation = false;    // 発表モードか
        var held = new bool[5];      // いま押されているキー（1〜4）
        var pttHolding = false;      // Teams: キーを押している間だけ話せる状態（PTT）の最中
        var locked = false;          // Teams: 固定（キーを離しても話せたまま）
        bool? teamsExpectMuted = null; // Teams: キーで切り替えた直後の期待（UIA の読み取りが追いつくまで）
        long teamsExpectUntil = 0;
        var slide = default(SlideShowState);

        // 音声入力
        var vs = new VoiceState(false, null, "");
        long lastOpenTick = 0;       // パネルが開いているのを最後に見た時刻
        bool? expectListening = null; // キーを押した直後の期待（実際の状態が追いつくまで、ランプはこちらに従う）
        long expectUntil = 0;
        long stoppedSince = 0;
        var autoClosed = false;
        long lastVoiceAction = 0;
        string lastVoiceLog = "";

        // Teams の状態: キーで切り替えた直後は期待値を優先する
        bool? EffMuted() => teamsExpectMuted ?? confirmed;

        void SetTeams(bool muted, long now)
        {
            KeySender.WinAltK();
            teamsExpectMuted = muted;
            teamsExpectUntil = now + 2500;
        }

        bool VoicePanelUp() => voice != null && (vs.PanelOpen || expectListening == true);

        void CloseVoice(long now)
        {
            KeySender.Esc();
            expectListening = false; expectUntil = now + 2000;
            vs = new VoiceState(false, null, "閉じる操作を送った");
            lastOpenTick = 0;
        }

        void VoiceKeyPressed(long now)
        {
            if (voice == null) return;
            if (now - lastVoiceAction < 400) return;
            lastVoiceAction = now;
            var listeningNow = expectListening ?? vs.EffectiveListening;
            if (listeningNow)
            {
                Log.Info("キー: 音声入力を閉じる (Esc)");
                CloseVoice(now);
                return;
            }
            // Teams が話せる状態なら、先にミュートする（同時に 2 つへ話しかけない）
            if (EffMuted() == false)
            {
                Log.Info("キー: 音声入力の前に Teams をミュート (Win+Alt+K)");
                SetTeams(true, now);
                pttHolding = false; locked = false;
                Thread.Sleep(300);
            }
            Log.Info(vs.PanelOpen ? "キー: 音声入力を再開 (Win+H)" : "キー: 音声入力を開く (Win+H)");
            KeySender.WinH();
            expectListening = true; expectUntil = now + 2000;
        }

        void TeamsKeyDown(long now)
        {
            var eff = EffMuted();
            if (eff == true)
            {
                // ミュート中: 押している間だけ話せる（PTT）。音声入力が開いていれば先に閉じる
                if (VoicePanelUp())
                {
                    Log.Info("キー: Teams の前に音声入力を閉じる (Esc)");
                    CloseVoice(now);
                    Thread.Sleep(250);
                }
                Log.Info("キー: Teams を話せる状態にする（押している間）(Win+Alt+K)");
                SetTeams(false, now);
                pttHolding = true; locked = false;
            }
            else if (eff == false)
            {
                // 話せる状態（固定・画面での解除を含む）: ミュートにする。離しても何もしない
                Log.Info("キー: Teams をミュート (Win+Alt+K)");
                SetTeams(true, now);
                pttHolding = false; locked = false;
            }
            else
            {
                Log.Info("キー: Teams は通話外なので何もしません");
            }
        }

        void TeamsKeyUp(long now)
        {
            if (!pttHolding) return;
            pttHolding = false;
            if (locked) { Log.Info("キー: Teams は固定のまま（話せる状態を保つ）"); return; }
            if (EffMuted() == false)
            {
                Log.Info("キー: 離したので Teams をミュートに戻す (Win+Alt+K)");
                SetTeams(true, now);
            }
        }

        var handles = new WaitHandle[] { _stop.WaitHandle, _wake };
        while (WaitHandle.WaitAny(handles, _cfg.PollIntervalMs) != 0)
        {
            try
            {
                var raw = reader.Read();
                if (raw == candidate) candidateCount++;
                else { candidate = raw; candidateCount = 1; }

                if (candidateCount >= 2 && (!initialized || candidate != confirmed))
                {
                    confirmed = candidate;
                    initialized = true;
                    sentOk = false;
                    Log.Info($"状態: {Diagnostics.Describe(confirmed)}");
                }

                var connected = hid.EnsureOpen();
                if (connected && !wasConnected)
                {
                    sentOk = false; // つなぎ直したら現在の状態を再送
                    Array.Clear(held);
                    pttHolding = false;
                }
                wasConnected = connected;
                var now = Environment.TickCount64;

                // 期待に実際が追いついたら期待を外す
                if (teamsExpectMuted != null && (confirmed == teamsExpectMuted || now > teamsExpectUntil)) teamsExpectMuted = null;
                // 画面側で話せなくなった（ミュート／通話外）ら、PTT・固定を終える
                if (EffMuted() != false) { pttHolding = false; locked = false; }

                // ---- 音声入力の状態 ----
                if (voice != null)
                {
                    var r = voice.Read();
                    if (r.PanelOpen) { lastOpenTick = now; vs = r; }
                    else if (now - lastOpenTick < 1000 && expectListening != false) { /* 一瞬の非表示かもしれないので、直前の状態を保つ */ }
                    else vs = r;
                    var desc = $"パネル={(vs.PanelOpen ? "開" : "閉")} 聞き取り={(vs.Listening == null ? "不明" : vs.Listening == true ? "中" : "止まっている")} {vs.Detail}";
                    if (desc != lastVoiceLog) { Log.Info("音声入力: " + desc); lastVoiceLog = desc; }

                    if (expectListening != null && vs.EffectiveListening == expectListening) expectListening = null;
                    if (expectListening != null && now > expectUntil) expectListening = null;

                    // 止まったまま開いている状態が続いたら自動で閉じる
                    if (vs.StoppedOpen)
                    {
                        if (stoppedSince == 0) { stoppedSince = now; autoClosed = false; }
                        else if (_cfg.VoiceAutoCloseSeconds > 0 && !autoClosed && now - stoppedSince >= _cfg.VoiceAutoCloseSeconds * 1000L)
                        {
                            Log.Info("音声入力が止まったまま開いているので、閉じます");
                            CloseVoice(now);
                            autoClosed = true;
                        }
                    }
                    else { stoppedSince = 0; autoClosed = false; }
                }

                // ---- 発表モード: PowerPoint のスライドショーの状態 ----
                if (presentation) slide = pres.Poll();
                else slide = default;

                // ---- キー ----
                while (_keys.TryDequeue(out var ev))
                {
                    var (key, down) = ev;
                    now = Environment.TickCount64;
                    held[key] = down;
                    if (key == _cfg.TeamsKey)
                    {
                        if (down) TeamsKeyDown(now); else TeamsKeyUp(now);
                    }
                    else if (!down)
                    {
                        // 離したときは、Teams 以外は何もしない
                    }
                    else if (key == _cfg.ModeKey)
                    {
                        presentation = !presentation;
                        Log.Info(presentation ? "モード: 発表" : "モード: 通常");
                        slide = presentation ? pres.Poll() : default;
                    }
                    else if (key == _cfg.VoiceKey)
                    {
                        if (_cfg.TeamsKey != 0 && held[_cfg.TeamsKey] && pttHolding && !locked)
                        {
                            locked = true;
                            Log.Info("キー: Teams を固定（離しても話せたまま）");
                        }
                        else if (presentation)
                        {
                            if (pres.ToggleLaser()) slide = pres.Poll();
                        }
                        else VoiceKeyPressed(now);
                    }
                    else if (key == _cfg.PenKey && presentation)
                    {
                        if (pres.TogglePen()) slide = pres.Poll();
                    }
                    sentOk = false;
                }

                // ---- LED ----
                var leds = new byte[4];
                if (_cfg.ModeKey != 0) leds[_cfg.ModeKey - 1] = presentation ? HidLed.LedOn : HidLed.LedOff;
                if (_cfg.TeamsKey != 0 && initialized && EffMuted() == false)
                {
                    // キーを押して話している間は点灯、キーを押さずに話せている（画面で解除・固定）間は点滅（開きっぱなしの警告）
                    leds[_cfg.TeamsKey - 1] = held[_cfg.TeamsKey] ? HidLed.LedOn : HidLed.LedSlowBlink;
                }
                if (_cfg.VoiceKey != 0)
                {
                    byte v;
                    if (presentation) v = slide.Laser ? HidLed.LedOn : HidLed.LedOff;
                    else if (expectListening != null) v = expectListening == true ? HidLed.LedOn : HidLed.LedOff;
                    else if (vs.EffectiveListening) v = HidLed.LedOn;
                    else if (vs.StoppedOpen) v = HidLed.LedSlowBlink;
                    else v = HidLed.LedOff;
                    leds[_cfg.VoiceKey - 1] = v;
                }
                if (_cfg.PenKey != 0 && presentation && slide.Pen) leds[_cfg.PenKey - 1] = HidLed.LedOn;

                // 状態が変わったとき、再接続したとき、一定時間ごとに送る（ボード側が先に切り替えた LED の答え合わせ）
                if (connected && (!sentOk || !leds.AsSpan().SequenceEqual(lastLeds) ||
                    Environment.TickCount64 - lastSentTick >= _cfg.ResendIntervalMs))
                {
                    sentOk = hid.Send(leds);
                    lastLeds = leds;
                    lastSentTick = Environment.TickCount64;
                    if (!sentOk) wasConnected = false;
                }

                Post(confirmed, connected ? Diagnostics.Describe(confirmed) : "ptt-pad が見つかりません");
            }
            catch (Exception ex)
            {
                Log.Error("ポーリング中のエラー", ex);
            }
        }

        try { hid.Send(new byte[4]); } catch { /* 終了時は消灯を試みるだけ */ }
    }

    private void Post(bool? state, string text)
    {
        _ui.Post(_ =>
        {
            _statusItem.Text = text;
            _tray.Text = Truncate("ptt-pad: " + text, 63);
            _tray.Icon = state == true ? _iconMuted : state == false ? _iconUnmuted : _iconOff;
        }, null);
    }

    private void RunDiagnose(string label)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string msg;
            try
            {
                Diagnostics.Run(_cfg, label, raw: false);
                msg = "診断ファイルを書き出しました（フォルダを開くメニューから確認できます）";
            }
            catch (Exception ex)
            {
                Log.Error("診断に失敗", ex);
                msg = "診断に失敗しました: " + ex.GetType().Name;
            }
            _ui.Post(_ => _tray.ShowBalloonTip(3000, "ptt-pad", msg, ToolTipIcon.Info), null);
        });
    }

    /// <summary>ptt-pad を書き込みモード（USB ブートローダー、UF2 ドライブが出る状態）で再起動する。</summary>
    internal static int RunBootsel(Config cfg, bool confirm)
    {
        if (confirm)
        {
            var ans = MessageBox.Show(
                "ptt-pad を書き込みモード（USB ブートローダー）で再起動します。\nRPI-RP2 ドライブが出たら、UF2 をコピーしてください。\n（ptt-pad は、書き込みが終わるまでキーとして使えません）\n\n実行しますか？",
                "ptt-pad", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ans != DialogResult.Yes) return 1;
        }
        bool ok;
        using (var hid = new HidLed(cfg.VendorId, cfg.ProductId))
        {
            ok = hid.SendBootsel();
        }
        MessageBox.Show(
            ok ? "命令を送りました。数秒後に RPI-RP2 のドライブが出ます。\n出ないときは、ファームがこの命令に対応していません（BOOTSEL ボタンで入れてください）。"
               : "ptt-pad が見つからないか、送れませんでした。",
            "ptt-pad");
        return ok ? 0 : 1;
    }

    private static void OpenFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Log.Dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Log.Dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("フォルダを開けません", ex);
        }
    }

    protected override void ExitThreadCore()
    {
        _stop.Set();
        _worker.Join(2000);
        _panelWatcher?.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        base.ExitThreadCore();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max);

    private static Icon MakeIcon(Color color)
    {
        using var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var b = new SolidBrush(color);
            g.FillEllipse(b, 1, 1, 14, 14);
        }
        var h = bmp.GetHicon();
        using var tmp = Icon.FromHandle(h);
        return (Icon)tmp.Clone();
    }
}
