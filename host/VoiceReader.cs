using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace PttPad;

/// <summary>音声入力（Win+H）の状態。Listening が null のときは「パネルは開いているが、聞き取り中かは読めない」。</summary>
internal readonly record struct VoiceState(bool PanelOpen, bool? Listening, string Detail)
{
    /// <summary>ランプとキーの扱い上の「聞き取り中」。読めないときは、パネルが開いていれば聞き取り中とみなす。</summary>
    public bool EffectiveListening => PanelOpen && (Listening ?? true);

    /// <summary>パネルは開いているが止まっている（読めたときだけ true）。</summary>
    public bool StoppedOpen => PanelOpen && Listening == false;
}

/// <summary>
/// 音声入力パネルの状態を読む。
/// 開いているか: TextInputHost の小窓（Xaml_WindowedPopupClass で小さいもの）が表示中か（Win32）。
/// 聞き取り中か: その小窓の中のマイクのボタンを UI Automation で読む（トグル状態 → 名前、の順で判断）。読めなければ null。
/// UIA を使うので MTA のスレッドから呼ぶこと。
/// </summary>
internal sealed class VoiceReader
{
    private readonly Config _cfg;
    private readonly Regex _mic;
    private readonly Regex _exclude;
    private readonly Regex _listening;
    private readonly Regex _stopped;

    public VoiceReader(Config cfg)
    {
        _cfg = cfg;
        const RegexOptions o = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        _mic = new Regex(cfg.VoiceMicButtonPattern, o);
        _exclude = new Regex(cfg.VoiceMicExcludePattern, o);
        _listening = new Regex(cfg.VoiceListeningPattern, o);
        _stopped = new Regex(cfg.VoiceStoppedPattern, o);
    }

    public VoiceState Read()
    {
        var wins = VoiceTypingWin32.FindShownPopups(_cfg.VoiceHostProcess, _cfg.VoiceWindowClass, _cfg.VoiceWindowMaxWidth, _cfg.VoiceWindowMaxHeight);
        if (wins.Count == 0) return new VoiceState(false, null, "パネルなし");

        foreach (var h in wins)
        {
            try
            {
                var buttons = AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                foreach (AutomationElement b in buttons)
                {
                    var info = b.Current;
                    var name = info.Name ?? "";
                    if (name.Length == 0 || _exclude.IsMatch(name) || !_mic.IsMatch(name)) continue;
                    bool? listening = null;
                    var how = "";
                    if (b.TryGetCurrentPattern(TogglePattern.Pattern, out var tp))
                    {
                        var st = ((TogglePattern)tp).Current.ToggleState;
                        if (st == ToggleState.On) { listening = true; how = "toggle=On"; }
                        else if (st == ToggleState.Off) { listening = false; how = "toggle=Off"; }
                    }
                    if (listening == null)
                    {
                        if (_stopped.IsMatch(name)) { listening = false; how = "名前(止まっている)"; }
                        else if (_listening.IsMatch(name)) { listening = true; how = "名前(聞き取り中)"; }
                    }
                    if (listening == null && !info.IsEnabled) { listening = false; how = "無効"; }
                    return new VoiceState(true, listening, $"マイク「{Trunc(name, 30)}」 {how}");
                }
            }
            catch
            {
                // 読めなければ次へ
            }
        }
        return new VoiceState(true, null, "パネルあり（マイクのボタンが読めない）");
    }

    /// <summary>診断用: 小窓の中のボタンを全部（名前・AutomationId・トグル・有効か）書く。</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        var wins = VoiceTypingWin32.FindShownPopups(_cfg.VoiceHostProcess, _cfg.VoiceWindowClass, _cfg.VoiceWindowMaxWidth, _cfg.VoiceWindowMaxHeight);
        sb.AppendLine($"  小窓（{_cfg.VoiceHostProcess} / {_cfg.VoiceWindowClass} / {_cfg.VoiceWindowMaxWidth}x{_cfg.VoiceWindowMaxHeight} 以下で表示中）: {wins.Count} 個");
        foreach (var h in wins)
        {
            try
            {
                var els = AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants, Condition.TrueCondition);
                var n = 0;
                foreach (AutomationElement e in els)
                {
                    if (n++ >= 80) { sb.AppendLine("    …（省略）"); break; }
                    var i = e.Current;
                    var type = i.ControlType.ProgrammaticName.Replace("ControlType.", "");
                    var line = $"    {type} name=\"{Trunc(i.Name ?? "", 60)}\" id=\"{Trunc(i.AutomationId ?? "", 40)}\" class=\"{Trunc(i.ClassName ?? "", 40)}\" {(i.IsEnabled ? "enabled" : "disabled")}";
                    if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var tp)) line += $" toggle={((TogglePattern)tp).Current.ToggleState}";
                    sb.AppendLine(line);
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"    読み取り失敗: {ex.GetType().Name}");
            }
        }
        var st = Read();
        sb.AppendLine($"  判定: パネル={(st.PanelOpen ? "開" : "閉")} 聞き取り={(st.Listening == null ? "不明" : st.Listening == true ? "中" : "止まっている")}  {st.Detail}");
        return sb.ToString();
    }

    private static string Trunc(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}
