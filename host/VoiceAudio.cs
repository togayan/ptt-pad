using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace PttPad;

/// <summary>
/// 音声入力が聞き取り中かを、既定のキャプチャ端末（録音デバイス）の WASAPI オーディオセッションで見る。
/// TextInputHost のセッションが Active なら聞き取り中、Inactive なら止まっている（閉じている）。
/// </summary>
internal static class VoiceAudio
{
    /// <summary>聞き取り中なら true、止まっている／セッションなしなら false、録音デバイスが読めなければ null。</summary>
    public static bool? Read(string process, out string detail)
    {
        try
        {
            var pids = new HashSet<int>();
            foreach (var p in Process.GetProcessesByName(process))
            {
                pids.Add(p.Id);
                p.Dispose();
            }
            using var en = new MMDeviceEnumerator();
            using var dev = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            var mgr = dev.AudioSessionManager;
            mgr.RefreshSessions();
            var sessions = mgr.Sessions;
            var any = false;
            for (var i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                if (!pids.Contains((int)s.GetProcessID)) continue;
                any = true;
                if (s.State == AudioSessionState.AudioSessionStateActive)
                {
                    detail = "オーディオ: Active";
                    return true;
                }
            }
            detail = any ? "オーディオ: Inactive" : "オーディオ: セッションなし";
            return false;
        }
        catch (Exception ex)
        {
            detail = $"オーディオ: 読めない ({ex.GetType().Name})";
            return null;
        }
    }

    /// <summary>診断用: 既定のキャプチャ端末の全セッション（プロセス名・pid・状態）。</summary>
    public static string Describe(string process)
    {
        var sb = new StringBuilder();
        try
        {
            using var en = new MMDeviceEnumerator();
            using var dev = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            var mgr = dev.AudioSessionManager;
            mgr.RefreshSessions();
            var sessions = mgr.Sessions;
            sb.AppendLine($"  録音デバイスのオーディオセッション: {sessions.Count} 個（既定の録音デバイス / Multimedia）");
            for (var i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                var pid = (int)s.GetProcessID;
                string name;
                try { name = pid == 0 ? "(システム)" : Process.GetProcessById(pid).ProcessName; } catch { name = "?"; }
                var mark = string.Equals(name, process, StringComparison.OrdinalIgnoreCase) ? "★" : " ";
                sb.AppendLine($"    {mark} process={name}({pid}) state={s.State}");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  オーディオセッションを読めません: {ex.GetType().Name}: {ex.Message}");
        }
        return sb.ToString();
    }
}
