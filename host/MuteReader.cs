using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace PttPad;

/// <summary>Teams の通話画面のミュートボタンを UI Automation で探し、いまミュート中かを返す。</summary>
internal sealed class MuteReader
{
    private readonly Config _cfg;
    private readonly Regex _muted;
    private readonly Regex _unmuted;
    private readonly Regex _exclude;

    public MuteReader(Config cfg)
    {
        _cfg = cfg;
        const RegexOptions o = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        _muted = new Regex(cfg.MutedButtonPattern, o);
        _unmuted = new Regex(cfg.UnmutedButtonPattern, o);
        _exclude = new Regex(cfg.ExcludePattern, o);
    }

    /// <summary>
    /// true = ミュート中, false = 解除中, null = ミュートボタンが見つからない（通話中ではない／読めない）。
    /// </summary>
    public bool? Read()
    {
        var windows = TeamsWindows.Find(_cfg.ProcessNames);
        bool? result = null;
        foreach (var hwnd in windows)
        {
            var state = ReadWindow(hwnd);
            if (state == null) continue;
            // 複数見つかったらミュート中を優先（ホットマイクの誤表示を避ける）
            if (state == true) return true;
            result = false;
        }
        return result;
    }

    /// <summary>名前から状態を判定する。判定できなければ null。</summary>
    public bool? Classify(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (_exclude.IsMatch(name)) return null;
        // 「Unmute」は「mute」を含むので、必ず先に判定する
        if (_muted.IsMatch(name)) return true;
        if (_unmuted.IsMatch(name)) return false;
        return null;
    }

    private bool? ReadWindow(IntPtr hwnd)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            var cond = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));

            var cr = new CacheRequest();
            cr.Add(AutomationElement.NameProperty);
            cr.Add(AutomationElement.IsOffscreenProperty);
            cr.TreeScope = TreeScope.Element;

            AutomationElementCollection found;
            using (cr.Activate())
            {
                found = root.FindAll(TreeScope.Descendants, cond);
            }

            bool? result = null;
            foreach (AutomationElement el in found)
            {
                if (el.Cached.IsOffscreen) continue;
                var s = Classify(el.Cached.Name);
                if (s == null) continue;
                if (s == true) return true;
                result = false;
            }
            return result;
        }
        catch (ElementNotAvailableException)
        {
            return null; // ウィンドウが閉じた
        }
        catch (Exception ex)
        {
            Log.Error("UIA の読み取りに失敗", ex);
            return null;
        }
    }
}
