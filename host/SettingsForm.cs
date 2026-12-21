using System;
using System.Drawing;
using System.Windows.Forms;

namespace PttPad;

/// <summary>
/// 設定画面。キーごとの役目、Teams の固定に使う隣のキー、Windows の起動時に起動、ログ・診断、
/// キーとランプのシミュレーション（パッドなしで動きを試す）。
/// 変更はすぐ動いている処理に反映される。「保存」で ptt-pad.json に書く（保存しないと、次の起動で元に戻る）。
/// </summary>
internal sealed class SettingsForm : Form
{
    private sealed record Item(string Id, string Text)
    {
        public override string ToString() => Text;
    }

    private static readonly Item[] RoleItems =
    {
        new("none", "なし"),
        new("mode", "モード切替（通常 ⇔ 発表）"),
        new("teams", "Teams のマイク"),
        new("voice", "音声入力 Win+H（発表中はレーザー）"),
        new("pen", "ペン（発表中）"),
    };

    private static readonly Item[] LockItems =
    {
        new("right", "右隣のキー"),
        new("left", "左隣のキー"),
        new("none", "固定しない"),
    };

    private readonly TrayApp _app;
    private readonly Config _cfg;
    private readonly Panel[] _keyBoxes = new Panel[4];
    private readonly Label[] _lockLabels = new Label[4];
    private readonly ComboBox[] _roles = new ComboBox[4];
    private readonly ComboBox _lock = new();
    private readonly CheckBox _sim = new();
    private readonly CheckBox _auto = new();
    private readonly Label _status = new();
    private readonly Label _dirty = new();
    private readonly bool[] _simHeld = new bool[4];
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private bool _loading;

    public SettingsForm(TrayApp app)
    {
        _app = app;
        _cfg = app.Config;
        Text = "ptt-pad の設定";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(640, 420);
        Font = new Font("Yu Gothic UI", 9F);

        var intro = new Label
        {
            Left = 12, Top = 10, Width = 616, Height = 34,
            Text = "キーの配置（前面から見て左から 1〜4）。変更はすぐ反映されます。保存しないと、次の起動で元に戻ります。",
        };
        Controls.Add(intro);

        for (var i = 0; i < 4; i++)
        {
            var left = 12 + i * 154;
            var idx = i;
            var box = new DoubleBufferedPanel { Left = left, Top = 50, Width = 146, Height = 84, Cursor = Cursors.Hand };
            box.Paint += (_, e) => PaintKey(e.Graphics, idx);
            box.MouseDown += (_, _) => SimKey(idx, true);
            box.MouseUp += (_, _) => SimKey(idx, false);
            box.MouseLeave += (_, _) => { if (_simHeld[idx]) SimKey(idx, false); };
            Controls.Add(box);
            _keyBoxes[i] = box;

            var lk = new Label
            {
                Left = left, Top = 136, Width = 146, Height = 18,
                Text = "▲ 固定（押したまま）", ForeColor = Color.Firebrick, Visible = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font(Font.FontFamily, 8F, FontStyle.Bold),
            };
            Controls.Add(lk);
            _lockLabels[i] = lk;

            var combo = new ComboBox { Left = left, Top = 158, Width = 146, DropDownStyle = ComboBoxStyle.DropDownList };
            combo.DropDownWidth = 260;
            combo.Items.AddRange(RoleItems);
            combo.SelectedIndexChanged += (_, _) => RoleChanged(idx);
            Controls.Add(combo);
            _roles[i] = combo;
        }

        Controls.Add(new Label { Left = 12, Top = 196, Width = 250, Height = 20, Text = "Teams の「固定」に使うキー（隣のキーだけ）:" });
        _lock.Left = 266; _lock.Top = 192; _lock.Width = 150; _lock.DropDownStyle = ComboBoxStyle.DropDownList;
        _lock.Items.AddRange(LockItems);
        _lock.SelectedIndexChanged += (_, _) => { if (!_loading) { ApplyFromUi(); } };
        Controls.Add(_lock);
        Controls.Add(new Label
        {
            Left = 12, Top = 218, Width = 616, Height = 34, ForeColor = SystemColors.GrayText,
            Text = "Teams のキーを押したまま、そのキーを押すと、離しても話せたままになります（次に Teams のキーを押すとミュート）。",
        });

        _auto.Left = 12; _auto.Top = 258; _auto.Width = 300; _auto.Text = "Windows の起動時に起動する";
        _auto.CheckedChanged += (_, _) => AutoChanged();
        Controls.Add(_auto);

        _sim.Left = 12; _sim.Top = 284; _sim.Width = 616; _sim.Height = 36;
        _sim.Text = "シミュレーション: 図のキーをクリックして動きを試す（実際のキー送信と PowerPoint の操作はしません。この間はパッドの操作も実際には効きません）";
        _sim.CheckedChanged += (_, _) => KeySender.DryRun = _sim.Checked;
        Controls.Add(_sim);

        _status.Left = 12; _status.Top = 326; _status.Width = 616; _status.Height = 36;
        Controls.Add(_status);
        _dirty.Left = 12; _dirty.Top = 364; _dirty.Width = 300; _dirty.Height = 20; _dirty.ForeColor = Color.Firebrick;
        Controls.Add(_dirty);

        var buttons = new (string Text, int Width, Action Click)[]
        {
            ("保存", 80, Save),
            ("設定を元に戻す", 110, Reset),
            ("ログを開く", 90, TrayApp.OpenFolder),
            ("診断情報をコピー", 120, CopyDiagnostics),
            ("閉じる", 80, Close),
        };
        var x = 12;
        foreach (var (text, width, click) in buttons)
        {
            var b = new Button { Left = x, Top = 384, Width = width, Height = 28, Text = text };
            var c = click;
            b.Click += (_, _) => c();
            Controls.Add(b);
            x += width + 8;
        }

        LoadFromConfig();
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        FormClosed += (_, _) =>
        {
            _timer.Stop();
            KeySender.DryRun = false;
            for (var i = 0; i < 4; i++) if (_simHeld[i]) _app.InjectKey(i + 1, false);
        };
    }

