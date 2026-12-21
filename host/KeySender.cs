using System;
using System.Runtime.InteropServices;

namespace PttPad;

/// <summary>SendInput でショートカットキーを送る（Win+H、Esc、Win+Alt+K）。</summary>
internal static class KeySender
{
    private const ushort VK_LWIN = 0x5B, VK_MENU = 0x12, VK_ESCAPE = 0x1B, VK_H = 0x48, VK_K = 0x4B;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 1, KEYEVENTF_KEYUP = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion u; }

    /// <summary>true の間は、実際にはキーを送らない（設定画面のシミュレーション用）。</summary>
    public static volatile bool DryRun;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint n, INPUT[] inputs, int size);

    /// <summary>Win+H（音声入力の開く／止める／再開）。</summary>
    public static bool WinH() => Chord(VK_LWIN, VK_H);

    /// <summary>Esc（フォーカスのある窓に届く）。</summary>
    public static bool Esc() => Chord(VK_ESCAPE);

    /// <summary>Win+Alt+K（Windows 11 の通話ミュート切り替え）。</summary>
    public static bool WinAltK() => Chord(VK_LWIN, VK_MENU, VK_K);

    private static INPUT Key(ushort vk, bool up)
    {
        var flags = up ? KEYEVENTF_KEYUP : 0u;
        if (vk == VK_LWIN) flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } } };
    }

    /// <summary>キーを順に押して、逆順に離す。送れたら true。</summary>
    private static bool Chord(params ushort[] keys)
    {
        if (DryRun)
        {
            Log.Info("（模擬）キー送信はしません");
            return true;
        }
        var list = new INPUT[keys.Length * 2];
        for (var i = 0; i < keys.Length; i++)
        {
            list[i] = Key(keys[i], false);
            list[list.Length - 1 - i] = Key(keys[i], true);
        }
        var sent = SendInput((uint)list.Length, list, Marshal.SizeOf<INPUT>());
        if (sent != list.Length)
        {
            Log.Info($"SendInput が一部しか通りませんでした ({sent}/{list.Length}, Win32 エラー {Marshal.GetLastWin32Error()})");
            return false;
        }
        return true;
    }
}
