using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace PttPad;

/// <summary>「診断情報をコピー」で出す文章: バージョン、設定、今の状態、ログの最後の方。</summary>
internal static class DiagnosticsText
{
    public static string Build(TrayApp app)
    {
        var sb = new StringBuilder();
        var ver = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
        sb.AppendLine("# ptt-pad 診断情報");
        sb.AppendLine($"時刻: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"PttPad: {ver}");
        sb.AppendLine($"OS: {Environment.OSVersion.Version}  .NET: {Environment.Version}");
        sb.AppendLine($"Windows の起動時に起動: {(AutoStart.IsEnabled ? "オン" : "オフ")}");
        sb.AppendLine();

        var st = app.Status;
        sb.AppendLine("## 今の状態");
        sb.AppendLine($"パッド: {(st.Connected ? "つながっている" : "見つからない")}");
        sb.AppendLine($"モード: {(st.Presentation ? "発表" : "通常")}（スライドショー: {(st.SlideRunning ? "あり" : "なし")}）");
        sb.AppendLine($"Teams: {st.Teams}");
        sb.AppendLine($"音声入力: {st.Voice}");
        sb.AppendLine($"ファーム: {app.Fw.Text}");
        sb.AppendLine($"ランプ（キー1〜4）: {string.Join(", ", st.Leds)}（0 = 消灯, 1 = 点灯, 2 = ゆっくり点滅, 3 = 速い点滅）");
        sb.AppendLine();

        sb.AppendLine("## 設定");
        try
        {
            sb.AppendLine(JsonSerializer.Serialize(app.Config, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            sb.AppendLine($"（設定を書き出せません: {ex.GetType().Name}）");
        }
        sb.AppendLine();

        sb.AppendLine("## ログの最後の方");
        try
        {
            var path = Path.Combine(Log.Dir, "ptt-pad.log");
            if (File.Exists(path))
            {
                string[] lines;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                    lines = sr.ReadToEnd().Split('\n');
                foreach (var l in lines.Where(l => l.Trim().Length > 0).TakeLast(60)) sb.AppendLine(l.TrimEnd('\r'));
            }
            else sb.AppendLine("（ログなし）");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"（ログを読めません: {ex.GetType().Name}）");
        }
        return sb.ToString();
    }
}
