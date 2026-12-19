using System;
using System.IO;

namespace PttPad;

/// <summary>ログと診断ファイルの置き場所、簡単なファイルログ。ウィンドウタイトルや会議名などは書かない。</summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static string Dir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ptt-pad");

    private static string LogPath => Path.Combine(Dir, "ptt-pad.log");

    public static void Info(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 512 * 1024)
                {
                    File.Move(LogPath, LogPath + ".old", true);
                }
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // ログに失敗しても本処理は止めない
        }
    }

    public static void Error(string what, Exception ex) => Info($"{what}: {ex.GetType().Name}: {ex.Message}");
}
