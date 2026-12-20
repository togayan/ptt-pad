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

    /// <summary>Teams の「話せる」状態を表示するキー (1〜4。前面から見て左から数える)。既定は右端のキー 4。</summary>
    public int TeamsKey { get; set; } = 4;

    /// <summary>
    /// Win+H（Windows の音声入力）に使うキー (1〜4。前面から見て左から数える。0 = 使わない)。既定は 3。
    /// ランプは「聞き取り中なら点灯」、キーはその逆（開く／止める／再開）。TeamsKey と同じキーは指定できない。
    /// </summary>
    public int VoiceKey { get; set; } = 3;

    /// <summary>音声入力が開いたまま止まっているとき、この秒数で PttPad が自動で閉じる（0 = 閉じない）。</summary>
    public int VoiceAutoCloseSeconds { get; set; } = 30;

    /// <summary>音声入力の小窓を持つプロセス名とウィンドウのクラス名、小窓とみなす最大の大きさ（診断で見つかった値）。</summary>
    public string VoiceHostProcess { get; set; } = "TextInputHost";
    public string VoiceWindowClass { get; set; } = "Xaml_WindowedPopupClass";
    public int VoiceWindowMaxWidth { get; set; } = 400;
    public int VoiceWindowMaxHeight { get; set; } = 250;

    /// <summary>小窓の中から「マイクのボタン」を選ぶ名前（正規表現）と、除外する名前。</summary>
    public string VoiceMicButtonPattern { get; set; } = @"マイク|mic|音声|voice|dictat|聞き取|listen";
    public string VoiceMicExcludePattern { get; set; } = @"^ok$|はい|いいえ|提供|contribute|閉じる|close|設定|setting|ヒント|tip";

    /// <summary>マイクのボタンの名前で「聞き取り中」／「止まっている」と判断する語（正規表現）。トグル状態が読めればそちらを優先する。</summary>
    public string VoiceListeningPattern { get; set; } = @"聞き取り中|listening|停止|stop";
    public string VoiceStoppedPattern { get; set; } = @"開始|start|クリック|click|tap|話す|talk|再開|resume";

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
        if (cfg.TeamsKey < 1 || cfg.TeamsKey > 4) cfg.TeamsKey = 4;
        if (cfg.VoiceKey < 0 || cfg.VoiceKey > 4) cfg.VoiceKey = 3;
        if (cfg.VoiceKey == cfg.TeamsKey && cfg.VoiceKey != 0)
        {
            Log.Info("VoiceKey が TeamsKey と同じなので、音声入力のキーは使いません");
            cfg.VoiceKey = 0;
        }
        if (cfg.VoiceAutoCloseSeconds < 0) cfg.VoiceAutoCloseSeconds = 0;
        if (cfg.ResendIntervalMs < 200) cfg.ResendIntervalMs = 200;
        return cfg;
    }
}
