using System;
using System.Drawing;
using System.Windows.Forms;

namespace PttPad;

/// <summary>
/// 動作確認の画面（トレイの「動作確認…」）。パッドと Teams・音声入力の状態、キーとランプのシミュレーション、診断情報のコピー、ログ。
/// シミュレーション: 図のキーをクリックして押す／離す。この間は実際のキー送信と PowerPoint の操作はしない。
/// </summary>
internal sealed class CheckForm : Form
{
    private readonly TrayApp _app;
    private readonly Config _cfg;
    private readonly Panel[] _keyBoxes = new Panel[4];
    private readonly CheckBox _sim = new();
    private readonly Label _status = new();
    private readonly Label _fwLabel = new();
    private readonly bool[] _simHeld = new bool[4];
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };

    private static string RoleText(string id) => id switch
    {
        "mode" => "モード切替",
        "teams" => "Teams のマイク",
        "voice" => "音声入力 Win+H",
        "laser" => "レーザーポインター",
        "pen" => "ペン",
        _ => "（なし）",
    };

    public CheckForm(TrayApp app)
    {
        _app = app;
        _cfg = app.Config;
        Text = "ptt-pad の動作確認";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(640, 450);
        Font = new Font("Yu Gothic UI", 9F);

        Controls.Add(new Label
        {
            Left = 12, Top = 10, Width = 616, Height = 34,
            Text = "パッドと状態の確認です。ランプの図は、今のモードの役目で出ます。設定は「設定…」で変えます。",
        });

        for (var i = 0; i < 4; i++)
        {
            var idx = i;
            var box = new DoubleBufferedPanel { Left = 12 + i * 154, Top = 50, Width = 146, Height = 104, Cursor = Cursors.Hand };
            box.Paint += (_, e) => PaintKey(e.Graphics, idx);
            box.MouseDown += (_, _) => SimKey(idx, true);
            box.MouseUp += (_, _) => SimKey(idx, false);
            box.MouseLeave += (_, _) => { if (_simHeld[idx]) SimKey(idx, false); };
            Controls.Add(box);
            _keyBoxes[i] = box;
        }

        _sim.Left = 12; _sim.Top = 164; _sim.Width = 616; _sim.Height = 36;
        _sim.Text = "シミュレーション: 図のキーをクリックして動きを試す（実際のキー送信と PowerPoint の操作はしません。この間はパッドの操作も実際には効きません）";
        _sim.CheckedChanged += (_, _) => KeySender.DryRun = _sim.Checked;
        Controls.Add(_sim);

        _status.Left = 12; _status.Top = 208; _status.Width = 616; _status.Height = 60;
        Controls.Add(_status);

        var buttons = new (string Text, int Width, Action Click)[]
        {
            ("診断情報をコピー", 130, CopyDiagnostics),
            ("ログを開く", 100, TrayApp.OpenFolder),
            ("閉じる", 80, Close),
        };
        var x = 12;
        foreach (var (text, width, click) in buttons)
        {
            var b = new Button { Left = x, Top = 284, Width = width, Height = 28, Text = text };
            var c = click;
            b.Click += (_, _) => c();
            Controls.Add(b);
            x += width + 8;
        }

        // 上級者向け: ファームの更新と、書き込みモード（めったに使わない）
        var adv = new GroupBox { Left = 12, Top = 324, Width = 616, Height = 114, Text = "上級者向け: ファーム" };
        _fwLabel.SetBounds(10, 20, 596, 36);
        var update = new Button { Left = 10, Top = 64, Width = 150, Height = 28, Text = "ファームを更新…" };
        update.Click += (_, _) => FirmwareUpdate.Run(_app, this);
        var boot = new Button { Left = 168, Top = 64, Width = 200, Height = 28, Text = "書き込みモード（BOOTSEL）にする…" };
        boot.Click += (_, _) => TrayApp.RunBootsel(_cfg, confirm: true);
        var folder = new Button { Left = 376, Top = 64, Width = 150, Height = 28, Text = "firmware フォルダを開く" };
        folder.Click += (_, _) => FirmwareUpdate.OpenFirmwareFolder();
        adv.Controls.AddRange(new Control[] { _fwLabel, update, boot, folder });
        Controls.Add(adv);

        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        FormClosed += (_, _) =>
        {
            _timer.Stop();
            KeySender.DryRun = false;
            for (var i = 0; i < 4; i++) if (_simHeld[i]) _app.InjectKey(i + 1, false);
        };
        Tick();
    }

    private void SimKey(int index, bool down)
    {
        if (!_sim.Checked) return;
        if (_simHeld[index] == down) return;
        _simHeld[index] = down;
        _app.InjectKey(index + 1, down);
        _keyBoxes[index].Invalidate();
    }

    private void Tick()
    {
        foreach (var b in _keyBoxes) b.Invalidate();
        var st = _app.Status;
        _status.Text = $"パッド: {(st.Connected ? "つながっている" : "見つからない（挿すと自動でつながります）")}\n"
                     + $"モード: {(st.Presentation ? "発表" : "通常")}（スライドショー: {(st.SlideRunning ? "あり" : "なし")}）\n"
                     + $"Teams: {st.Teams}　音声入力: {st.Voice}";
        _fwLabel.Text = _app.Fw.Text;
    }

    private void PaintKey(Graphics g, int index)
    {
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var box = _keyBoxes[index];
        var held = _simHeld[index];
        using (var bg = new SolidBrush(held ? Color.FromArgb(200, 200, 205) : Color.FromArgb(232, 232, 236)))
            g.FillRectangle(bg, 0, 0, box.Width, box.Height);
        g.DrawRectangle(Pens.Gray, 0, 0, box.Width - 1, box.Height - 1);

        var st = _app.Status;
        var leds = st.Leds;
        var mode = index < leds.Length ? leds[index] : (byte)0;
        var ms = Environment.TickCount64;
        var on = mode == 1 || (mode == 2 && (ms / 500) % 2 == 0) || (mode == 3 && (ms / 125) % 2 == 0);
        using (var lamp = new SolidBrush(on ? Color.Gold : Color.FromArgb(90, 90, 90)))
            g.FillEllipse(lamp, 56, 8, 34, 34);
        g.DrawEllipse(Pens.DimGray, 56, 8, 34, 34);

        using var f = new Font(Font.FontFamily, 10F, FontStyle.Bold);
        var label = $"キー{index + 1}{(index == 0 ? "（左端）" : index == 3 ? "（右端）" : "")}";
        var size = g.MeasureString(label, f);
        g.DrawString(label, f, Brushes.Black, (box.Width - size.Width) / 2, 48);

        using var small = new Font(Font.FontFamily, 8.5F);
        var role = RoleText(_cfg.RoleOf(index + 1, st.Presentation));
        var rs = g.MeasureString(role, small);
        g.DrawString(role, small, Brushes.Black, (box.Width - rs.Width) / 2, 70);
        if (_sim.Checked)
        {
            using var tiny = new Font(Font.FontFamily, 7.5F);
            g.DrawString("クリックで押す", tiny, Brushes.DimGray, 36, 86);
        }
    }

    private void CopyDiagnostics()
    {
        try
        {
            Clipboard.SetText(DiagnosticsText.Build(_app));
            MessageBox.Show("診断情報をコピーしました。貼り付ける前に、中身を確認してください。", "ptt-pad");
        }
        catch (Exception ex)
        {
            Log.Error("診断情報のコピーに失敗", ex);
            MessageBox.Show("コピーできませんでした: " + ex.Message, "ptt-pad");
        }
    }

    private sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel() { DoubleBuffered = true; }
    }
}
