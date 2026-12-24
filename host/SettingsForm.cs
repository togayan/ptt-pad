using System;
using System.Drawing;
using System.Windows.Forms;

namespace PttPad;

/// <summary>
/// 設定画面。キーごとの役目（通常モード・発表モード）、Teams の固定に使う隣のキー、Windows の起動時に起動、既定値に戻す。
/// 選んだらすぐ動いている処理に反映し、ptt-pad.json にも保存する（自動起動のチェックと同じ）。保存に失敗したら、その場で知らせる。
/// 試す道具（シミュレーション、状態表示、診断情報のコピー、ログ）は「動作確認」の画面にある。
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
    private readonly Label _fwLabel = new();
    private Button? _fwUpdate;
    private readonly System.Windows.Forms.Timer _fwTimer = new() { Interval = 1000 };
    private readonly Label[] _lockLabels = new Label[4];
    private readonly ComboBox[] _normal = new ComboBox[4];
    private readonly ComboBox[] _pres = new ComboBox[4];
    private readonly string[] _prevNormal = new string[4];
    private readonly string[] _prevPres = new string[4];
    private readonly Label _lockCaption = new();
    private readonly ComboBox _lock = new();
    private readonly CheckBox _auto = new();
    private bool _loading;

    public SettingsForm(TrayApp app)
    {
        _app = app;
        _cfg = app.Config;
        Text = "ptt-pad の設定";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(640, 430);
        Font = new Font("Yu Gothic UI", 9F);

        Controls.Add(new Label
        {
            Left = 12, Top = 10, Width = 616, Height = 34,
            Text = "キーの配置（前面から見て左から 1〜4）。選ぶとすぐ反映され、自動で保存されます。",
        });

        for (var i = 0; i < 4; i++)
        {
            var left = 12 + i * 154;
            var idx = i;
            Controls.Add(new Label
            {
                Left = left, Top = 50, Width = 146, Height = 44,
                Text = $"キー{i + 1}{(i == 0 ? "（左端）" : i == 3 ? "（右端）" : "")}",
                TextAlign = ContentAlignment.MiddleCenter,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.FromArgb(232, 232, 236),
                Font = new Font(Font.FontFamily, 10F, FontStyle.Bold),
            });

            var lk = new Label
            {
                Left = left, Top = 96, Width = 146, Height = 16,
                Text = "▲ 固定（押したまま）", ForeColor = Color.Firebrick, Visible = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font(Font.FontFamily, 8F, FontStyle.Bold),
            };
            Controls.Add(lk);
            _lockLabels[i] = lk;

            Controls.Add(new Label { Left = left, Top = 116, Width = 146, Height = 16, Text = "通常モード", ForeColor = SystemColors.GrayText });
            var cn = new ComboBox { Left = left, Top = 132, Width = 146, DropDownStyle = ComboBoxStyle.DropDownList };
            cn.Items.AddRange(NormalItems);
            cn.SelectedIndexChanged += (_, _) => RoleChanged(idx, presentation: false);
            Controls.Add(cn);
            _normal[i] = cn;

            Controls.Add(new Label { Left = left, Top = 162, Width = 146, Height = 16, Text = "発表モード", ForeColor = SystemColors.GrayText });
            var cp = new ComboBox { Left = left, Top = 178, Width = 146, DropDownStyle = ComboBoxStyle.DropDownList };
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
            Left = 12, Top = 276, Width = 616, Height = 34, ForeColor = SystemColors.GrayText,
            Text = "モード切替のキーは、両モードで同じキーです。固定: Teams のキーを押したまま、そのキーを押すと、離しても話せたままになります（次に Teams のキーを押すとミュート）。",
        });

        _auto.Left = 12; _auto.Top = 314; _auto.Width = 300; _auto.Text = "Windows の起動時に起動する";
        _auto.CheckedChanged += (_, _) => AutoChanged();
        Controls.Add(_auto);

        _fwLabel.SetBounds(12, 346, 616, 34);
        Controls.Add(_fwLabel);
        var fwUpdate = new Button { Left = 12, Top = 384, Width = 130, Height = 28, Text = "ファームを更新…" };
        fwUpdate.Click += (_, _) => FirmwareUpdate.Run(_app, this);
        _fwUpdate = fwUpdate;
        Controls.Add(fwUpdate);

        var reset = new Button { Left = 150, Top = 384, Width = 130, Height = 28, Text = "既定値に戻す" };
        reset.Click += (_, _) => Reset();
        Controls.Add(reset);
        var close = new Button { Left = 288, Top = 384, Width = 80, Height = 28, Text = "閉じる" };
        close.Click += (_, _) => Close();
        Controls.Add(close);

        _fwTimer.Tick += (_, _) => ShowFirmware();
        _fwTimer.Start();
        FormClosed += (_, _) => _fwTimer.Stop();
        ShowFirmware();

        LoadFromConfig();
    }

    /// <summary>ファームの状態（古いときは記号と文で知らせ、更新のボタンを出す）。</summary>
    private void ShowFirmware()
    {
        var fw = _app.Fw;
        _fwLabel.Text = fw.Text;
        if (_fwUpdate != null) _fwUpdate.Visible = fw.NeedsUpdate;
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

    /// <summary>画面の選択を、動いている設定に反映し、ptt-pad.json にも保存する。保存に失敗したら、その場で知らせる。</summary>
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
        UpdateLockLabels();
        try
        {
            _cfg.Save();
        }
        catch (Exception ex)
        {
            Log.Error("設定の保存に失敗", ex);
            MessageBox.Show(
                "保存できませんでした。今の動きには反映されていますが、次の起動で元に戻ります。\n（exe のフォルダに書けない場合は、フォルダを移してください）\n" + ex.Message,
                "ptt-pad");
        }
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
            _lockCaption.Left = left; _lockCaption.Top = 206;
            _lock.Left = left; _lock.Top = 238;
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

    private void Reset()
    {
        if (MessageBox.Show("キーの役目と固定を既定値に戻します（ptt-pad.json を消します）。よろしいですか？", "ptt-pad", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _cfg.ResetToDefaults();
        LoadFromConfig();
    }
}