    private void LoadFromConfig()
    {
        _loading = true;
        for (var i = 0; i < 4; i++)
        {
            var id = i < _cfg.KeyRoles.Length ? _cfg.KeyRoles[i] : "none";
            _roles[i].SelectedItem = Array.Find(RoleItems, r => r.Id == id) ?? RoleItems[0];
        }
        _lock.SelectedItem = Array.Find(LockItems, r => r.Id == _cfg.TeamsLockKey) ?? LockItems[0];
        _auto.Checked = AutoStart.IsEnabled;
        _loading = false;
        UpdateLockLabels();
    }

    private void RoleChanged(int index)
    {
        if (_loading) return;
        var picked = ((Item)_roles[index].SelectedItem!).Id;
        if (picked != "none")
        {
            // 同じ役目は 1 つのキーだけ。ほかのキーに付いていたら「なし」にする
            _loading = true;
            for (var j = 0; j < 4; j++)
                if (j != index && ((Item)_roles[j].SelectedItem!).Id == picked) _roles[j].SelectedItem = RoleItems[0];
            _loading = false;
        }
        ApplyFromUi();
    }

    /// <summary>画面の選択を、動いている設定に反映する（保存はしない）。</summary>
    private void ApplyFromUi()
    {
        var roles = new string[4];
        for (var i = 0; i < 4; i++) roles[i] = ((Item)_roles[i].SelectedItem!).Id;
        _cfg.KeyRoles = roles;
        _cfg.TeamsLockKey = ((Item)_lock.SelectedItem!).Id;
        _cfg.Normalize();
        _dirty.Text = "未保存の変更があります";
        UpdateLockLabels();
    }

    private void UpdateLockLabels()
    {
        var lk = _cfg.LockKey;
        for (var i = 0; i < 4; i++) _lockLabels[i].Visible = lk == i + 1;
        foreach (var b in _keyBoxes) b.Invalidate();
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
        _status.Text = $"パッド: {(st.Connected ? "つながっている" : "見つからない（挿すと自動でつながります）")}　モード: {(st.Presentation ? "発表" : "通常")}"
                     + $"\nTeams: {st.Teams}　音声入力: {st.Voice}";
    }

    private void PaintKey(Graphics g, int index)
    {
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var box = _keyBoxes[index];
        var held = _simHeld[index];
        using (var bg = new SolidBrush(held ? Color.FromArgb(200, 200, 205) : Color.FromArgb(232, 232, 236)))
            g.FillRectangle(bg, 0, 0, box.Width, box.Height);
        g.DrawRectangle(Pens.Gray, 0, 0, box.Width - 1, box.Height - 1);

        var leds = _app.Status.Leds;
        var mode = index < leds.Length ? leds[index] : (byte)0;
        var ms = Environment.TickCount64;
        var on = mode == 1 || (mode == 2 && (ms / 500) % 2 == 0) || (mode == 3 && (ms / 125) % 2 == 0);
        using (var lamp = new SolidBrush(on ? Color.Gold : Color.FromArgb(90, 90, 90)))
            g.FillEllipse(lamp, 56, 10, 34, 34);
        g.DrawEllipse(Pens.DimGray, 56, 10, 34, 34);
        using var f = new Font(Font.FontFamily, 10F, FontStyle.Bold);
        var label = $"キー{index + 1}{(index == 0 ? "（左端）" : index == 3 ? "（右端）" : "")}";
        var size = g.MeasureString(label, f);
        g.DrawString(label, f, Brushes.Black, (box.Width - size.Width) / 2, 52);
        if (_sim.Checked)
        {
            using var small = new Font(Font.FontFamily, 7.5F);
            g.DrawString("クリックで押す", small, Brushes.DimGray, 36, 68);
        }
    }

    private void AutoChanged()
    {
        if (_loading) return;
        try
        {
            AutoStart.Set(_auto.Checked);
        }
        catch (Exception ex)
        {
            Log.Error("起動時の起動の設定に失敗", ex);
            MessageBox.Show("設定できませんでした: " + ex.Message, "ptt-pad");
            _loading = true;
            _auto.Checked = AutoStart.IsEnabled;
            _loading = false;
        }
    }

    private void Save()
    {
        try
        {
            ApplyFromUi();
            _cfg.Save();
            _dirty.Text = "";
            MessageBox.Show("保存しました。", "ptt-pad");
        }
        catch (Exception ex)
        {
            Log.Error("設定の保存に失敗", ex);
            MessageBox.Show("保存できませんでした（exe のフォルダに書けない場合は、フォルダを移してください）: " + ex.Message, "ptt-pad");
        }
    }

    private void Reset()
    {
        if (MessageBox.Show("設定を既定値に戻します（ptt-pad.json を消します）。よろしいですか？", "ptt-pad", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _cfg.ResetToDefaults();
        LoadFromConfig();
        _dirty.Text = "";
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
