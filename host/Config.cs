using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PttPad;

/// <summary>設定。exe と同じフォルダの ptt-pad.json があれば上書きする（無くても動く）。</summary>
internal sealed class Config
{
    /// <summary>Teams のプロセス名（拡張子なし）。新しい Teams は ms-teams、クラシックは Teams。</summary>
    public string[] ProcessNames { get; set; } = { "ms-teams", "Teams" };

    /// <summary>ポーリング間隔 (ms)。</summary>
    public int PollIntervalMs { get; set; } = 300;

    /// <summary>状態が変わらなくても、この間隔 (ms) で現在の状態を LED に再送する（ボタン直後のズレの答え合わせ）。</summary>
    public int ResendIntervalMs { get; set; } = 1000;

    /// <summary>
    /// 「いまミュート中」を示すボタン名（正規表現、大文字小文字無視）。
    /// 例: ボタンが「ミュート解除」「Unmute」なら今はミュート中。先に判定する。
    /// </summary>
    public string MutedButtonPattern { get; set; } = @"unmute|ミュート\s*解除|ミュートを解除|マイク.*オン";

    /// <summary>「いまミュート解除中」を示すボタン名（正規表現）。「ミュート」「Mute」など。</summary>
    public string UnmutedButtonPattern { get; set; } = @"mute|ミュート|マイク.*オフ";

    /// <summary>候補から外す語（全員をミュート、通知のミュート、など別機能のボタン）。</summary>
    public string ExcludePattern { get; set; } = @"mute all|everyone|participants|notification|speaker|camera|video|全員|参加者|通知|スピーカー|カメラ|ビデオ";

    // ---- キーの役目 ----

    /// <summary>
    /// キー 1〜4（前面から見て左から）の役目。"mode" = モード切替（通常 ⇔ 発表）、"teams" = Teams のマイク、
    /// "voice" = 音声入力 Win+H（発表モードではレーザー）、"pen" = ペン（発表モード）、"none" = 何もしない。
    /// 同じ役目を 2 つのキーには付けられない（重なったら後ろのキーを "none" にする）。
    /// </summary>
    public string[] KeyRoles { get; set; } = { "mode", "teams", "voice", "pen" };

    /// <summary>
    /// Teams の「固定」（Teams のキーを押したまま、このキーを押すと、離しても話せたまま）に使うキー。
    /// "right" = Teams のキーの右隣、"left" = 左隣、"none" = 固定しない。隣のキーに限る。
    /// </summary>
    public string TeamsLockKey { get; set; } = "right";

    public static readonly string[] RoleIds = { "none", "mode", "teams", "voice", "pen" };

    private int RoleKey(string role)
    {
        for (var i = 0; i < KeyRoles.Length && i < 4; i++)
            if (KeyRoles[i] == role) return i + 1;
        return 0;
    }

    [JsonIgnore] public int ModeKey => RoleKey("mode");
    [JsonIgnore] public int TeamsKey => RoleKey("teams");
    [JsonIgnore] public int VoiceKey => RoleKey("voice");
    [JsonIgnore] public int PenKey => RoleKey("pen");

    /// <summary>固定に使うキー (1〜4)。無ければ 0。</summary>
    [JsonIgnore]
    public int LockKey
    {
        get
        {
            var t = TeamsKey;
            if (t == 0) return 0;
            var k = TeamsLockKey == "right" ? t + 1 : TeamsLockKey == "left" ? t - 1 : 0;
            return k is >= 1 and <= 4 ? k : 0;
        }
    }

    /// <summary>値を正しい範囲に直す（キーの役目の長さ・重なり、固定の指定）。</summary>
    public void Normalize()
    {
        var roles = new string[4];
        for (var i = 0; i < 4; i++)
        {
            var r = i < (KeyRoles?.Length ?? 0) ? (KeyRoles![i] ?? "none").Trim().ToLowerInvariant() : "none";
            roles[i] = Array.IndexOf(RoleIds, r) >= 0 ? r : "none";
        }
        for (var i = 0; i < 4; i++)
            for (var j = i + 1; j < 4; j++)
                if (roles[i] != "none" && roles[i] == roles[j]) roles[j] = "none";
        KeyRoles = roles;
        var side = (TeamsLockKey ?? "right").Trim().ToLowerInvariant();
        TeamsLockKey = side is "right" or "left" or "none" ? side : "right";
        if (PollIntervalMs < 100) PollIntervalMs = 100;
        if (VoiceAutoCloseSeconds < 0) VoiceAutoCloseSeconds = 0;
        if (ResendIntervalMs < 200) ResendIntervalMs = 200;
    }

    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "ptt-pad.json");

    /// <summary>ptt-pad.json に書き出す。書けなければ例外。</summary>
    public void Save()
    {
        Normalize();
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        Log.Info("設定を保存しました");
    }

    /// <summary>設定ファイルを消して、既定値に戻す（このオブジェクトの中身も既定値にする）。</summary>
    public void ResetToDefaults()
    {
        try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch (Exception ex) { Log.Error("設定ファイルを消せません", ex); }
        CopyFrom(new Config());
        Log.Info("設定を既定値に戻しました");
    }

    /// <summary>他の Config の値を、このオブジェクトに写す（動いている常駐処理が持つオブジェクトを差し替えずに、設定を反映するため）。</summary>
    public void CopyFrom(Config other)
    {
        foreach (var prop in typeof(Config).GetProperties())
        {
            if (!prop.CanRead || !prop.CanWrite) continue;
            var v = prop.GetValue(other);
            if (v is Array arr) v = arr.Clone();
            prop.SetValue(this, v);
        }
        Normalize();
    }

    /// <summary>音声入力が開いたまま止まっているとき、この秒数で PttPad が自動で閉じる（0 = 閉じない）。</summary>
    public int VoiceAutoCloseSeconds { get; set; } = 30;

    /// <summary>音声入力の小窓を持つプロセス名とウィンドウのクラス名（診断で見つかった値）。聞き取り中かは、このプロセスのオーディオセッションで見る。</summary>
    public string VoiceHostProcess { get; set; } = "TextInputHost";
    public string VoiceWindowClass { get; set; } = "Xaml_WindowedPopupClass";

    /// <summary>VID/PID は firmware の src/main.rs と同じ。</summary>
    public ushort VendorId { get; set; } = 0x1209;
    public ushort ProductId { get; set; } = 0x0001;

    public static Config Load()
    {
        var cfg = new Config();
        try
        {
            var path = FilePath;
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<Config>(File.ReadAllText(path), new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
                if (loaded != null) cfg = loaded;
                Log.Info("設定ファイルを読み込みました");
            }
        }
        catch (Exception ex)
        {
            Log.Error("設定ファイルの読み込みに失敗（既定値を使います）", ex);
        }
        cfg.Normalize();
        return cfg;
    }
}
