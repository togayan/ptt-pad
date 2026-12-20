using System;
using System.Threading;
using System.Windows.Forms;

namespace PttPad;

internal static class Program
{
    /// <summary>
    /// 使い方:
    ///   PttPad.exe                      タスクトレイに常駐して動く
    ///   PttPad.exe --bootsel [--yes]    ptt-pad を書き込みモード（UF2 ドライブが出る状態）で再起動する
    ///   PttPad.exe --diagnose [ラベル]  診断ファイルを 1 回書き出して終了（--raw で名前を全部出す）
    ///   PttPad.exe --diagnose-voicetyping [ラベル] [--probe | --guided | --watch 秒数] [--interval 秒] [--raw]
    ///                                   Windows の音声入力（Win+H）パネルの診断（読むだけ）
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var cfg = Config.Load();

        if (Array.IndexOf(args, "--bootsel") >= 0)
        {
            return TrayApp.RunBootsel(cfg, confirm: Array.IndexOf(args, "--yes") < 0);
        }

        if (Array.IndexOf(args, "--diagnose-voicetyping") >= 0)
        {
            return RunVoiceTyping(args);
        }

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

    private static int RunVoiceTyping(string[] args)
    {
        var i = Array.IndexOf(args, "--diagnose-voicetyping");
        var label = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : "";
        var raw = Array.IndexOf(args, "--raw") >= 0;
        var guided = Array.IndexOf(args, "--guided") >= 0;
        var probe = Array.IndexOf(args, "--probe") >= 0;
        if (guided || probe) ApplicationConfiguration.Initialize();
        var watch = IntArg(args, "--watch", 0, 0, 600);
        var interval = IntArg(args, "--interval", 2, 1, 60);

        string? path = null;
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { path = probe ? VoiceTypingDiagnostics.RunProbe(label, raw) : guided ? VoiceTypingDiagnostics.RunGuided(label, raw) : VoiceTypingDiagnostics.Run(label, raw, watch, interval); }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        t.Join();
        if (error != null)
        {
            Log.Error("音声入力の診断に失敗", error);
            MessageBox.Show("診断に失敗しました: " + error.GetType().Name, "ptt-pad");
            return 1;
        }
        MessageBox.Show("診断ファイルを書き出しました:\n" + path, "ptt-pad");
        return 0;
    }

    private static int IntArg(string[] args, string name, int def, int min, int max)
    {
        var i = Array.IndexOf(args, name);
        if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], out var v)) return def;
        return Math.Clamp(v, min, max);
    }
}
