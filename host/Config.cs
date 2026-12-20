using System;
using System.IO;
using System.Text.Json;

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

    // ---- キーの役目（1〜4。前面から見て左から数える。0 = 使わない。同じキーを 2 つの役目には使えない） ----

    /// <summary>モード切替（通常 ⇔ 発表）のキー。発表モードの間、ランプが点灯する。既定は 1。</summary>
    public int ModeKey { get; set; } = 1;

    /// <summary>
    /// Teams のマイクのキー（両モード共通）。既定は 2。
    /// ミュート中に押す = 押している間だけ話せる／話せる状態で押す = ミュート／押したまま VoiceKey のキーを押す = 固定（離しても話せたまま）。
    /// </summary>
    public int TeamsKey { get; set; } = 2;

    /// <summary>
    /// 通常モードでは Win+H（Windows の音声入力）、発表モードではレーザーポインターのキー。既定は 3。
    /// 音声入力のランプは「聞き取り中なら点灯」、キーはその逆（開く／閉じる／再開）。
    /// </summary>
    public int VoiceKey { get; set; } = 3;

    /// <summary>発表モードでペン ⇔ 矢印のキー（通常モードでは何もしない）。既定は 4。</summary>
    public int PenKey { get; set; } = 4;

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
            var path = Path.Combine(AppContext.BaseDirectory, "ptt-pad.json");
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
        if (cfg.PollIntervalMs < 100) cfg.PollIntervalMs = 100;
        cfg.ModeKey = Math.Clamp(cfg.ModeKey, 0, 4);
        cfg.TeamsKey = Math.Clamp(cfg.TeamsKey, 0, 4);
        cfg.VoiceKey = Math.Clamp(cfg.VoiceKey, 0, 4);
        cfg.PenKey = Math.Clamp(cfg.PenKey, 0, 4);
        var used = new[] { cfg.ModeKey, cfg.TeamsKey, cfg.VoiceKey, cfg.PenKey };
        for (var i = 0; i < used.Length; i++)
            for (var j = i + 1; j < used.Length; j++)
                if (used[i] != 0 && used[i] == used[j])
                {
                    Log.Info("キーの役目が重なっているので、既定の割り当て（モード 1 / Teams 2 / 音声・レーザー 3 / ペン 4）にします");
                    cfg.ModeKey = 1; cfg.TeamsKey = 2; cfg.VoiceKey = 3; cfg.PenKey = 4;
                    i = used.Length; // 外側も抜ける
                    break;
                }
        if (cfg.VoiceAutoCloseSeconds < 0) cfg.VoiceAutoCloseSeconds = 0;
        if (cfg.ResendIntervalMs < 200) cfg.ResendIntervalMs = 200;
        return cfg;
    }
}
