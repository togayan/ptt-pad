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
        menu.Items.Add("設定…", null, (_, _) => ShowSettings());
        menu.Items.Add("動作確認…", null, (_, _) => ShowCheck());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("診断を保存: ミュート中", null, (_, _) => RunDiagnose("muted"));
        menu.Items.Add("診断を保存: 解除中", null, (_, _) => RunDiagnose("unmuted"));
        menu.Items.Add("診断を保存: 通話外", null, (_, _) => RunDiagnose("nocall"));
        menu.Items.Add("ログ・診断のフォルダを開く", null, (_, _) => OpenFolder());
        _fwItem = new ToolStripMenuItem("⚠ ファームが古いです — 更新…", null, (_, _) => FirmwareUpdate.Run(this, null)) { Visible = false };
        menu.Items.Insert(1, _fwItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("終了", null, (_, _) => ExitThread());

        _tray = new NotifyIcon
        {
            Icon = _iconOff,
            Text = "ptt-pad",
            ContextMenuStrip = menu,
            Visible = true,
        };

        _tray.DoubleClick += (_, _) => ShowSettings();
        _panelWatcher = new VoiceTypingWin32.PanelWatcher(_cfg.VoiceHostProcess, _cfg.VoiceWindowClass);

        _worker = new Thread(Loop) { IsBackground = true, Name = "ptt-pad-poll" };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    // 音声入力の小窓の開閉を追う（イベントのフックは、メッセージループのある UI スレッドで作る）
    private readonly VoiceTypingWin32.PanelWatcher? _panelWatcher;
    /// <summary>設定画面・トレイ・診断コピーが見る、今の状態。</summary>
    internal sealed record PadStatus(byte[] Leds, bool Presentation, bool? TeamsMuted, bool Connected, bool SlideRunning, string Voice, string Teams);

    private volatile PadStatus _status = new(new byte[4], false, null, false, false, "", "");
    private SettingsForm? _settings;

    // --- ファームのバージョン確認（同梱のファームと比べる）---
    private readonly ToolStripMenuItem _fwItem;
    private readonly FirmwareBundle? _bundle = FirmwareBundle.Load();
    private volatile FwStatus _fw = new(FwKind.Unknown, null, null);
    private int _fwChecking;
    private bool _fwNotified;
    internal FirmwareBundle? Bundle => _bundle;
    internal FwStatus Fw => _fw;

    /// <summary>パッドのファームの版を、バックグラウンドで確認し直す。古ければ、トレイのメニューと吹き出しで知らせる。</summary>
    internal void RefreshFirmware(int attempts = 3)
    {
        if (Interlocked.Exchange(ref _fwChecking, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var st = FirmwareUpdate.Check(_cfg, _bundle, attempts);
                _fw = st;
                Log.Info("ファーム: " + st.Text);
                if (st.NeedsUpdate && !_fwNotified)
                {
                    _fwNotified = true;
                    _ui.Post(_ => _tray.ShowBalloonTip(5000, "ptt-pad", "ファームが古いです。トレイのメニューから更新できます。", ToolTipIcon.Warning), null);
                }
            }
            catch (Exception ex)
            {
                Log.Error("ファームの確認に失敗", ex);
            }
            finally
            {
                Volatile.Write(ref _fwChecking, 0);
            }
        });
    }
    private CheckForm? _check;

    internal PadStatus Status => _status;
    internal Config Config => _cfg;

    /// <summary>キーの押下・解放を、パッドから来たものとして処理させる（設定画面のシミュレーション用）。</summary>
    internal void InjectKey(int key, bool down)
    {
        if (key < 1 || key > 4) return;
        _keys.Enqueue((key, down));
        _wake.Set();
    }

    private void ShowCheck()
    {
        if (_check is { IsDisposed: false })
        {
            _check.Activate();
            return;
        }
        _check = new CheckForm(this);
        _check.Show();
    }

    private void ShowSettings()
    {
        if (_settings is { IsDisposed: false })
        {
            _settings.Activate();
            return;
        }
        _settings = new SettingsForm(this);
        _settings.Show();
    }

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

        // 設定画面のシミュレーション（KeySender.DryRun）の間の、仮の状態
        bool? simTeams = null;       // Teams: 仮のミュート状態
        var simLaser = false;
        var simPen = false;
        var wasDry = false;
        var prevRunning = false;     // スライドショーが動いていたか（開始・終了の「変化」を見るため）
        var wasConnectedLog = false;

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
        bool? EffMuted() => KeySender.DryRun ? (simTeams ?? confirmed ?? true) : (teamsExpectMuted ?? confirmed);

        // シミュレーション中は、期待を時間で外さない（実際の状態が追いつかないため）
        long Until(long now, long ms) => KeySender.DryRun ? long.MaxValue : now + ms;

        void SetTeams(bool muted, long now)
        {
            KeySender.WinAltK();
            if (KeySender.DryRun) simTeams = muted;
            teamsExpectMuted = muted;
            teamsExpectUntil = Until(now, 2500);
        }

        bool VoicePanelUp() => voice != null && (vs.PanelOpen || expectListening == true);

        void CloseVoice(long now)
        {
            KeySender.Esc();
            expectListening = false; expectUntil = Until(now, 2000);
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
            expectListening = true; expectUntil = Until(now, 2000);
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
                    RefreshFirmware();
                    Array.Clear(held);
                    pttHolding = false;
                }
                wasConnected = connected;
                if (connected != wasConnectedLog)
                {
                    Log.Info(connected ? "パッドにつながりました" : "パッドが見つかりません（挿すと自動でつながります）");
                    wasConnectedLog = connected;
                }
                var now = Environment.TickCount64;

                // シミュレーションを始めた／終えたとき、仮の状態を捨てる
                if (KeySender.DryRun != wasDry)
                {
                    wasDry = KeySender.DryRun;
                    simTeams = null; simLaser = false; simPen = false;
                    teamsExpectMuted = null; expectListening = null;
                    pttHolding = false; locked = false;
                    Log.Info(wasDry ? "シミュレーション: 開始（キーは送りません）" : "シミュレーション: 終了");
                }

                // 期待に実際が追いついたら期待を外す
                if (teamsExpectMuted != null && ((!KeySender.DryRun && confirmed == teamsExpectMuted) || now > teamsExpectUntil)) teamsExpectMuted = null;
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

                    if (expectListening != null && !KeySender.DryRun && vs.EffectiveListening == expectListening) expectListening = null;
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
                if (KeySender.DryRun) slide = new SlideShowState(true, simLaser, !simLaser && simPen);
                else slide = pres.Poll();
                // スライドショーの「開始」で発表モード、「終了」で通常モード（状態ではなく変化に追従する。キー1の手動切替が次の変化まで優先）
                if (!KeySender.DryRun)
                {
                    if (slide.Running && !prevRunning) { presentation = true; Log.Info("スライドショー開始: 発表モードにします"); }
                    else if (!slide.Running && prevRunning) { presentation = false; Log.Info("スライドショー終了: 通常モードに戻します"); }
                    prevRunning = slide.Running;
                }
                else prevRunning = false;

                // ---- キー ----
                while (_keys.TryDequeue(out var ev))
                {
                    var (key, down) = ev;
                    now = Environment.TickCount64;
                    held[key] = down;
                    var role = _cfg.RoleOf(key, presentation);
                    var teamsKey = _cfg.KeyOf("teams", presentation);
                    if (role == "teams")
                    {
                        if (down) TeamsKeyDown(now); else TeamsKeyUp(now);
                    }
                    else if (!down)
                    {
                        // 離したときは、Teams 以外は何もしない
                    }
                    else if (role == "mode")
                    {
                        presentation = !presentation;
                        Log.Info(presentation ? "モード: 発表（手動）" : "モード: 通常（手動）");
                    }
                    else if (key == _cfg.LockKeyIn(presentation) && teamsKey != 0 && held[teamsKey] && pttHolding && !locked)
                    {
                        // Teams のキーを押したまま、隣の固定キーを押した: 固定（離しても話せたまま）
                        locked = true;
                        Log.Info("キー: Teams を固定（離しても話せたまま）");
                    }
                    else if (role == "voice")
                    {
                        VoiceKeyPressed(now);
                    }
                    else if (role == "laser")
                    {
                        if (KeySender.DryRun) { simLaser = !simLaser; if (simLaser) simPen = false; Log.Info("（模擬）レーザーポインター"); }
                        else pres.ToggleLaser();
                    }
                    else if (role == "pen")
                    {
                        if (KeySender.DryRun) { simPen = !simPen; if (simPen) simLaser = false; Log.Info("（模擬）ペン"); }
                        else pres.TogglePen();
                    }
                    sentOk = false;
                }

                // ---- LED ----
                var leds = new byte[4];
                for (var k = 1; k <= 4; k++)
                {
                    switch (_cfg.RoleOf(k, presentation))
                    {
                        case "mode":
                            leds[k - 1] = presentation ? HidLed.LedOn : HidLed.LedOff;
                            break;
                        case "teams":
                            // キーを押して話している間は点灯、キーを押さずに話せている（画面で解除・固定）間は点滅（開きっぱなしの警告）
                            if (initialized && EffMuted() == false) leds[k - 1] = held[k] ? HidLed.LedOn : HidLed.LedSlowBlink;
                            break;
                        case "voice":
                            if (expectListening != null) leds[k - 1] = expectListening == true ? HidLed.LedOn : HidLed.LedOff;
                            else if (vs.EffectiveListening) leds[k - 1] = HidLed.LedOn;
                            else if (vs.StoppedOpen) leds[k - 1] = HidLed.LedSlowBlink;
                            break;
                        case "laser":
                            if (slide.Laser) leds[k - 1] = HidLed.LedOn;
                            break;
                        case "pen":
                            if (slide.Pen) leds[k - 1] = HidLed.LedOn;
                            break;
                    }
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

                var teamsText = Diagnostics.Describe(EffMuted());
                var voiceText = vs.PanelOpen ? (vs.Listening == false ? "開いている（止まっている）" : "聞き取り中") : "閉じている";
                var st = new PadStatus((byte[])leds.Clone(), presentation, EffMuted(), connected, slide.Running, voiceText, teamsText);
                _status = st;
                Post(st);
            }
            catch (Exception ex)
            {
                Log.Error("ポーリング中のエラー", ex);
            }
        }

        try { hid.Send(new byte[4]); } catch { /* 終了時は消灯を試みるだけ */ }
    }

    private readonly System.Collections.Generic.Dictionary<string, Icon> _icons = new();

    private void Post(PadStatus st)
    {
        var line = !st.Connected ? "ptt-pad が見つかりません" : st.Teams;
        var text = $"{(st.Presentation ? "発表モード" : "通常モード")} / {line}";
        var needsFw = st.Connected && _fw.NeedsUpdate;
        _ui.Post(_ =>
        {
            _statusItem.Text = text;
            _fwItem.Visible = needsFw;
            _tray.Text = Truncate((needsFw ? "ptt-pad ⚠ファーム古い: " : "ptt-pad: ") + text, 63);
            _tray.Icon = StatusIcon(st);
        }, null);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    /// <summary>
    /// トレイのアイコン。色に頼らず、形と位置で分かるようにする（ON AIR 式: 話せる状態が一番目立つ）。
    /// Teams: 話せる = 黒い四角に白いマイク（塗りつぶし）／ミュート中 = 斜線の入ったマイクの輪郭／通話外 = 丸の輪郭だけ。
    /// 右上の黒い丸 = 音声入力が聞き取り中、右下の三角 ▶ = 発表モード、左下の × = パッドが見つからない。
    /// 明るい・暗いどちらのタスクバーでも見えるよう、黒の線に白い縁を付ける。
    /// </summary>
    private Icon StatusIcon(PadStatus st)
    {
        var listening = st.Voice == "聞き取り中";
        var key = $"{(st.TeamsMuted == null ? 'n' : st.TeamsMuted == true ? 'm' : 'u')}{(st.Presentation ? 'P' : '-')}{(listening ? 'V' : '-')}{(st.Connected ? 'C' : 'x')}";
        if (_icons.TryGetValue(key, out var cached)) return cached;

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

            // 黒の線に白い縁を付けて描く
            void Stroke(Action<Pen> draw, float width)
            {
                using var halo = new Pen(Color.White, width + 3) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round, LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
                using var ink = new Pen(Color.Black, width) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round, LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
                draw(halo);
                draw(ink);
            }

            void MicOutline()
            {
                Stroke(p => g.DrawArc(p, 8, 9, 16, 14, 0, 180), 2.5f);                  // 受け口
                Stroke(p => g.DrawLine(p, 16, 23, 16, 27), 2.5f);                       // 柱
                Stroke(p => g.DrawLine(p, 11, 27, 21, 27), 2.5f);                       // 台
                using var cap = RoundedRect(11, 3, 10, 16, 5);
                Stroke(p => g.DrawPath(p, cap), 2.5f);                                  // 本体
            }

            if (st.TeamsMuted == false)
            {
                // 話せる: 黒い四角に白いマイク（塗りつぶし）。一番目立つ
                using var block = RoundedRect(1, 1, 30, 30, 6);
                g.FillPath(Brushes.Black, block);
                using var edge = new Pen(Color.White, 1.5f);
                g.DrawPath(edge, block);
                using var white = new Pen(Color.White, 2.5f) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
                using var cap = RoundedRect(12, 5, 8, 14, 4);
                g.FillPath(Brushes.White, cap);
                g.DrawArc(white, 8, 9, 16, 13, 0, 180);
                g.DrawLine(white, 16, 22, 16, 26);
                g.DrawLine(white, 12, 26, 20, 26);
            }
            else if (st.TeamsMuted == true)
            {
                // ミュート中: 斜線の入ったマイクの輪郭
                MicOutline();
                Stroke(p => g.DrawLine(p, 26, 4, 6, 28), 3f);
            }
            else
            {
                // 通話外: 丸の輪郭だけ
                Stroke(p => g.DrawEllipse(p, 6, 6, 20, 20), 3f);
            }

            if (st.Presentation)
            {
                // 右下の三角 ▶（発表モード）
                var tri = new[] { new PointF(20, 18), new PointF(31, 24.5f), new PointF(20, 31) };
                using var halo = new Pen(Color.White, 3f) { LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
                g.DrawPolygon(halo, tri);
                g.FillPolygon(Brushes.Black, tri);
            }
            if (listening)
            {
                // 右上の丸（音声入力が聞き取り中）
                using var halo = new Pen(Color.White, 2.5f);
                g.DrawEllipse(halo, 21.5f, 0.5f, 9, 9);
                g.FillEllipse(Brushes.Black, 22, 1, 8, 8);
            }
            if (!st.Connected)
            {
                // 左下の ×（パッドが見つからない）
                Stroke(p => g.DrawLine(p, 2, 20, 11, 29), 2.5f);
                Stroke(p => g.DrawLine(p, 11, 20, 2, 29), 2.5f);
            }
        }
        var h = bmp.GetHicon();
        Icon icon;
        using (var tmp = Icon.FromHandle(h)) icon = (Icon)tmp.Clone();
        DestroyIcon(h);
        _icons[key] = icon;
        return icon;
    }

    private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        var d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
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

    internal static void OpenFolder()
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
