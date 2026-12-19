using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace PttPad;

/// <summary>
/// 診断モード: Teams の窓の UI Automation ツリーと、ミュートボタン候補の名前・状態をファイルに書き出す。
/// 既定では、会議名や参加者名などが混じらないよう、ボタン類以外の「名前」は書かない。
/// （raw にすると全部書く。共有する前に必ず中身を確認すること）
/// </summary>
internal static class Diagnostics
{
    private const int MaxNodes = 4000;
    private const int MaxDepth = 60;
    private static readonly Regex MicWords = new(@"mic|mute|マイク|ミュート", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>診断を書き出して、ファイルのフルパスを返す。</summary>
    public static string Run(Config cfg, string label, bool raw)
    {
        Directory.CreateDirectory(Log.Dir);
        var safeLabel = Regex.Replace(label, @"[^A-Za-z0-9_\-]", "_");
        var path = Path.Combine(Log.Dir, $"diagnose-{DateTime.Now:yyyyMMdd-HHmmss}{(safeLabel.Length > 0 ? "-" + safeLabel : "")}.txt");
        var reader = new MuteReader(cfg);
        var sb = new StringBuilder();

        sb.AppendLine("# ptt-pad 診断");
        sb.AppendLine($"# 時刻: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"# ラベル: {label}");
        sb.AppendLine($"# 名前の出力: {(raw ? "すべて (raw)" : "ボタン類のみ（他は伏せる）")}");
        sb.AppendLine($"# OS: {Environment.OSVersion.Version}  .NET: {Environment.Version}");
        sb.AppendLine($"# 判定パターン muted   : {cfg.MutedButtonPattern}");
        sb.AppendLine($"# 判定パターン unmuted : {cfg.UnmutedButtonPattern}");
        sb.AppendLine($"# 除外パターン         : {cfg.ExcludePattern}");
        sb.AppendLine();

        var windows = TeamsWindows.Find(cfg.ProcessNames);
        sb.AppendLine($"## Teams のウィンドウ数: {windows.Count}");
        var idx = 0;
        foreach (var hwnd in windows)
        {
            idx++;
            sb.AppendLine();
            sb.AppendLine($"### ウィンドウ {idx}");
            try
            {
                var root = AutomationElement.FromHandle(hwnd);
                var nodes = 0;
                var candidates = new List<string>();
                Dump(root, 0, raw, reader, sb, candidates, ref nodes);
                sb.AppendLine($"# ノード数: {nodes}{(nodes >= MaxNodes ? "（上限で打ち切り）" : "")}");
                sb.AppendLine("# ミュート候補:");
                if (candidates.Count == 0) sb.AppendLine("#   なし");
                foreach (var c in candidates) sb.AppendLine("#   " + c);
            }
            catch (Exception ex)
            {
                sb.AppendLine($"# 読み取り失敗: {ex.GetType().Name}: {ex.Message}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## タスクバー（マイク/ミュートに関係しそうな要素のみ）");
        try
        {
            DumpTaskbar(sb);
        }
        catch (Exception ex)
        {
            sb.AppendLine($"# 読み取り失敗: {ex.GetType().Name}: {ex.Message}");
        }

        sb.AppendLine();
        sb.AppendLine($"## 現在の判定結果: {Describe(reader.Read())}");

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        Log.Info($"診断ファイルを書き出しました: {Path.GetFileName(path)}");
        return path;
    }

    public static string Describe(bool? state) => state switch
    {
        true => "ミュート中",
        false => "ミュート解除中",
        _ => "ミュートボタンが見つからない（通話中ではない／読めない）",
    };

    private static void Dump(AutomationElement el, int depth, bool raw, MuteReader reader,
        StringBuilder sb, List<string> candidates, ref int nodes)
    {
        if (nodes >= MaxNodes || depth > MaxDepth) return;
        nodes++;

        var info = el.Current;
        var type = info.ControlType.ProgrammaticName.Replace("ControlType.", "");
        var isButtonLike = info.ControlType == ControlType.Button
            || info.ControlType == ControlType.CheckBox
            || info.ControlType == ControlType.MenuItem;

        var name = info.Name ?? "";
        string shownName;
        if (raw || isButtonLike) shownName = Truncate(name, 80);
        else shownName = name.Length == 0 ? "" : $"<{name.Length}文字>";

        var line = new StringBuilder();
        line.Append(new string(' ', depth * 2));
        line.Append(type);
        if (shownName.Length > 0) line.Append($" name=\"{shownName}\"");
        if (!string.IsNullOrEmpty(info.AutomationId)) line.Append($" id=\"{Truncate(info.AutomationId, 60)}\"");
        if (!string.IsNullOrEmpty(info.ClassName)) line.Append($" class=\"{Truncate(info.ClassName, 40)}\"");
        if (info.IsOffscreen) line.Append(" offscreen");
        if (!info.IsEnabled) line.Append(" disabled");

        if (isButtonLike)
        {
            line.Append(" patterns=[" + SupportedPatterns(el) + "]");
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp))
            {
                line.Append($" toggle={((TogglePattern)tp).Current.ToggleState}");
            }
            var s = reader.Classify(name);
            var micish = MicWords.IsMatch(name);
            if (s != null || micish)
            {
                var verdict = s == null ? "判定対象外" : s == true ? "→ミュート中と判定" : "→解除中と判定";
                line.Append($"   <== ミュート候補 {verdict}");
                candidates.Add($"{type} name=\"{Truncate(name, 80)}\" offscreen={info.IsOffscreen} {verdict}");
            }
        }
        sb.AppendLine(line.ToString());

        AutomationElement? child;
        try
        {
            child = TreeWalker.RawViewWalker.GetFirstChild(el);
        }
        catch
        {
            return;
        }
        while (child != null && nodes < MaxNodes)
        {
            try
            {
                Dump(child, depth + 1, raw, reader, sb, candidates, ref nodes);
                child = TreeWalker.RawViewWalker.GetNextSibling(child);
            }
            catch
            {
                break;
            }
        }
    }

    private static void DumpTaskbar(StringBuilder sb)
    {
        var found = 0;
        var tray = AutomationElement.RootElement.FindAll(TreeScope.Children,
            new PropertyCondition(AutomationElement.ClassNameProperty, "Shell_TrayWnd"));
        foreach (AutomationElement bar in tray)
        {
            var all = bar.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            foreach (AutomationElement el in all)
            {
                string name;
                try { name = el.Current.Name ?? ""; } catch { continue; }
                if (!MicWords.IsMatch(name)) continue;
                found++;
                var type = el.Current.ControlType.ProgrammaticName.Replace("ControlType.", "");
                var line = $"{type} name=\"{Truncate(name, 100)}\" class=\"{Truncate(el.Current.ClassName ?? "", 40)}\" offscreen={el.Current.IsOffscreen}";
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp))
                    line += $" toggle={((TogglePattern)tp).Current.ToggleState}";
                sb.AppendLine("  " + line);
            }
        }
        if (found == 0) sb.AppendLine("  マイク/ミュートに関係しそうな要素は見つからなかった（通話中でない、または UIA から見えない）");
    }

    private static string SupportedPatterns(AutomationElement el)
    {
        var names = new List<string>();
        try
        {
            foreach (var p in el.GetSupportedPatterns())
                names.Add(p.ProgrammaticName.Replace("PatternIdentifiers.Pattern", "").Replace("Pattern", ""));
        }
        catch
        {
            // 取れなければ空
        }
        return string.Join(",", names);
    }

    private static string Truncate(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}
