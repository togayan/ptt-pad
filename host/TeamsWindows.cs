using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PttPad;

/// <summary>Teams のプロセスが持つ、表示中のトップレベルウィンドウを列挙する。</summary>
internal static class TeamsWindows
{
    public static List<IntPtr> Find(string[] processNames)
    {
        var pids = new HashSet<uint>();
        foreach (var name in processNames)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    pids.Add((uint)p.Id);
                    p.Dispose();
                }
            }
            catch
            {
                // 取れなかったプロセスは無視
            }
        }

        var result = new List<IntPtr>();
        if (pids.Count == 0) return result;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!pids.Contains(pid)) return true;
            if (!GetWindowRect(hwnd, out var r)) return true;
            // 極小・ゼロサイズの補助ウィンドウは除く
            if (r.Right - r.Left < 100 || r.Bottom - r.Top < 100) return true;
            result.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
}
