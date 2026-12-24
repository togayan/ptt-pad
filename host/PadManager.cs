using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PttPad;

/// <summary>ファームが答えた、バージョンなどの情報。</summary>
internal sealed record FwInfo(int Protocol, FwVersion Version, bool CanUpdate, bool KeySet, uint MaxSize, int SwapState);

/// <summary>
/// ptt-pad の管理用 HID（usage page 0xFF01, 64 バイト）。バージョンの確認と、新しいファームを送って入れ替える。
/// 手順は firmware/src/mgmt.rs の先頭の説明を参照（INFO / BEGIN / DATA / FINISH）。ストレージとしては見えず、ドライバーも要らない。
/// </summary>
internal sealed class PadManager : IDisposable
{
    private const ushort ManagementUsagePage = 0xFF01;
    private const int ReportLength = 64;
    private const int Block = 4096;
    private const int DataMax = 56;

    private readonly FileStream _fs;
    private readonly int _inLen;
    private readonly int _outLen;

    private PadManager(FileStream fs, int inLen, int outLen)
    {
        _fs = fs;
        _inLen = inLen;
        _outLen = outLen;
    }

    /// <summary>管理用のインターフェースを開く。無ければ null（古いファーム、または未接続）。</summary>
    public static PadManager? Open(Config cfg)
    {
        try
        {
            var fs = HidLed.OpenInterface(cfg.VendorId, cfg.ProductId, ManagementUsagePage, out var i, out var o);
            return fs == null ? null : new PadManager(fs, i, o);
        }
        catch (Exception ex)
        {
            Log.Error("管理用 HID を開けません", ex);
            return null;
        }
    }

    public void Dispose() => _fs.Dispose();

    /// <summary>コマンドを送り、同じ種類の返事を待つ（返事の 64 バイト）。時間内に来なければ null。</summary>
    private byte[]? Transact(byte[] cmd, int timeoutMs, bool expectReply = true)
    {
        var o = new byte[Math.Max(_outLen, ReportLength + 1)]; // 先頭はレポート ID (0)
        Array.Copy(cmd, 0, o, 1, Math.Min(cmd.Length, ReportLength));
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            _fs.WriteAsync(o, 0, _outLen > 0 ? _outLen : o.Length, cts.Token).GetAwaiter().GetResult();
            if (!expectReply) return null;
            var inb = new byte[Math.Max(_inLen, ReportLength + 1)];
            while (true)
            {
                var n = _fs.ReadAsync(inb, 0, _inLen > 0 ? _inLen : inb.Length, cts.Token).GetAwaiter().GetResult();
                if (n < ReportLength) return null;
                var r = new byte[ReportLength];
                Array.Copy(inb, 1, r, 0, ReportLength);
                if (r[0] == cmd[0]) return r; // 前の返事が残っていたら読み飛ばす
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("管理用 HID の通信でエラー", ex);
            return null;
        }
    }

    public FwInfo? GetInfo()
    {
        var r = Transact(new byte[] { 0x01 }, 1500);
        if (r == null || r[1] != 0) return null;
        return new FwInfo(r[2], new FwVersion(r[3], r[4], r[5]), (r[6] & 1) != 0, (r[6] & 2) != 0, BitConverter.ToUInt32(r, 7), r[11]);
    }

    public enum UpdateStep { Sending, Finishing }

    /// <summary>新しいファームを送って、入れ替えを予約する（成功すると、ptt-pad が再起動して入れ替える）。失敗したら理由を返す。</summary>
    public string? Update(byte[] image, byte[] signature, Action<UpdateStep, int> progress, CancellationToken ct)
    {
        // 4 バイトの倍数にそろえる（ファーム側の決まり）。足した 0xFF は、フラッシュの消した状態と同じ
        var padded = image;
        if (image.Length % 4 != 0)
        {
            padded = new byte[(image.Length + 3) / 4 * 4];
            Array.Fill(padded, (byte)0xFF);
            Array.Copy(image, padded, image.Length);
        }
        var size = (uint)padded.Length;
        var crc = FirmwareBundle.Crc32(padded);

        var begin = new byte[9];
        begin[0] = 0x10;
        BitConverter.GetBytes(size).CopyTo(begin, 1);
        BitConverter.GetBytes(crc).CopyTo(begin, 5);
        var r = Transact(begin, 3000);
        if (r == null) return "ptt-pad から返事がありません。";
        if (r[1] != 0) return Reason(r[1], "開始できません");

        uint off = 0;
        var pkt = new byte[ReportLength];
        while (off < size)
        {
            if (ct.IsCancellationRequested)
            {
                Transact(new byte[] { 0x13 }, 1000);
                return "中止しました。";
            }
            var len = (int)Math.Min(Math.Min(DataMax, size - off), Block - off % Block); // 4096 バイトの境界をまたがない
            Array.Clear(pkt);
            pkt[0] = 0x11;
            BitConverter.GetBytes(off).CopyTo(pkt, 1);
            pkt[5] = (byte)len;
            Array.Copy(padded, off, pkt, 6, len);
            off += (uint)len;
            // ブロック（4096 バイト）の終わりと、最後だけ、返事を待つ
            var wait = off % Block == 0 || off == size;
            r = Transact(pkt, wait ? 8000 : 2000, expectReply: wait);
            if (wait)
            {
                if (r == null) return "ptt-pad から返事がありません（送信の途中）。";
                if (r[1] != 0) return Reason(r[1], "送信に失敗しました");
                if (BitConverter.ToUInt32(r, 2) != off) return "送ったバイト数が合いません。";
                progress(UpdateStep.Sending, (int)(off * 100L / size));
            }
        }

        progress(UpdateStep.Finishing, 100);
        // 署名（64 バイトを 32 バイトずつ 2 回）
        for (var part = 0; part < 2; part++)
        {
            var sp = new byte[34];
            sp[0] = 0x14;
            sp[1] = (byte)part;
            Array.Copy(signature, part * 32, sp, 2, 32);
            r = Transact(sp, 3000);
            if (r == null) return "ptt-pad から返事がありません（署名の送信）。";
            if (r[1] != 0) return Reason(r[1], "署名を送れません");
        }
        // 署名の確認は数秒かかることがある
        r = Transact(new byte[] { 0x12 }, 30000);
        if (r == null) return "ptt-pad から返事がありません（仕上げ）。";
        if (r[1] != 0) return Reason(r[1], "仕上げに失敗しました");
        return null;
    }

    private static string Reason(byte status, string head) => head + "（" + status switch
    {
        1 => "ptt-pad がいま受け付けられない状態です。少し待ってやり直してください",
        2 => "送った内容が不正です",
        3 => "ptt-pad のフラッシュへ書けません",
        4 => "送る順番が合いません",
        5 => "送った内容の確認（CRC）が合いません",
        6 => "ファームの形が合いません",
        7 => "署名が無い、または合いません。入れ替えは予約しませんでした",
        8 => "ptt-pad のファームに署名の鍵が入っていないため、PC からは更新できません。ケースを開けて BOOTSEL ボタンで書き込んでください",
        _ => $"状態 {status}",
    } + "）。";
}
