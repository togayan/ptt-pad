using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace PttPad;

/// <summary>
/// 診断モード（Windows の音声入力 Win+H 用）: 音声入力パネルを UI Automation で見つけられるか、
/// 開いているか・聞き取り中かが読めるかを調べて、ファイルに書き出す。
/// 判定や操作はしない（読むだけ）。既定では、ボタン類以外の「名前」は文字数だけにする。
/// </summary>
internal static class VoiceTypingDiagnostics
{
    private const int MaxNodes = 1500;
    private const int MaxDepth = 40;

    // パネルが入っていそうなプロセス名（タイトルでの判定はしない。ブラウザ等を誤って拾うため）
    private static readonly Regex HostProcess = new(@"^(TextInputHost|ShellExperienceHost|SearchHost|StartMenuExperienceHost)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsHostProcess(string name) => HostProcess.IsMatch(name);

    /// <summary>診断を書き出して、ファイルのフルパスを返す。watchSeconds が 0 より大きければ、intervalSeconds ごとに続けて記録する。</summary>
    public static string Run(string label, bool raw, int watchSeconds, int intervalSeconds)
    {
        Directory.CreateDirectory(Log.Dir);
        var safeLabel = Regex.Replace(label, @"[^A-Za-z0-9_\-]", "_");
        var path = Path.Combine(Log.Dir, $"diagnose-voicetyping-{DateTime.Now:yyyyMMdd-HHmmss}{(safeLabel.Length > 0 ? "-" + safeLabel : "")}.txt");

        var sb = new StringBuilder();
        sb.AppendLine("# ptt-pad 音声入力（Win+H）診断");
        sb.AppendLine($"# 時刻: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"# ラベル: {label}");
        sb.AppendLine($"# 名前の出力: {(raw ? "すべて (raw)" : "ボタン類のみ（他は文字数だけ）")}");
        sb.AppendLine($"# OS: {Environment.OSVersion.Version}  .NET: {Environment.Version}");
        sb.AppendLine($"# 記録: {(watchSeconds > 0 ? $"{watchSeconds} 秒間、{intervalSeconds} 秒ごと" : "1 回だけ")}");
        sb.AppendLine();

        Snapshot(sb, raw, full: true);
        VoiceTypingWin32.Snapshot(sb, raw);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));

        if (watchSeconds > 0)
        {
            string? last = null;
            var end = DateTime.Now.AddSeconds(watchSeconds);
            var n = 0;
            File.AppendAllText(path, "\n## 記録の開始（ここからの出入りとフォーカス変化を時刻付きで書く）\n", new UTF8Encoding(true));
            using (var watcher = new VoiceTypingWin32.EventWatcher(raw))
            {
                while (DateTime.Now < end)
                {
                    VoiceTypingWin32.Pump(intervalSeconds * 1000);
                    n++;
                    var line = new StringBuilder();
                    line.AppendLine();
                    line.AppendLine($"## 記録 {n}  {DateTime.Now:HH:mm:ss}");
                    var events = watcher.Drain();
                    line.AppendLine(events.Length == 0 ? "  イベント: なし" : "  イベント:");
                    line.Append(events);
                    var summary = Summary() + VoiceTypingWin32.CandidateSummary(raw);
                    if (summary == last) line.AppendLine("  （ウィンドウ・ボタンの状態は前回と同じ）");
                    else line.Append(summary);
                    last = summary;
                    File.AppendAllText(path, line.ToString(), new UTF8Encoding(true));
                }
            }
            // 最後にもう一度、全体を書く
            var tail = new StringBuilder();
            tail.AppendLine();
            tail.AppendLine("## 終了時点の全体");
            Snapshot(tail, raw, full: true);
            VoiceTypingWin32.Snapshot(tail, raw);
            File.AppendAllText(path, tail.ToString(), new UTF8Encoding(true));
        }

        Log.Info($"音声入力の診断ファイルを書き出しました: {Path.GetFileName(path)}");
        return path;
    }

    private sealed record Win(AutomationElement El, string Process, string Cls, string Title, bool Offscreen, bool Candidate);

    private static List<Win> TopLevel()
    {
        var list = new List<Win>();
        var kids = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
        foreach (AutomationElement el in kids)
        {
            try
            {
                var info = el.Current;
                string proc;
                try { proc = Process.GetProcessById(info.ProcessId).ProcessName; } catch { proc = "?"; }
                var title = info.Name ?? "";
                var cls = info.ClassName ?? "";
                var cand = IsHostProcess(proc);
                list.Add(new Win(el, proc, cls, title, info.IsOffscreen, cand));
            }
            catch
            {
                // 消えたウィンドウは飛ばす
            }
        }
        return list;
    }

