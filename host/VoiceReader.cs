using System;
using System.Text;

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
/// 開いているか: TextInputHost の小窓（Xaml_WindowedPopupClass）が cloak されていないか（イベントで追う PanelWatcher）。
/// 聞き取り中か: 既定の録音デバイスで、TextInputHost のオーディオセッションが Active か（WASAPI）。
/// マイクのボタンは UI Automation では読めなかったので使わない。
/// </summary>
internal sealed class VoiceReader
{
    private readonly Config _cfg;
    private readonly VoiceTypingWin32.PanelWatcher _watcher;

    public VoiceReader(Config cfg, VoiceTypingWin32.PanelWatcher watcher)
    {
        _cfg = cfg;
        _watcher = watcher;
    }

    public VoiceState Read()
    {
        var listening = VoiceAudio.Read(_cfg.VoiceHostProcess, out var audio);
        var open = _watcher.IsOpen || listening == true; // 聞き取り中なら、イベントを取り逃していても開いている
        if (!open) return new VoiceState(false, null, "パネルなし");
        return new VoiceState(true, listening, audio);
    }

    /// <summary>診断用: 小窓の cloak 状態、オーディオセッション、判定結果。</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        sb.Append(_watcher.Describe());
        sb.Append(VoiceAudio.Describe(_cfg.VoiceHostProcess));
        var st = Read();
        sb.AppendLine($"  判定: パネル={(st.PanelOpen ? "開" : "閉")} 聞き取り={(st.Listening == null ? "不明" : st.Listening == true ? "中" : "止まっている")}  {st.Detail}");
        return sb.ToString();
    }
}
