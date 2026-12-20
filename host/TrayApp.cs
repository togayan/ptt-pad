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
    private readonly ConcurrentQueue<int> _keys = new();
    private readonly AutoResetEvent _wake = new(false);

    private void Loop()
    {
        var reader = new MuteReader(_cfg);
        var voice = _panelWatcher != null ? new VoiceReader(_cfg, _panelWatcher) : null;
        using var hid = new HidLed(_cfg.VendorId, _cfg.ProductId);
        hid.KeyDown += k => { _keys.Enqueue(k); _wake.Set(); };

        bool? confirmed = null;      // Teams: 確定した状態（null = 通話外）
        bool? candidate = null;      // 変化の候補（2 回連続で同じなら確定）
        var candidateCount = 0;
        var initialized = false;     // 最初の状態が確定したか
        var sentOk = false;          // LED を送れたか
        byte[] lastLeds = new byte[4];
        long lastSentTick = 0;       // 最後に送った時刻 (Environment.TickCount64)
        var wasConnected = false;

        // 音声入力
        var vs = new VoiceState(false, null, "");
        long lastOpenTick = 0;       // パネルが開いているのを最後に見た時刻（一瞬の非表示でランプを消さないため）
        bool? expectListening = null; // キーを押した直後の期待（実際の状態が追いつくまで、ランプはこちらに従う）
        long expectUntil = 0;
        long stoppedSince = 0;
        var autoClosed = false;
        long lastVoiceAction = 0;
        string lastVoiceLog = "";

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
                if (connected && !wasConnected) sentOk = false; // つなぎ直したら現在の状態を再送
                wasConnected = connected;
                var now = Environment.TickCount64;

                // ---- 音声入力の状態 ----
                if (voice != null)
                {
                    var r = voice.Read();
                    if (r.PanelOpen) { lastOpenTick = now; vs = r; }
                    else if (now - lastOpenTick < 1000 && expectListening != false) { /* 一瞬の非表示かもしれないので、直前の状態を保つ */ }
                    else vs = r;
                    var desc = $"パネル={(vs.PanelOpen ? "開" : "閉")} 聞き取り={(vs.Listening == null ? "不明" : vs.Listening == true ? "中" : "止まっている")} {vs.Detail}";
                    if (desc != lastVoiceLog) { Log.Info("音声入力: " + desc); lastVoiceLog = desc; }

                    // 期待に実際が追いついたら期待を外す
                    if (expectListening != null && vs.EffectiveListening == expectListening) expectListening = null;
                    if (expectListening != null && now > expectUntil) expectListening = null;

                    // 止まったまま開いている状態が続いたら自動で閉じる
                    if (vs.StoppedOpen)
                    {
                        if (stoppedSince == 0) { stoppedSince = now; autoClosed = false; }
                        else if (_cfg.VoiceAutoCloseSeconds > 0 && !autoClosed && now - stoppedSince >= _cfg.VoiceAutoCloseSeconds * 1000L)
                        {
                            Log.Info("音声入力が止まったまま開いているので、閉じます");
                            KeySender.Esc();
                            autoClosed = true;
                            expectListening = false; expectUntil = now + 2000;
                        }
                    }
                    else { stoppedSince = 0; autoClosed = false; }
                }

                // ---- キー ----
                while (_keys.TryDequeue(out var key))
                {
                    if (voice != null && key == _cfg.VoiceKey)
                    {
                        if (now - lastVoiceAction < 400) continue;
                        lastVoiceAction = now;
                        var listeningNow = expectListening ?? vs.EffectiveListening;
                        if (listeningNow)
                        {
                            Log.Info("キー: 音声入力を閉じる (Esc)");
                            KeySender.Esc();
                            expectListening = false; expectUntil = now + 2000;
                            vs = new VoiceState(false, null, "閉じる操作を送った");
                            lastOpenTick = 0;
                        }
                        else
                        {
                            // Teams が話せる状態なら、先にミュートする（同時に 2 つへ話しかけない）
                            if (confirmed == false)
                            {
                                Log.Info("キー: 音声入力の前に Teams をミュート (Win+Alt+K)");
                                KeySender.WinAltK();
                                Thread.Sleep(300);
                            }
                            Log.Info(vs.PanelOpen ? "キー: 音声入力を再開 (Win+H)" : "キー: 音声入力を開く (Win+H)");
                            KeySender.WinH();
                            expectListening = true; expectUntil = now + 2000;
                        }
                    }
                    else if (key == _cfg.TeamsKey)
                    {
                        // Teams を話せる状態にする（今はミュート中）とき、音声入力のパネルが開いていれば先に閉じる
                        if (voice != null && confirmed == true && (vs.PanelOpen || expectListening == true))
                        {
                            Log.Info("キー: Teams の前に音声入力を閉じる (Esc)");
                            KeySender.Esc();
                            expectListening = false; expectUntil = now + 2000;
                            vs = new VoiceState(false, null, "閉じる操作を送った");
                            lastOpenTick = 0;
                            Thread.Sleep(250);
                        }
                        Log.Info("キー: Teams のミュート切り替え (Win+Alt+K)");
                        KeySender.WinAltK();
                    }
                    sentOk = false;
                }

                // ---- LED ----
                var leds = new byte[4];
                // Teams: 話せる（ミュート解除中）の間だけ点灯。通話外とミュート中は消灯
                if (initialized) leds[_cfg.TeamsKey - 1] = confirmed == false ? HidLed.LedOn : HidLed.LedOff;
                if (voice != null)
                {
                    byte v;
                    if (expectListening != null) v = expectListening == true ? HidLed.LedOn : HidLed.LedOff;
                    else if (vs.EffectiveListening) v = HidLed.LedOn;
                    else if (vs.StoppedOpen) v = HidLed.LedSlowBlink;
                    else v = HidLed.LedOff;
                    leds[_cfg.VoiceKey - 1] = v;
                }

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
