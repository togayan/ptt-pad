using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PttPad;

internal enum FwKind { Unknown, Legacy, Outdated, Current, Newer, NoBundle }

/// <summary>パッドのファームの状態（同梱のファームと比べた結果）。色に頼らず、記号と文で表す。</summary>
internal sealed record FwStatus(FwKind Kind, FwVersion? Device, FwVersion? Bundled, bool KeyMissing = false)
{
    /// <summary>古い（更新したほうがよい）か。</summary>
    public bool NeedsUpdate => Kind is FwKind.Legacy or FwKind.Outdated;

    public string Text => Kind switch
    {
        FwKind.Legacy => "⚠ ファームが古いです（PC からの更新に未対応の版）。初回だけ書き込みモードでの書き込みが必要です",
        FwKind.Outdated when KeyMissing => $"⚠ ファームが古いです（{Device}）。署名の鍵が入っていない版なので、PC からは更新できません（ケースを開けて BOOTSEL で書き込み）",
        FwKind.Outdated => $"⚠ ファームが古いです（{Device} → 同梱の {Bundled} に更新できます）",
        FwKind.Current => $"✔ ファームは最新です（{Device}）",
        FwKind.Newer => $"ファーム {Device}（同梱の {Bundled} より新しい版です）",
        FwKind.NoBundle => $"ファーム {Device}（同梱のファームが見つからないので、比べられません）",
        _ => "ファーム: 確認していません（パッドがつながると確認します）",
    };
}

/// <summary>ファームの更新の流れ（確認 → 送信 → 入れ替え待ち → 新しい版の確認）。UI スレッドから呼ぶ。</summary>
internal static class FirmwareUpdate
{
    /// <summary>パッドのファームの版を読んで、同梱のものと比べる（時間がかかるので、UI スレッドでは呼ばない）。</summary>
    public static FwStatus Check(Config cfg, FirmwareBundle? bundle, int attempts)
    {
        FwInfo? info = null;
        for (var i = 0; i < attempts && info == null; i++)
        {
            if (i > 0) Thread.Sleep(1500);
            using var pm = PadManager.Open(cfg);
            info = pm?.GetInfo();
        }
        // 管理用の窓口が無い（または答えない）= 更新に未対応の古い版
        if (info == null) return new FwStatus(FwKind.Legacy, null, bundle?.Version);
        if (bundle == null) return new FwStatus(FwKind.NoBundle, info.Version, null, !info.KeySet);
        var c = info.Version.CompareTo(bundle.Version);
        return new FwStatus(c < 0 ? FwKind.Outdated : c == 0 ? FwKind.Current : FwKind.Newer, info.Version, bundle.Version, !info.KeySet);
    }

