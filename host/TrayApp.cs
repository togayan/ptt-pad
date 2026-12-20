using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace PttPad;

/// <summary>タスクトレイ常駐。バックグラウンドで Teams のミュート状態を読み、変化があれば HID で LED に送る。</summary>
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

        _worker = new Thread(Loop) { IsBackground = true, Name = "ptt-pad-poll" };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    private void Loop()
    {
        var reader = new MuteReader(_cfg);
        using var hid = new HidLed(_cfg.VendorId, _cfg.ProductId);

        bool? confirmed = null;      // 確定した状態（null = 通話外）
        bool? candidate = null;      // 変化の候補（2 回連続で同じなら確定）
        var candidateCount = 0;
        var initialized = false;     // 最初の状態が確定したか
        var sentOk = false;          // confirmed を LED に送れたか
        long lastSentTick = 0;       // 最後に送った時刻 (Environment.TickCount64)
        var wasConnected = false;

        while (!_stop.Wait(_cfg.PollIntervalMs))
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

                // 状態が変わったとき、再接続したとき、一定時間ごとに送る（ボード側が先に切り替えた LED の答え合わせ）
                if (connected && initialized &&
                    (!sentOk || Environment.TickCount64 - lastSentTick >= _cfg.ResendIntervalMs))
                {
                    // 話せる（ミュート解除中）の間だけ点灯。通話外とミュート中は消灯
                    var code = confirmed == false ? HidLed.LedOn : HidLed.LedOff;
                    sentOk = hid.Send(_cfg.TeamsKey, code);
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

        try { hid.Send(_cfg.TeamsKey, HidLed.LedOff); } catch { /* 終了時は消灯を試みるだけ */ }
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
