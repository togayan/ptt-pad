using System;
using System.IO;

namespace PttPad;

/// <summary>ファームのバージョン（major.minor.patch）。</summary>
internal readonly record struct FwVersion(int Major, int Minor, int Patch) : IComparable<FwVersion>
{
    public int CompareTo(FwVersion o) => (Major, Minor, Patch).CompareTo((o.Major, o.Minor, o.Patch));
    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}

/// <summary>
/// PttPad に同梱したファーム（exe と同じフォルダの firmware\ptt-pad-app.bin）。
/// .bin の中に "PTTPADFW" + major + minor + patch + プロトコル版 の並びがあり、そこからバージョンを読む（ファーム側は mgmt.rs の FW_INFO）。
/// </summary>
internal sealed class FirmwareBundle
{
    public const string FileName = "ptt-pad-app.bin";
    public const string FirstFlashFileName = "ptt-pad-first-flash.uf2";

    public static string Dir => Path.Combine(AppContext.BaseDirectory, "firmware");

    public const string SignatureFileName = "ptt-pad-app.sig";

    public byte[] Image { get; }
    public FwVersion Version { get; }
    /// <summary>更新用の署名（ed25519、64 バイト）。無い・長さが違うときは null（その場合は送っても受け付けられない）。</summary>
    public byte[]? Signature { get; }

    private FirmwareBundle(byte[] image, FwVersion version, byte[]? signature)
    {
        Image = image;
        Version = version;
        Signature = signature;
    }

    /// <summary>同梱のファームを読む。無い・読めない・バージョンが見つからないときは null。</summary>
    public static FirmwareBundle? Load()
    {
        try
        {
            var path = Path.Combine(Dir, FileName);
            if (!File.Exists(path)) return null;
            var data = File.ReadAllBytes(path);
            var v = FindVersion(data);
            if (v == null) return null;
            byte[]? sig = null;
            var sigPath = Path.Combine(Dir, SignatureFileName);
            if (File.Exists(sigPath))
            {
                var b = File.ReadAllBytes(sigPath);
                if (b.Length == 64) sig = b;
            }
            return new FirmwareBundle(data, v.Value, sig);
        }
        catch (Exception ex)
        {
            Log.Error("同梱のファームを読めません", ex);
            return null;
        }
    }

    internal static FwVersion? FindVersion(byte[] data)
    {
        ReadOnlySpan<byte> magic = "PTTPADFW"u8;
        var span = new ReadOnlySpan<byte>(data);
        var i = span.IndexOf(magic);
        if (i < 0 || i + 11 > data.Length) return null;
        return new FwVersion(data[i + 8], data[i + 9], data[i + 10]);
    }

    /// <summary>CRC-32（zlib と同じ。ファーム側の確認と同じ値）。</summary>
    public static uint Crc32(byte[] data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
        }
        return ~c;
    }
}
