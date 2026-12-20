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


    private static readonly string[][] GuidedSteps =
    {
        new[] { "メモ帳を前に出す", "メモ帳（など文字を入れられる窓）を前に出して、文字を入れる場所をクリックしてください。\n終わったら Enter。" },
        new[] { "Win+H で音声入力を開く", "Win+H を押して、音声入力のパネルを出してください。\nパネルが出たら（まだ話さない）Enter。" },
        new[] { "聞き取り中にする", "パネルのマイクが「聞き取り中」の表示になるまで待ってください（ならなければ、マイクを 1 回押す）。\n聞き取り中の表示になったら Enter。" },
        new[] { "話す", "短く話してください（例: 「あいうえお」）。文字が入るのを確認して、話し終わったら Enter。" },
        new[] { "黙って待つ", "何も話さずに 10 秒ほど待ってください。聞き取りが止まったら（または止まらなくても 10 秒たったら）Enter。" },
        new[] { "Win+H をもう一度押す", "Win+H をもう一度押してください（止まる／再開する）。\n押して、表示が変わったら Enter。" },
        new[] { "もう一度 Win+H を押す", "もう一度 Win+H を押してください。\n押して、表示が変わったら Enter。" },
        new[] { "Esc で閉じる", "Esc を押して、パネルを閉じてください。\n閉じたら Enter。" },
        new[] { "閉じた状態", "そのまま 3 秒ほど待ってから Enter（終了します）。" },
    };

    /// <summary>
    /// ガイド付きの診断: 手順を 1 つずつ案内し、Enter（またはボタン）のたびに時刻付きの印と、その時の TextInputHost 等の中身を記録する。
    /// イベント（SetWinEventHook・UIA フォーカス）は手順の間ずっと記録する。
    /// </summary>
    public static string RunGuided(string label, bool raw)
    {
        Directory.CreateDirectory(Log.Dir);
        var safeLabel = Regex.Replace(label, @"[^A-Za-z0-9_\-]", "_");
        var path = Path.Combine(Log.Dir, $"diagnose-voicetyping-guided-{DateTime.Now:yyyyMMdd-HHmmss}{(safeLabel.Length > 0 ? "-" + safeLabel : "")}.txt");
        var utf8 = new UTF8Encoding(true);

        var sb = new StringBuilder();
        sb.AppendLine("# ptt-pad 音声入力（Win+H）ガイド付き診断");
        sb.AppendLine($"# 時刻: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"# ラベル: {label}");
        sb.AppendLine($"# 名前の出力: {(raw ? "すべて (raw)" : "ボタン類のみ（他は文字数だけ）")}");
        sb.AppendLine($"# OS: {Environment.OSVersion.Version}  .NET: {Environment.Version}");
        sb.AppendLine("# 進め方: 案内のウィンドウの指示どおりに操作し、終わるたびに Enter（このツールは Enter キーが押されたかどうかだけを見ます）");
        sb.AppendLine();
        File.WriteAllText(path, sb.ToString(), utf8);

        var next = false;
        var abort = false;
        GuidedForm? form = null;
        var ready = new System.Threading.ManualResetEventSlim(false);
        var uiThread = new Thread(() =>
        {
            form = new GuidedForm(() => next = true, () => abort = true);
            form.HandleCreated += (_, _) => ready.Set();
            System.Windows.Forms.Application.Run(form);
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.IsBackground = true;
        uiThread.Start();
        ready.Wait(5000);

        void Append(string text) => File.AppendAllText(path, text, utf8);
        void SetStep(string title, string text)
        {
            try { form?.BeginInvoke(new Action(() => form.SetStep(title, text))); } catch { }
        }

        using (var watcher = new VoiceTypingWin32.EventWatcher(raw))
        {
            VoiceTypingWin32.EnterPressedEdge(); // 起動時に押されていた Enter を捨てる
            string? lastState = null;
            for (var i = 0; i < GuidedSteps.Length && !abort; i++)
            {
                var title = $"手順 {i + 1} / {GuidedSteps.Length}: {GuidedSteps[i][0]}";
                SetStep(title, GuidedSteps[i][1]);
                Append($"\n## 手順 {i + 1}: {GuidedSteps[i][0]}  （開始 {DateTime.Now:HH:mm:ss.fff}）\n");
                next = false;
                var lastPoll = Environment.TickCount64;
                var lastEnter = Environment.TickCount64;
                while (!next && !abort)
                {
                    VoiceTypingWin32.Pump(100);
                    var ev = watcher.Drain();
                    if (ev.Length > 0) Append(ev);
                    if (Environment.TickCount64 - lastPoll >= 1000)
                    {
                        lastPoll = Environment.TickCount64;
                        var st = new StringBuilder();
                        VoiceTypingWin32.PanelState(st, raw);
                        var s = st.ToString();
                        if (s != lastState)
                        {
                            Append($"  [{DateTime.Now:HH:mm:ss.fff}] 状態が変わった:\n{s}");
                            lastState = s;
                        }
                    }
                    if (VoiceTypingWin32.EnterPressedEdge() && Environment.TickCount64 - lastEnter > 400) next = true;
                }
                if (abort) break;
                var mark = new StringBuilder();
                mark.AppendLine($"  ▶ Enter {DateTime.Now:HH:mm:ss.fff}  手順 {i + 1}「{GuidedSteps[i][0]}」を終えた時点の状態:");
                var ev2 = watcher.Drain();
                if (ev2.Length > 0) mark.Append(ev2);
                VoiceTypingWin32.PanelState(mark, raw);
                Append(mark.ToString());
                lastState = null;
            }
            Append(abort ? $"\n## 中止 {DateTime.Now:HH:mm:ss}\n" : $"\n## 終了 {DateTime.Now:HH:mm:ss}\n");
        }

        try { form?.BeginInvoke(new Action(() => form.Close())); } catch { }
        Log.Info($"音声入力のガイド付き診断を書き出しました: {Path.GetFileName(path)}");
        return path;
    }


    private sealed record ProbeStep(string Title, string Text, string Action);

    private static readonly ProbeStep[] ProbeSteps =
    {
        new("メモ帳を前に出す", "メモ帳（など文字を入れられる窓）を前に出して、文字を入れる場所をクリックしてください。パネルは閉じた状態で。\nEnter で、閉じた状態を記録します。", ""),
        new("PttPad が Win+H を送る", "Enter を押すと、PttPad が Win+H を送ります（開いて聞き取りが始まるはず）。\nEnter のあと 2 秒待ってから状態を記録します。", "winh"),
        new("目で確認: 聞き取り中", "パネルが開いて、マイクが青（聞き取り中）か目で確認してください。\n（開いていなければそのまま Enter。「開かなかった」と記録されます）", ""),
        new("PttPad が Win+H をもう一度送る", "Enter を押すと、もう一度 Win+H を送ります（マイクが灰色（止まっている）になるはず）。", "winh"),
        new("目で確認: 止まっている", "マイクが薄い灰色（止まっている）か確認してください。パネル自体は開いたままのはず。", ""),
        new("PttPad が Win+H をもう一度送る", "Enter を押すと、Win+H を送ります（聞き取りが再開するはず）。", "winh"),
        new("PttPad が Esc を送る", "Enter を押すと、PttPad が Esc を送ります（パネルが閉じるはず。閉じなければ Esc が効かないということです）。", "esc"),
        new("閉じた状態", "パネルが閉じているか確認してください。Enter で終了します。", ""),
    };

    /// <summary>
    /// 確認用の診断: 3 つの状態（閉じている・聞き取り中・止まっている）で、小窓の cloak（開閉）と TextInputHost のオーディオセッション（聞き取り中か）を読めるかと、
    /// PttPad から SendInput で送った Win+H / Esc が実際に効くかを、手順ごとに記録する。
    /// </summary>
    public static string RunProbe(string label, bool raw)
    {
        Directory.CreateDirectory(Log.Dir);
        var safeLabel = Regex.Replace(label, @"[^A-Za-z0-9_\-]", "_");
        var path = Path.Combine(Log.Dir, $"diagnose-voicetyping-probe-{DateTime.Now:yyyyMMdd-HHmmss}{(safeLabel.Length > 0 ? "-" + safeLabel : "")}.txt");
        var utf8 = new UTF8Encoding(true);
        var cfg = Config.Load();
        using var panelWatcher = new VoiceTypingWin32.PanelWatcher(cfg.VoiceHostProcess, cfg.VoiceWindowClass);
        var reader = new VoiceReader(cfg, panelWatcher);

        var sb = new StringBuilder();
        sb.AppendLine("# ptt-pad 音声入力（Win+H）確認診断");
        sb.AppendLine($"# 時刻: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"# ラベル: {label}");
        sb.AppendLine($"# 名前の出力: {(raw ? "すべて (raw)" : "ボタン類のみ（他は文字数だけ）")}");
        sb.AppendLine($"# OS: {Environment.OSVersion.Version}  .NET: {Environment.Version}");
        sb.AppendLine("# 見るもの: (1) 3 状態で、小窓の cloak（開閉）と TextInputHost のオーディオセッション（聞き取り中か）が読めるか (2) PttPad から送った Win+H / Esc が効くか");
        sb.AppendLine("# 注意: PttPad が Win+H / Esc を実際に送ります。Enter キーが押されたかどうかも見ます。");
        sb.AppendLine();
        File.WriteAllText(path, sb.ToString(), utf8);

        var next = false;
        var abort = false;
        GuidedForm? form = null;
        var ready = new ManualResetEventSlim(false);
        var uiThread = new Thread(() =>
        {
            form = new GuidedForm(() => next = true, () => abort = true);
            form.HandleCreated += (_, _) => ready.Set();
            System.Windows.Forms.Application.Run(form);
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.IsBackground = true;
        uiThread.Start();
        ready.Wait(5000);

        void Append(string text) => File.AppendAllText(path, text, utf8);
        void SetStep(string title, string text)
        {
            try { form?.BeginInvoke(new Action(() => form.SetStep(title, text))); } catch { }
        }

        using (var watcher = new VoiceTypingWin32.EventWatcher(raw))
        {
            VoiceTypingWin32.EnterPressedEdge();
            for (var i = 0; i < ProbeSteps.Length && !abort; i++)
            {
                var st = ProbeSteps[i];
                SetStep($"手順 {i + 1} / {ProbeSteps.Length}: {st.Title}", st.Text);
                Append($"\n## 手順 {i + 1}: {st.Title}  （開始 {DateTime.Now:HH:mm:ss.fff}）\n");
                next = false;
                var started = Environment.TickCount64;
                while (!next && !abort)
                {
                    VoiceTypingWin32.Pump(100);
                    var ev = watcher.Drain();
                    if (ev.Length > 0) Append(ev);
                    if (VoiceTypingWin32.EnterPressedEdge() && Environment.TickCount64 - started > 400) next = true;
                }
                if (abort) break;

                var mark = new StringBuilder();
                mark.AppendLine($"  ▶ Enter {DateTime.Now:HH:mm:ss.fff}");
                if (st.Action.Length > 0)
                {
                    // Enter は前面の窓にも届くので、少し待ってから送る
                    VoiceTypingWin32.Pump(300);
                    var before = reader.Read();
                    var ok = st.Action == "winh" ? KeySender.WinH() : KeySender.Esc();
                    mark.AppendLine($"  送信: {(st.Action == "winh" ? "Win+H" : "Esc")}  SendInput={(ok ? "成功" : "失敗")}  送る前の状態: パネル={(before.PanelOpen ? "開" : "閉")}");
                    VoiceTypingWin32.Pump(2000);
                    var after = reader.Read();
                    mark.AppendLine($"  2 秒後: パネル={(after.PanelOpen ? "開" : "閉")} → {(before.PanelOpen != after.PanelOpen ? "開閉が変わった" : "開閉は変わらない")}");
                }
                var ev2 = watcher.Drain();
                if (ev2.Length > 0) mark.Append(ev2);
                mark.AppendLine("  開閉と聞き取りの読み取り:");
                mark.Append(reader.Describe());
                mark.AppendLine("  候補ウィンドウの状態:");
                VoiceTypingWin32.PanelState(mark, raw);
                Append(mark.ToString());
            }
            Append(abort ? $"\n## 中止 {DateTime.Now:HH:mm:ss}\n" : $"\n## 終了 {DateTime.Now:HH:mm:ss}\n");
        }

        try { form?.BeginInvoke(new Action(() => form.Close())); } catch { }
        Log.Info($"音声入力の確認診断を書き出しました: {Path.GetFileName(path)}");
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

    internal static void Dump(AutomationElement el, int depth, bool raw, StringBuilder sb, ref int nodes, int maxNodes = MaxNodes)
    {
        if (nodes >= maxNodes || depth > MaxDepth) return;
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
        line.Append(info.IsEnabled ? " enabled" : " disabled");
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
        while (child != null && nodes < maxNodes)
        {
            try
            {
                Dump(child, depth + 1, raw, sb, ref nodes, maxNodes);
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
