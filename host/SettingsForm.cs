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

    // 選択肢は単独の役目だけ（組み合わせた名前はなくす）
    private static readonly Item[] NormalItems =
    {
        new("none", "なし"),
        new("mode", "モード切替"),
        new("teams", "Teams のマイク"),
        new("voice", "音声入力 Win+H"),
    };

    private static readonly Item[] PresentationItems =
    {
        new("none", "なし"),
        new("mode", "モード切替"),
        new("teams", "Teams のマイク"),
        new("laser", "レーザーポインター"),
        new("pen", "ペン"),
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
    private readonly ComboBox[] _normal = new ComboBox[4];
    private readonly ComboBox[] _pres = new ComboBox[4];
    private readonly string[] _prevNormal = new string[4];
    private readonly string[] _prevPres = new string[4];
    private readonly Label _lockCaption = new();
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
        ClientSize = new Size(640, 520);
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
                Left = left, Top = 136, Width = 146, Height = 16,
                Text = "▲ 固定（押したまま）", ForeColor = Color.Firebrick, Visible = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font(Font.FontFamily, 8F, FontStyle.Bold),
            };
            Controls.Add(lk);
            _lockLabels[i] = lk;

            Controls.Add(new Label { Left = left, Top = 156, Width = 146, Height = 16, Text = "通常モード", ForeColor = SystemColors.GrayText });
            var cn = new ComboBox { Left = left, Top = 172, Width = 146, DropDownStyle = ComboBoxStyle.DropDownList };
            cn.Items.AddRange(NormalItems);
            cn.SelectedIndexChanged += (_, _) => RoleChanged(idx, presentation: false);
            Controls.Add(cn);
            _normal[i] = cn;

            Controls.Add(new Label { Left = left, Top = 202, Width = 146, Height = 16, Text = "発表モード", ForeColor = SystemColors.GrayText });
            var cp = new ComboBox { Left = left, Top = 218, Width = 146, DropDownStyle = ComboBoxStyle.DropDownList };
            cp.Items.AddRange(PresentationItems);
            cp.SelectedIndexChanged += (_, _) => RoleChanged(idx, presentation: true);
            Controls.Add(cp);
            _pres[i] = cp;
        }

        // Teams の「固定に使うキー」は、Teams を選んだキーの欄の近くに出す（両モード共通で 1 つ）
        _lockCaption.Width = 146; _lockCaption.Height = 30; _lockCaption.Text = "Teams の固定に使うキー\n（押したまま、隣を押す）";
        _lockCaption.Font = new Font(Font.FontFamily, 8F);
        Controls.Add(_lockCaption);
        _lock.Width = 146; _lock.DropDownStyle = ComboBoxStyle.DropDownList;
        _lock.Items.AddRange(LockItems);
        _lock.SelectedIndexChanged += (_, _) => { if (!_loading) ApplyFromUi(); };
        Controls.Add(_lock);

        Controls.Add(new Label
        {
            Left = 12, Top = 310, Width = 616, Height = 34, ForeColor = SystemColors.GrayText,
            Text = "モード切替のキーは、両モードで同じキーです。固定: Teams のキーを押したまま、そのキーを押すと、離しても話せたままになります（次に Teams のキーを押すとミュート）。",
        });

        _auto.Left = 12; _auto.Top = 352; _auto.Width = 300; _auto.Text = "Windows の起動時に起動する";
        _auto.CheckedChanged += (_, _) => AutoChanged();
        Controls.Add(_auto);

        _sim.Left = 12; _sim.Top = 378; _sim.Width = 616; _sim.Height = 36;
        _sim.Text = "シミュレーション: 図のキーをクリックして動きを試す（実際のキー送信と PowerPoint の操作はしません。この間はパッドの操作も実際には効きません）";
        _sim.CheckedChanged += (_, _) => KeySender.DryRun = _sim.Checked;
        Controls.Add(_sim);

        _status.Left = 12; _status.Top = 420; _status.Width = 616; _status.Height = 36;
        Controls.Add(_status);
        _dirty.Left = 12; _dirty.Top = 458; _dirty.Width = 300; _dirty.Height = 20; _dirty.ForeColor = Color.Firebrick;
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
            var b = new Button { Left = x, Top = 482, Width = width, Height = 28, Text = text };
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
            var n = _cfg.RoleOf(i + 1, false);
            var p = _cfg.RoleOf(i + 1, true);
            _normal[i].SelectedItem = Array.Find(NormalItems, r => r.Id == n) ?? NormalItems[0];
            _pres[i].SelectedItem = Array.Find(PresentationItems, r => r.Id == p) ?? PresentationItems[0];
            _prevNormal[i] = n;
            _prevPres[i] = p;
        }
        _lock.SelectedItem = Array.Find(LockItems, r => r.Id == _cfg.TeamsLockKey) ?? LockItems[0];
        _auto.Checked = AutoStart.IsEnabled;
        _loading = false;
        UpdateLockLabels();
    }

    private static string IdOf(ComboBox c) => ((Item)c.SelectedItem!).Id;

    private void RoleChanged(int index, bool presentation)
    {
        if (_loading) return;
        var mine = presentation ? _pres : _normal;
        var other = presentation ? _normal : _pres;
        var myItems = presentation ? PresentationItems : NormalItems;
        var otherItems = presentation ? NormalItems : PresentationItems;
        var prev = presentation ? _prevPres : _prevNormal;
        var picked = IdOf(mine[index]);
        _loading = true;
        if (picked != "none")
        {
            // 同じ役目は、1 つのモードの中では 1 つのキーだけ。ほかのキーに付いていたら「なし」にする
            for (var j = 0; j < 4; j++)
                if (j != index && IdOf(mine[j]) == picked) mine[j].SelectedItem = myItems[0];
        }
        if (picked == "mode")
        {
            // モード切替のキーは両モードで同じ: もう片方のモードも同じキーにして、ほかのキーの「モード切替」は外す
            for (var j = 0; j < 4; j++)
            {
                if (j == index) other[j].SelectedItem = otherItems[1];
                else if (IdOf(other[j]) == "mode") other[j].SelectedItem = otherItems[0];
            }
        }
        else if (prev[index] == "mode")
        {
            // モード切替だったキーを別の役目にした: もう片方のモードのモード切替も外す
            if (IdOf(other[index]) == "mode") other[index].SelectedItem = otherItems[0];
        }
        for (var j = 0; j < 4; j++)
        {
            _prevNormal[j] = IdOf(_normal[j]);
            _prevPres[j] = IdOf(_pres[j]);
        }
        _loading = false;
        ApplyFromUi();
    }

    /// <summary>画面の選択を、動いている設定に反映する（保存はしない）。</summary>
    private void ApplyFromUi()
    {
        var normal = new string[4];
        var pres = new string[4];
        for (var i = 0; i < 4; i++)
        {
            normal[i] = IdOf(_normal[i]);
            pres[i] = IdOf(_pres[i]);
        }
        _cfg.KeyRolesNormal = normal;
        _cfg.KeyRolesPresentation = pres;
        _cfg.TeamsLockKey = IdOf(_lock);
        _cfg.Normalize();
        _dirty.Text = "未保存の変更があります";
        UpdateLockLabels();
    }

    private void UpdateLockLabels()
    {
        var ln = _cfg.LockKeyIn(false);
        var lp = _cfg.LockKeyIn(true);
        for (var i = 0; i < 4; i++) _lockLabels[i].Visible = ln == i + 1 || lp == i + 1;

        // 固定のキーの選択は、Teams を選んだキーの欄の近く（通常モードで Teams があればそこ、なければ発表モード側）
        var t = _cfg.KeyOf("teams", false);
        if (t == 0) t = _cfg.KeyOf("teams", true);
        var show = t != 0;
        _lockCaption.Visible = show;
        _lock.Visible = show;
        if (show)
        {
            var left = 12 + (t - 1) * 154;
            _lockCaption.Left = left; _lockCaption.Top = 246;
            _lock.Left = left; _lock.Top = 278;
        }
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
