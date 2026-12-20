using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace PttPad;

/// <summary>
/// 音声入力（Win+H）診断の補助: Win32 で全ウィンドウ（隠れたものも）を挙げる／ウィンドウの出入りのイベントを記録する。
/// どちらも読むだけ。名前（タイトル）は raw でなければ文字数だけ。
/// </summary>
internal static class VoiceTypingWin32
{
    // ---- Win32 ----
    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] private static extern bool GetWindowBand(IntPtr h, out uint band); // 非公開 API。無ければ取れない
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc cb, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG m, IntPtr h, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG m);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjectsEx(uint n, IntPtr[]? handles, uint ms, uint mask, uint flags);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    private const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
    private const uint GW_OWNER = 4;
    private const int DWMWA_CLOAKED = 14;
    private const uint WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
    private const uint QS_ALLINPUT = 0x4FF, PM_REMOVE = 1, MWMO_INPUTAVAILABLE = 4;
    private const int MaxWindows = 2500;

    private static readonly Dictionary<uint, string> ProcNames = new();

    private static string ProcName(uint pid)
    {
        lock (ProcNames)
        {
            if (ProcNames.TryGetValue(pid, out var n)) return n;
            try { n = Process.GetProcessById((int)pid).ProcessName; } catch { n = "?"; }
            ProcNames[pid] = n;
            return n;
        }
    }

    private static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(128);
        return GetClassNameW(h, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    private static string TitleOf(IntPtr h)
    {
        var sb = new StringBuilder(256);
        try { return GetWindowTextW(h, sb, sb.Capacity) > 0 ? sb.ToString() : ""; } catch { return ""; }
    }

    private static string Shown(string title, bool raw) =>
        title.Length == 0 ? "なし" : raw ? $"\"{Trunc(title, 60)}\"" : $"<{title.Length}文字>";

    private static string Trunc(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s.Substring(0, max) + "…";
    }

    /// <summary>1 つのウィンドウの様子を 1 行で。</summary>
    private static string Describe(IntPtr h, bool raw)
    {
        GetWindowThreadProcessId(h, out var pid);
        var vis = IsWindowVisible(h);
        var iconic = IsIconic(h);
        GetWindowRect(h, out var r);
        var style = (long)GetWindowLongPtrW(h, GWL_STYLE);
        var ex = (long)GetWindowLongPtrW(h, GWL_EXSTYLE);
        var cloaked = 0;
        try { DwmGetWindowAttribute(h, DWMWA_CLOAKED, out cloaked, 4); } catch { }
        var band = "?";
        try { if (GetWindowBand(h, out var b)) band = b.ToString(); } catch { }
        var owner = GetWindow(h, GW_OWNER);
        return $"hwnd=0x{h.ToInt64():X} process={ProcName(pid)}({pid}) class=\"{Trunc(ClassOf(h), 50)}\" title={Shown(TitleOf(h), raw)} "
             + $"visible={vis}{(iconic ? " iconic" : "")} cloaked={cloaked} rect=({r.L},{r.T})-({r.R},{r.B}) size={r.R - r.L}x{r.B - r.T} "
             + $"style=0x{style:X} exstyle=0x{ex:X} band={band}{(owner != IntPtr.Zero ? $" owner=0x{owner.ToInt64():X}" : "")}";
    }

    private static bool IsCandidateProcess(uint pid) => VoiceTypingDiagnostics.IsHostProcess(ProcName(pid));

    private static List<IntPtr> AllWindows()
    {
        var list = new List<IntPtr>();
        EnumWindows((h, _) => { if (list.Count < MaxWindows) list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    /// <summary>Win32 で全トップレベルウィンドウ（隠れたものも）を挙げ、候補（TextInputHost 等のプロセス）は子ウィンドウと UIA の中身も書く。</summary>
    public static void Snapshot(StringBuilder sb, bool raw)
    {
        var all = AllWindows();
        sb.AppendLine();
        sb.AppendLine($"## Win32: 全トップレベルウィンドウ（隠れたものも。{all.Count} 個。★ = 候補プロセス）");
        var cands = new List<IntPtr>();
        foreach (var h in all)
        {
            GetWindowThreadProcessId(h, out var pid);
            var cand = IsCandidateProcess(pid);
            if (cand) cands.Add(h);
            // 候補プロセス以外は、見えているものだけ書く（隠れた無関係なウィンドウは数が多すぎる）
            if (!cand && !IsWindowVisible(h)) continue;
            sb.AppendLine($"  {(cand ? "★" : " ")} {Describe(h, raw)}");
        }
        sb.AppendLine($"# 候補プロセスのウィンドウ数: {cands.Count}（隠れた無関係なウィンドウは省略）");

        sb.AppendLine();
        sb.AppendLine("## 音声入力の小窓（子ウィンドウまで）と、録音デバイスのオーディオセッション");
        PopupChildren(sb, "TextInputHost", "Xaml_WindowedPopupClass", raw);
        sb.Append(VoiceAudio.Describe("TextInputHost"));

        foreach (var h in cands)
        {
            sb.AppendLine();
            sb.AppendLine($"### Win32 候補 0x{h.ToInt64():X}");
            var kids = new List<IntPtr>();
            EnumChildWindows(h, (c, _) => { if (kids.Count < 200) kids.Add(c); return true; }, IntPtr.Zero);
            sb.AppendLine($"# 子ウィンドウ: {kids.Count}");
            foreach (var c in kids) sb.AppendLine("    " + Describe(c, raw));
            try
            {
                var el = AutomationElement.FromHandle(h);
                var nodes = 0;
                VoiceTypingDiagnostics.Dump(el, 0, raw, sb, ref nodes);
                sb.AppendLine($"# UIA ノード数: {nodes}");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"# UIA 読み取り失敗: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }


    private static bool IsShown(IntPtr h)
    {
        if (!IsWindowVisible(h)) return false;
        var cloaked = 0;
        try { DwmGetWindowAttribute(h, DWMWA_CLOAKED, out cloaked, 4); } catch { }
        return cloaked == 0;
    }

    /// <summary>
    /// 候補プロセス（TextInputHost 等）のウィンドウの今の状態。全部 1 行ずつ書き、表示中（visible かつ cloak されていない）のものは UIA の中身も読む。
    /// </summary>
    public static void PanelState(StringBuilder sb, bool raw)
    {
        var n = 0;
        foreach (var h in AllWindows())
        {
            GetWindowThreadProcessId(h, out var pid);
            if (!IsCandidateProcess(pid)) continue;
            n++;
            var shown = IsShown(h);
            sb.AppendLine($"  {(shown ? "●表示中" : "○非表示")} {Describe(h, raw)}");
            if (!shown) continue;
            try
            {
                var nodes = 0;
                var inner = new StringBuilder();
                VoiceTypingDiagnostics.Dump(AutomationElement.FromHandle(h), 0, raw, inner, ref nodes, 400);
                foreach (var l in inner.ToString().Split('\n'))
                    if (l.Trim().Length > 0) sb.AppendLine("      " + l.TrimEnd('\r'));
            }
            catch (Exception ex)
            {
                sb.AppendLine($"      UIA 読み取り失敗: {ex.GetType().Name}");
            }
        }
        if (n == 0) sb.AppendLine("  候補プロセスのウィンドウなし");
        PopupChildren(sb, "TextInputHost", "Xaml_WindowedPopupClass", raw);
        sb.Append(VoiceAudio.Describe("TextInputHost"));
    }


    private static string ProcNameFresh(uint pid)
    {
        try { return Process.GetProcessById((int)pid).ProcessName; } catch { return "?"; }
    }

    /// <summary>
    /// 指定プロセスが持つ、指定クラスのウィンドウを、トップレベルの子孫まで含めて探す。
    /// 音声入力の小窓（Xaml_WindowedPopupClass）は explorer の ApplicationFrameWindow の子なので、EnumWindows だけでは出てこない。
    /// </summary>
    public static List<IntPtr> FindWindowsDeep(string process, string cls)
    {
        var res = new List<IntPtr>();
        var pidCache = new Dictionary<uint, bool>();
        bool Match(IntPtr h)
        {
            GetWindowThreadProcessId(h, out var pid);
            if (!pidCache.TryGetValue(pid, out var ok))
                pidCache[pid] = ok = string.Equals(ProcNameFresh(pid), process, StringComparison.OrdinalIgnoreCase);
            return ok && string.Equals(ClassOf(h), cls, StringComparison.Ordinal);
        }
        foreach (var top in AllWindows())
        {
            if (Match(top)) res.Add(top);
            EnumChildWindows(top, (c, _) => { if (res.Count < 100 && Match(c)) res.Add(c); return true; }, IntPtr.Zero);
        }
        return res;
    }

    /// <summary>
    /// 音声入力の小窓（TextInputHost の Xaml_WindowedPopupClass）の cloak 状態を、イベント（CLOAKED / UNCLOAKED / DESTROY）で追う。
    /// ウィンドウを列挙しても子ウィンドウが取れないため、イベント駆動にしている。
    /// コンストラクターを呼んだスレッドがメッセージループを回していること（UI スレッド、または Pump を呼ぶスレッド）。
    /// 起動時にすでに開いていたものは分からないので、「閉じている」とみなす（開閉のイベントで直る）。
    /// </summary>
    public sealed class PanelWatcher : IDisposable
    {
        private readonly string _process;
        private readonly string _cls;
        private readonly object _gate = new();
        private readonly Dictionary<IntPtr, bool> _cloaked = new(); // true = cloak されている（閉じている）
        private readonly List<IntPtr> _hooks = new();
        private readonly WinEventProc _proc; // GC されないよう保持

        public PanelWatcher(string process, string cls)
        {
            _process = process;
            _cls = cls;
            _proc = OnEvent;
            foreach (var h in FindWindowsDeep(process, cls)) _cloaked[h] = true;
            Hook(0x8001, 0x8001); // DESTROY
            Hook(0x8017, 0x8018); // CLOAKED, UNCLOAKED
        }

        private void Hook(uint min, uint max)
        {
            var h = SetWinEventHook(min, max, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT);
            if (h != IntPtr.Zero) _hooks.Add(h);
        }

        private void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            try
            {
                if (idObject != 0 || hwnd == IntPtr.Zero) return;
                if (evt == 0x8001)
                {
                    lock (_gate) _cloaked.Remove(hwnd);
                    return;
                }
                bool known;
                lock (_gate) known = _cloaked.ContainsKey(hwnd);
                if (!known)
                {
                    if (!string.Equals(ClassOf(hwnd), _cls, StringComparison.Ordinal)) return;
                    GetWindowThreadProcessId(hwnd, out var pid);
                    if (!string.Equals(ProcNameFresh(pid), _process, StringComparison.OrdinalIgnoreCase)) return;
                }
                lock (_gate) _cloaked[hwnd] = evt == 0x8017;
            }
            catch
            {
                // 読めなければ飛ばす
            }
        }

        /// <summary>小窓のどれかが cloak されていない（= 音声入力のパネルが開いている）か。</summary>
        public bool IsOpen
        {
            get
            {
                lock (_gate)
                {
                    List<IntPtr>? dead = null;
                    var open = false;
                    foreach (var kv in _cloaked)
                    {
                        if (!IsWindow(kv.Key)) { (dead ??= new()).Add(kv.Key); continue; }
                        if (!kv.Value) open = true;
                    }
                    if (dead != null) foreach (var d in dead) _cloaked.Remove(d);
                    return open;
                }
            }
        }

        /// <summary>診断用: 追っている小窓の一覧。</summary>
        public string Describe()
        {
            var sb = new StringBuilder();
            lock (_gate)
            {
                sb.AppendLine($"  追っている小窓（{_process} / {_cls}）: {_cloaked.Count} 個");
                foreach (var kv in _cloaked)
                {
                    GetWindowRect(kv.Key, out var r);
                    sb.AppendLine($"    hwnd=0x{kv.Key.ToInt64():X} {(kv.Value ? "cloaked(閉)" : "UNCLOAKED(開)")} size={r.R - r.L}x{r.B - r.T}");
                }
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            foreach (var h in _hooks) UnhookWinEvent(h);
            _hooks.Clear();
        }
    }

    /// <summary>診断用: 子ウィンドウまで含めて、小窓（TextInputHost の Xaml_WindowedPopupClass）を今の cloak 状態つきで書く。</summary>
    public static void PopupChildren(StringBuilder sb, string process, string cls, bool raw)
    {
        var wins = FindWindowsDeep(process, cls);
        sb.AppendLine($"  小窓（子ウィンドウまで検索。{process} / {cls}）: {wins.Count} 個");
        foreach (var h in wins) sb.AppendLine("    " + Describe(h, raw));
    }

    private static readonly bool[] KeyPrev = new bool[1];

    /// <summary>Enter キーが「今、押された」（離している→押している）かどうか。Enter 以外のキーは見ない。</summary>
    public static bool EnterPressedEdge()
    {
        var down = (GetAsyncKeyState(0x0D) & 0x8000) != 0;
        var edge = down && !KeyPrev[0];
        KeyPrev[0] = down;
        return edge;
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

    /// <summary>候補プロセスのウィンドウだけを短く（変化の確認用）。</summary>
    public static string CandidateSummary(bool raw)
    {
        var sb = new StringBuilder();
        var n = 0;
        foreach (var h in AllWindows())
        {
            GetWindowThreadProcessId(h, out var pid);
            if (!IsCandidateProcess(pid)) continue;
            n++;
            sb.AppendLine("  [Win32] " + Describe(h, raw));
        }
        return $"  Win32 候補ウィンドウ数: {n}\n" + sb;
    }

    // ---- 出入りの記録 ----
    /// <summary>メッセージを処理しながら ms ミリ秒待つ（SetWinEventHook のコールバックを受けるため）。</summary>
    public static void Pump(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (true)
        {
            while (PeekMessageW(out var m, IntPtr.Zero, 0, 0, PM_REMOVE))
            {
                TranslateMessage(ref m);
                DispatchMessageW(ref m);
            }
            var left = end - Environment.TickCount64;
            if (left <= 0) break;
            MsgWaitForMultipleObjectsEx(0, null, (uint)Math.Min(left, 200), QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        }
    }

    /// <summary>ウィンドウの作成・破棄・表示・非表示・フォーカス・前面化と、UIA のフォーカス変化を時刻付きで溜める。</summary>
    public sealed class EventWatcher : IDisposable
    {
        private readonly bool _raw;
        private readonly object _gate = new();
        private readonly List<string> _lines = new();
        private readonly List<IntPtr> _hooks = new();
        private readonly WinEventProc _proc; // GC されないよう保持
        private readonly AutomationFocusChangedEventHandler _focusHandler;
        private int _total;
        private const int MaxEvents = 6000;

        public EventWatcher(bool raw)
        {
            _raw = raw;
            _proc = OnEvent;
            // 前面化 / オブジェクトの作成・破棄・表示・非表示 / フォーカス / cloak・uncloak
            Hook(0x0003, 0x0003);
            Hook(0x8000, 0x8003);
            Hook(0x8005, 0x8005);
            Hook(0x8017, 0x8018);
            _focusHandler = OnUiaFocus;
            try { Automation.AddAutomationFocusChangedEventHandler(_focusHandler); } catch { }
        }

        private void Hook(uint min, uint max)
        {
            var h = SetWinEventHook(min, max, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT);
            if (h != IntPtr.Zero) _hooks.Add(h);
        }

        private static string EventName(uint e) => e switch
        {
            0x0003 => "FOREGROUND",
            0x8000 => "CREATE",
            0x8001 => "DESTROY",
            0x8002 => "SHOW",
            0x8003 => "HIDE",
            0x8005 => "FOCUS",
            0x8017 => "CLOAKED",
            0x8018 => "UNCLOAKED",
            _ => "0x" + e.ToString("X"),
        };

        private void Add(string line)
        {
            lock (_gate)
            {
                if (_total++ < MaxEvents) _lines.Add($"{DateTime.Now:HH:mm:ss.fff} {line}");
            }
        }

        private void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            try
            {
                // 作成・破棄・表示・非表示は、ウィンドウ自体（OBJID_WINDOW = 0）だけを見る。中の部品は多すぎる
                if ((evt >= 0x8000 && evt <= 0x8003) && idObject != 0) return;
                if (hwnd == IntPtr.Zero) { Add($"{EventName(evt)} hwnd=なし object={idObject}"); return; }
                GetWindowThreadProcessId(hwnd, out var pid);
                var proc = ProcName(pid);
                var cand = IsCandidateProcess(pid);
                // 候補プロセス以外でも、トップレベルのウィンドウの表示・前面化は記録する（クラス名と大きさ付き）
                GetWindowRect(hwnd, out var r);
                Add($"{(cand ? "★" : " ")}{EventName(evt)} hwnd=0x{hwnd.ToInt64():X} process={proc} class=\"{Trunc(ClassOf(hwnd), 50)}\" "
                    + $"title={Shown(TitleOf(hwnd), _raw)} visible={IsWindowVisible(hwnd)} size={r.R - r.L}x{r.B - r.T}"
                    + (idObject != 0 ? $" object={idObject}" : ""));
            }
            catch
            {
                // 読めなければ飛ばす
            }
        }

        private void OnUiaFocus(object sender, AutomationFocusChangedEventArgs e)
        {
            try
            {
                var el = sender as AutomationElement;
                if (el == null) return;
                var info = el.Current;
                var type = info.ControlType.ProgrammaticName.Replace("ControlType.", "");
                var buttonLike = info.ControlType == ControlType.Button || info.ControlType == ControlType.CheckBox
                    || info.ControlType == ControlType.MenuItem || info.ControlType == ControlType.RadioButton;
                var name = info.Name ?? "";
                var shown = _raw || buttonLike ? $"\"{Trunc(name, 60)}\"" : (name.Length == 0 ? "なし" : $"<{name.Length}文字>");
                var line = $"UIA-FOCUS process={ProcName((uint)info.ProcessId)} {type} name={shown} id=\"{Trunc(info.AutomationId ?? "", 40)}\" class=\"{Trunc(info.ClassName ?? "", 40)}\"";
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp))
                    line += $" toggle={((TogglePattern)tp).Current.ToggleState}";
                Add(line);
            }
            catch
            {
                // 読めなければ飛ばす
            }
        }

        /// <summary>溜まった分を取り出す。</summary>
        public string Drain()
        {
            lock (_gate)
            {
                var sb = new StringBuilder();
                foreach (var l in _lines) sb.AppendLine("  " + l);
                if (_total > MaxEvents) sb.AppendLine($"  …（多すぎるため {MaxEvents} 件で打ち切り。合計 {_total} 件）");
                _lines.Clear();
                return sb.ToString();
            }
        }

        public void Dispose()
        {
            try { Automation.RemoveAutomationFocusChangedEventHandler(_focusHandler); } catch { }
            foreach (var h in _hooks) UnhookWinEvent(h);
            _hooks.Clear();
        }
    }
}
