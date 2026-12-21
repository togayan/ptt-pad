using System;
using Microsoft.Win32;

namespace PttPad;

/// <summary>Windows の起動時に PttPad を起動する設定（HKCU の Run。管理者権限は要らない）。</summary>
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PttPad";

    /// <summary>登録されているか。</summary>
    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue(ValueName) is string s && s.Length > 0;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>登録／解除する。失敗したら例外。</summary>
    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("実行ファイルの場所が分かりません");
            key.SetValue(ValueName, $"\"{exe}\"");
            Log.Info("Windows の起動時に起動する設定をオンにしました");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            Log.Info("Windows の起動時に起動する設定をオフにしました");
        }
    }
}
