using System;
using System.Threading;
using System.Windows.Forms;

namespace PttPad;

internal static class Program
{
    /// <summary>
    /// 使い方:
    ///   PttPad.exe                      タスクトレイに常駐して動く
    ///   PttPad.exe --diagnose [ラベル]  診断ファイルを 1 回書き出して終了（--raw で名前を全部出す）
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var cfg = Config.Load();

        var diagIdx = Array.IndexOf(args, "--diagnose");
        if (diagIdx >= 0)
        {
            var label = diagIdx + 1 < args.Length && !args[diagIdx + 1].StartsWith("--") ? args[diagIdx + 1] : "";
            var raw = Array.IndexOf(args, "--raw") >= 0;
            // UIA は MTA のスレッドで呼ぶ
            string? path = null;
            Exception? error = null;
            var t = new Thread(() =>
            {
                try { path = Diagnostics.Run(cfg, label, raw); }
                catch (Exception ex) { error = ex; }
            });
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            t.Join();
            if (error != null)
            {
                Log.Error("診断に失敗", error);
                MessageBox.Show("診断に失敗しました: " + error.GetType().Name, "ptt-pad");
                return 1;
            }
            MessageBox.Show("診断ファイルを書き出しました:\n" + path, "ptt-pad");
            return 0;
        }

        using var mutex = new Mutex(true, "ptt-pad-daemon-single-instance", out var created);
        if (!created) return 0; // すでに起動中

        ApplicationConfiguration.Initialize();
        Log.Info("起動しました");
        Application.Run(new TrayApp(cfg));
        Log.Info("終了しました");
        return 0;
    }
}