    public static void Run(TrayApp app, IWin32Window? owner)
    {
        var bundle = app.Bundle;
        if (bundle == null)
        {
            MessageBox.Show(owner, $"PttPad に同梱のファーム（firmware\\{FirmwareBundle.FileName}）が見つかりません。\nリリースの zip を展開したフォルダのまま使ってください。", "ptt-pad");
            return;
        }
        if (!app.Status.Connected)
        {
            MessageBox.Show(owner, "ptt-pad が見つかりません。USB につないでから、やり直してください。", "ptt-pad");
            return;
        }

        FwStatus st;
        using (new WaitCursor())
        {
            st = Check(app.Config, bundle, attempts: 2);
        }

        if (st.Kind == FwKind.Legacy || st.KeyMissing)
        {
            FirstFlashGuide(owner, st.KeyMissing);
            return;
        }
        if (bundle.Signature == null)
        {
            MessageBox.Show(owner, $"同梱のファームの署名（firmware\\{FirmwareBundle.SignatureFileName}）が見つかりません。署名のないファームは、ptt-pad が受け付けません。\nリリースの zip を展開したフォルダのまま使ってください。", "ptt-pad");
            return;
        }

        var q = st.Kind == FwKind.Outdated
            ? $"ptt-pad のファームを {st.Device} から {bundle.Version} に更新します。"
            : $"ptt-pad のファームは {st.Device} で、同梱は {bundle.Version} です。{(st.Kind == FwKind.Current ? "すでに最新です。" : "同梱のほうが古い版です。")}\nそれでも書き直しますか？";
        var ans = MessageBox.Show(owner,
            q + "\n\n・完了まで 10〜30 秒かかります。その間、キーは使えません\n・途中で USB を抜いても、前のファームで起動します（壊れません）\n・RPI-RP2 ドライブは出ません\n\n実行しますか？",
            "ptt-pad", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (ans != DialogResult.Yes) return;

        using var form = new ProgressForm(app, bundle);
        form.ShowDialog(owner);
        app.RefreshFirmware();
    }

    /// <summary>古い版（更新機能なし）や、署名の鍵が入っていない版のとき: ケースを開けて BOOTSEL ボタンで UF2 を書く案内。</summary>
    private static void FirstFlashGuide(IWin32Window? owner, bool keyMissing)
    {
        var why = keyMissing ? "署名の鍵が入っていないため、PC からは更新できません。" : "PC からの更新に未対応の古い版です。";
        var uf2 = Path.Combine(FirmwareBundle.Dir, FirmwareBundle.FirstFlashFileName);
        var have = File.Exists(uf2);
        var ans = MessageBox.Show(owner,
            $"この ptt-pad のファームは、{why}\n初回（と、ブートローダーが壊れたとき）だけ、ケースを開けて基板の BOOTSEL ボタンで書き込みます。\nソフトから書き込みモードに入る方法は、安全のため用意していません。\n\n"
            + "1. 基板の BOOTSEL ボタンを押したまま、USB で PC につなぐ\n2. RPI-RP2 というドライブが出たら、ボタンを離す\n3. " + FirmwareBundle.FirstFlashFileName + " を、そのドライブにコピーする（自動で再起動します）\n\n"
            + (have ? "firmware フォルダを開きますか？" : $"（firmware\\{FirmwareBundle.FirstFlashFileName} が見つかりません。リリースの zip を展開したフォルダのまま使ってください）"),
            "ptt-pad", have ? MessageBoxButtons.YesNo : MessageBoxButtons.OK, MessageBoxIcon.Information);
        if (have && ans == DialogResult.Yes) OpenFirmwareFolder();
    }

    internal static void OpenFirmwareFolder()
    {
        try
        {
            Directory.CreateDirectory(FirmwareBundle.Dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{FirmwareBundle.Dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("firmware フォルダを開けません", ex);
        }
    }

    private sealed class WaitCursor : IDisposable
    {
        private readonly Cursor? _prev = Cursor.Current;
        public WaitCursor() { Cursor.Current = Cursors.WaitCursor; }
        public void Dispose() { Cursor.Current = _prev ?? Cursors.Default; }
    }

    /// <summary>送信の進み具合を出す小さな画面。終わったら結果を出して閉じる。</summary>
    private sealed class ProgressForm : Form
    {
        private readonly Label _label = new();
        private readonly ProgressBar _bar = new();
        private readonly Button _cancel = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly TrayApp _app;
        private readonly FirmwareBundle _bundle;
        private bool _done;

        public ProgressForm(TrayApp app, FirmwareBundle bundle)
        {
            _app = app;
            _bundle = bundle;
            Text = "ptt-pad のファーム更新";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ControlBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(420, 120);
            Font = new Font("Yu Gothic UI", 9F);
            _label.SetBounds(12, 12, 396, 36);
            _label.Text = "ptt-pad に送っています…";
            _bar.SetBounds(12, 52, 396, 20);
            _cancel.SetBounds(328, 84, 80, 28);
            _cancel.Text = "中止";
            _cancel.Click += (_, _) => { _cts.Cancel(); _cancel.Enabled = false; };
            Controls.AddRange(new Control[] { _label, _bar, _cancel });
            Shown += (_, _) => Task.Run(Work);
        }

        private void Ui(Action a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        private void Work()
        {
            string? error;
            try
            {
                using var pm = PadManager.Open(_app.Config);
                if (pm == null)
                {
                    Finish("ptt-pad の管理用の窓口を開けません。つなぎ直して、やり直してください。");
                    return;
                }
                error = pm.Update(_bundle.Image, _bundle.Signature!, (step, pct) => Ui(() =>
                {
                    _bar.Value = Math.Clamp(pct, 0, 100);
                    _label.Text = step == PadManager.UpdateStep.Sending ? $"ptt-pad に送っています… {pct}%" : "確認して、入れ替えを予約しています…";
                }), _cts.Token);
            }
            catch (Exception ex)
            {
                Log.Error("ファーム更新でエラー", ex);
                error = "エラー: " + ex.GetType().Name;
            }
            if (error != null)
            {
                Finish(error);
                return;
            }

            // ptt-pad が再起動 → ブートローダーが入れ替え → 新しいファームで起動、を待つ
            Ui(() =>
            {
                _cancel.Enabled = false;
                _bar.Style = ProgressBarStyle.Marquee;
                _label.Text = "ptt-pad が再起動して、入れ替えています…（USB を抜かないでください）";
            });
            Thread.Sleep(3000);
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline)
            {
                using var pm = PadManager.Open(_app.Config);
                var info = pm?.GetInfo();
                if (info != null)
                {
                    if (info.Version.CompareTo(_bundle.Version) == 0)
                    {
                        Finish(null, $"更新しました。ptt-pad のファームは {info.Version} です。");
                    }
                    else
                    {
                        Finish($"入れ替えは終わりましたが、ファームは {info.Version} のままです（新しい版 {_bundle.Version} が正常に起動せず、元に戻った可能性があります）。診断情報をコピーして知らせてください。");
                    }
                    return;
                }
                Thread.Sleep(1000);
            }
            Finish("再起動後の ptt-pad が見つかりません。USB をつなぎ直してください。それでも出ないときは、BOOTSEL ボタンを押しながらつないで、UF2 を書き込み直してください。");
        }

        private void Finish(string? error, string? okMessage = null)
        {
            Ui(() =>
            {
                _done = true;
                Hide();
                MessageBox.Show(this, error ?? okMessage ?? "", "ptt-pad", MessageBoxButtons.OK,
                    error == null ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                Close();
            });
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_done) e.Cancel = true; // 作業中は閉じさせない（中止ボタンを使う）
            base.OnFormClosing(e);
        }
    }
}