    private static void Snapshot(StringBuilder sb, bool raw, bool full)
    {
        var wins = TopLevel();

        sb.AppendLine("## トップレベルのウィンドウ一覧（名前は出さない。★ = パネルが入っていそうな候補）");
        foreach (var w in wins)
        {
            sb.AppendLine($"  {(w.Candidate ? "★" : " ")} process={w.Process} class=\"{Truncate(w.Cls, 50)}\" title={(w.Title.Length == 0 ? "なし" : $"<{w.Title.Length}文字>")}{(w.Offscreen ? " offscreen" : "")}");
        }

        var cands = wins.FindAll(w => w.Candidate);
        sb.AppendLine();
        sb.AppendLine($"## 候補ウィンドウ数: {cands.Count}");
        if (!full) return;
        var idx = 0;
        foreach (var w in cands)
        {
            idx++;
            sb.AppendLine();
            sb.AppendLine($"### 候補 {idx}: process={w.Process} class=\"{Truncate(w.Cls, 50)}\"{(w.Offscreen ? " offscreen" : "")}");
            try
            {
                var nodes = 0;
                Dump(w.El, 0, raw, sb, ref nodes);
                sb.AppendLine($"# ノード数: {nodes}{(nodes >= MaxNodes ? "（上限で打ち切り）" : "")}");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"# 読み取り失敗: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>候補ウィンドウの中の、ボタン類（名前・トグル状態・画面外か）だけを短くまとめる。変化の確認用。</summary>
    private static string Summary()
    {
        var sb = new StringBuilder();
        var cands = TopLevel().FindAll(w => w.Candidate);
        sb.AppendLine($"  候補ウィンドウ数: {cands.Count}");
        foreach (var w in cands)
        {
            sb.AppendLine($"  [{w.Process}] class=\"{Truncate(w.Cls, 50)}\"{(w.Offscreen ? " offscreen" : "")}");
            try
            {
                var all = w.El.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                var shown = 0;
                foreach (AutomationElement el in all)
                {
                    if (shown >= 60) { sb.AppendLine("    …（省略）"); break; }
                    var info = el.Current;
                    if (!IsButtonLike(info.ControlType)) continue;
                    shown++;
                    var line = $"    {TypeName(info.ControlType)} name=\"{Truncate(info.Name ?? "", 60)}\" id=\"{Truncate(info.AutomationId ?? "", 40)}\"";
                    if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp))
                        line += $" toggle={((TogglePattern)tp).Current.ToggleState}";
                    if (info.IsOffscreen) line += " offscreen";
                    if (!info.IsEnabled) line += " disabled";
                    sb.AppendLine(line);
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"    読み取り失敗: {ex.GetType().Name}");
            }
        }
        return sb.ToString();
    }

    private static bool IsButtonLike(ControlType t) =>
        t == ControlType.Button || t == ControlType.CheckBox || t == ControlType.MenuItem
        || t == ControlType.RadioButton || t == ControlType.SplitButton;

    private static string TypeName(ControlType t) => t.ProgrammaticName.Replace("ControlType.", "");

    internal static void Dump(AutomationElement el, int depth, bool raw, StringBuilder sb, ref int nodes)
    {
        if (nodes >= MaxNodes || depth > MaxDepth) return;
        nodes++;

        var info = el.Current;
        var buttonLike = IsButtonLike(info.ControlType);
        var name = info.Name ?? "";
        string shown;
        if (raw || buttonLike) shown = Truncate(name, 80);
        else shown = name.Length == 0 ? "" : $"<{name.Length}文字>";

        var line = new StringBuilder();
        line.Append(new string(' ', depth * 2));
        line.Append(TypeName(info.ControlType));
        if (shown.Length > 0) line.Append($" name=\"{shown}\"");
        if (!string.IsNullOrEmpty(info.AutomationId)) line.Append($" id=\"{Truncate(info.AutomationId, 60)}\"");
        if (!string.IsNullOrEmpty(info.ClassName)) line.Append($" class=\"{Truncate(info.ClassName, 40)}\"");
        if (info.IsOffscreen) line.Append(" offscreen");
        if (!info.IsEnabled) line.Append(" disabled");
        if (buttonLike || info.ControlType == ControlType.Window || info.ControlType == ControlType.Pane)
        {
            line.Append(" patterns=[" + SupportedPatterns(el) + "]");
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp))
                line.Append($" toggle={((TogglePattern)tp).Current.ToggleState}");
        }
        sb.AppendLine(line.ToString());

        AutomationElement? child;
        try { child = TreeWalker.RawViewWalker.GetFirstChild(el); }
        catch { return; }
        while (child != null && nodes < MaxNodes)
        {
            try
            {
                Dump(child, depth + 1, raw, sb, ref nodes);
                child = TreeWalker.RawViewWalker.GetNextSibling(child);
            }
            catch { break; }
        }
    }

    private static string SupportedPatterns(AutomationElement el)
    {
        var names = new List<string>();
        try
        {
            foreach (var p in el.GetSupportedPatterns())
                names.Add(p.ProgrammaticName.Replace("PatternIdentifiers.Pattern", "").Replace("Pattern", ""));
        }
        catch { }
        return string.Join(",", names);
    }

    private static string Truncate(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}
