using System;
using System.Drawing;
using System.Windows.Forms;

namespace PttPad;

/// <summary>
/// ガイド付き診断の案内ウィンドウ。フォーカスを奪わない（メモ帳などの入力先を前に残す）ので、
/// 「次へ」は、このウィンドウのボタンのクリックか、Enter キーで進める。
/// </summary>
internal sealed class GuidedForm : Form
{
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOPMOST = 0x00000008;

    private readonly Label _step = new();
    private readonly Label _text = new();
    private readonly Action _onNext;
    private readonly Action _onAbort;

    public GuidedForm(Action onNext, Action onAbort)
    {
        _onNext = onNext;
        _onAbort = onAbort;
        Text = "ptt-pad 音声入力の診断";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        ClientSize = new Size(420, 170);
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = new Point(area.Right - Width - 20, area.Top + 20);

        _step.SetBounds(12, 10, 396, 22);
        _step.Font = new Font(Font, FontStyle.Bold);
        _text.SetBounds(12, 36, 396, 80);
        var next = new Button { Text = "次へ（Enter）", Left = 12, Top = 126, Width = 150, Height = 32, TabStop = false };
        var abort = new Button { Text = "中止", Left = 172, Top = 126, Width = 80, Height = 32, TabStop = false };
        next.Click += (_, _) => _onNext();
        abort.Click += (_, _) => _onAbort();
        Controls.AddRange(new Control[] { _step, _text, next, abort });
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing) _onAbort();
        };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            return cp;
        }
    }

    public void SetStep(string title, string text)
    {
        _step.Text = title;
        _text.Text = text;
    }
}
