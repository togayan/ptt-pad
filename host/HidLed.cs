using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace PttPad;

/// <summary>
/// ptt-pad のベンダー定義 HID インターフェース (usage page 0xFF00) に、
/// 出力レポート [0x00, キー1 の LED, キー2, キー3, キー4] を送る（4 キー版ファーム用。キーは前面から見て左から 1〜4）。
/// LED の動作: 0 = 消灯, 1 = 点灯, 2 = ゆっくり点滅, 3 = 速い点滅。
/// 入力レポートのキー押下・解放も読む（KeyChanged）。
/// 外部ライブラリなしで Windows の HID API を直接呼ぶ。
/// </summary>
internal sealed class HidLed : IDisposable
{
    private const ushort VendorUsagePage = 0xFF00;

    private readonly ushort _vid;
    private readonly ushort _pid;
    private SafeFileHandle? _handle;
    private int _outputLength;
    private int _inputLength;
    private string? _path;
    private int _gen;                    // 接続のたびに増やす（古い読み取りスレッドを止める）
    private volatile bool _readerDead;   // 読み取りスレッドが終わった（再接続が必要）
    private readonly object _readGate = new();
    private SafeFileHandle? _readHandle;

    /// <summary>キーの押下・解放のとき、キー番号 1〜4 と、押されたか (true) で呼ばれる。読み取りスレッドから呼ばれる。</summary>
    public event Action<int, bool>? KeyChanged;

    public HidLed(ushort vid, ushort pid)
    {
        _vid = vid;
        _pid = pid;
    }

    public bool IsOpen => _handle is { IsInvalid: false, IsClosed: false };

    /// <summary>未接続なら探して開く。開けたら true。</summary>
    public bool EnsureOpen()
    {
        if (IsOpen && _readerDead) Close(); // 入力が読めなくなっていたらつなぎ直す
        if (IsOpen) return true;
        try
        {
            return Open();
        }
        catch (Exception ex)
        {
            Log.Error("HID のオープンに失敗", ex);
            return false;
        }
    }

    public const byte LedOff = 0;
    public const byte LedOn = 1;

    public const byte LedSlowBlink = 2;
    public const byte LedFastBlink = 3;

    /// <summary>指定したキー (1〜4) の LED の動作を送る（他のキーは消灯）。</summary>
    public bool Send(int key, byte led)
    {
        var leds = new byte[4];
        leds[Math.Clamp(key, 1, 4) - 1] = led;
        return Send(leds);
    }

    /// <summary>キー 1〜4 の LED の動作をまとめて送る。失敗したらハンドルを閉じて false（次回また探す）。</summary>
    public bool Send(byte[] leds)
    {
        if (!EnsureOpen()) return false;
        var buf = new byte[Math.Max(_outputLength, 5)];
        buf[0] = 0x00; // レポート ID なし
        for (var i = 0; i < 4 && i < leds.Length; i++) buf[1 + i] = leds[i];
        if (!WriteFile(_handle!, buf, (uint)buf.Length, out _, IntPtr.Zero))
        {
            Log.Info($"HID 書き込み失敗 (Win32 エラー {Marshal.GetLastWin32Error()})。再接続を待ちます");
            Close();
            return false;
        }
        return true;
    }

    /// <summary>書き込みモード（USB ブートローダー）へ再起動する命令。LED の値 (0..3) には現れない並び。</summary>
    private static readonly byte[] BootCommand = { 0xB0, 0x07, 0xF0, 0xA5 };

    /// <summary>ptt-pad を書き込みモード（UF2 ドライブが出る状態）で再起動させる。送れたら true。</summary>
    public bool SendBootsel()
    {
        if (!EnsureOpen()) return false;
        var buf = new byte[Math.Max(_outputLength, 5)];
        for (var i = 0; i < BootCommand.Length; i++) buf[1 + i] = BootCommand[i];
        if (!WriteFile(_handle!, buf, (uint)buf.Length, out _, IntPtr.Zero))
        {
            Log.Info($"書き込みモード命令の送信に失敗 (Win32 エラー {Marshal.GetLastWin32Error()})");
            Close();
            return false;
        }
        Log.Info("書き込みモード命令を送りました");
        return true;
    }

    public void Close()
    {
        Interlocked.Increment(ref _gen);
        lock (_readGate)
        {
            // 読み取り待ちを中断する（ハンドルを閉じるのは読み取りスレッド側）
            if (_readHandle is { IsInvalid: false, IsClosed: false })
            {
                try { CancelIoEx(_readHandle.DangerousGetHandle(), IntPtr.Zero); } catch { }
            }
        }
        _handle?.Dispose();
        _handle = null;
    }

    private void Raise(int key, bool down)
    {
        try { KeyChanged?.Invoke(key, down); } catch (Exception ex) { Log.Error("キー処理でエラー", ex); }
    }

    private void StartReader(string path, int length)
    {
        var gen = Volatile.Read(ref _gen);
        _readerDead = false;
        var t = new Thread(() => ReadLoop(path, length, gen)) { IsBackground = true, Name = "ptt-pad-hid-read" };
        t.Start();
    }

    /// <summary>入力レポート（byte 1 の bit0〜3 = キー 1〜4 の押下）を読み続ける。書き込み用とは別のハンドルを使う（同期ハンドルは読み書きが互いに待つため）。</summary>
    private void ReadLoop(string path, int length, int gen)
    {
        SafeFileHandle? h = null;
        try
        {
            h = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                Log.Info($"入力用に開けません (Win32 エラー {Marshal.GetLastWin32Error()})");
                return;
            }
            lock (_readGate)
            {
                if (gen != Volatile.Read(ref _gen)) return;
                _readHandle = h;
            }
            var buf = new byte[Math.Max(length, 2)];
            var prev = -1;
            while (gen == Volatile.Read(ref _gen))
            {
                if (!ReadFile(h, buf, (uint)buf.Length, out var n, IntPtr.Zero) || n < 2) break;
                var cur = buf[1] & 0x0F;
                if (prev >= 0)
                {
                    var pressed = cur & ~prev;
                    var released = prev & ~cur;
                    for (var k = 0; k < 4; k++)
                    {
                        var bit = 1 << k;
                        if ((pressed & bit) != 0) Raise(k + 1, true);
                        else if ((released & bit) != 0) Raise(k + 1, false);
                    }
                }
                prev = cur; // 最初の 1 回は、押されていた状態を基準にするだけ
            }
        }
        catch (Exception ex)
        {
            Log.Error("入力の読み取りでエラー", ex);
        }
        finally
        {
            lock (_readGate)
            {
                if (ReferenceEquals(_readHandle, h)) _readHandle = null;
                h?.Dispose();
            }
            if (gen == Volatile.Read(ref _gen)) _readerDead = true;
        }
    }

    public void Dispose() => Close();

    private bool Open()
    {
        HidD_GetHidGuid(out var hidGuid);
        var set = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return false;
        try
        {
            for (uint i = 0; ; i++)
            {
                var data = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref data)) break;

                var path = GetInterfacePath(set, ref data);
                if (path == null) continue;

                // まず属性だけ読む（アクセス権 0 なら、OS が占有するキーボード側でも開ける）
                using var probe = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (probe.IsInvalid) continue;

                var attr = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                if (!HidD_GetAttributes(probe, ref attr)) continue;
                if (attr.VendorID != _vid || attr.ProductID != _pid) continue;

                if (!HidD_GetPreparsedData(probe, out var pre)) continue;
                HIDP_CAPS caps;
                try
                {
                    if (HidP_GetCaps(pre, out caps) != HIDP_STATUS_SUCCESS) continue;
                }
                finally
                {
                    HidD_FreePreparsedData(pre);
                }
                if (caps.UsagePage != VendorUsagePage) continue;

                var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid)
                {
                    Log.Info($"ptt-pad は見つかったが開けません (Win32 エラー {Marshal.GetLastWin32Error()})");
                    continue;
                }

                _handle = h;
                _outputLength = caps.OutputReportByteLength;
                _inputLength = caps.InputReportByteLength;
                _path = path;
                Log.Info($"ptt-pad に接続しました (出力レポート長 {_outputLength}, 入力レポート長 {_inputLength})");
                StartReader(path, _inputLength);
                return true;
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        return false;
    }

    /// <summary>
    /// 指定の usage page の HID インターフェース（管理用 = 0xFF01 など）を、読み書きできる非同期ストリームで開く。無ければ null。
    /// 管理用の通信（バージョン確認・ファーム更新）で使う。キー/LED 用の接続とは別に開く。
    /// </summary>
    internal static System.IO.FileStream? OpenInterface(ushort vid, ushort pid, ushort usagePage, out int inputLength, out int outputLength)
    {
        inputLength = 0;
        outputLength = 0;
        HidD_GetHidGuid(out var hidGuid);
        var set = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return null;
        try
        {
            for (uint i = 0; ; i++)
            {
                var data = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref data)) break;
                var path = GetInterfacePath(set, ref data);
                if (path == null) continue;

                using var probe = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (probe.IsInvalid) continue;
                var attr = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                if (!HidD_GetAttributes(probe, ref attr)) continue;
                if (attr.VendorID != vid || attr.ProductID != pid) continue;
                if (!HidD_GetPreparsedData(probe, out var pre)) continue;
                HIDP_CAPS caps;
                try
                {
                    if (HidP_GetCaps(pre, out caps) != HIDP_STATUS_SUCCESS) continue;
                }
                finally
                {
                    HidD_FreePreparsedData(pre);
                }
                if (caps.UsagePage != usagePage) continue;

                var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
                if (h.IsInvalid) continue;
                inputLength = caps.InputReportByteLength;
                outputLength = caps.OutputReportByteLength;
                return new System.IO.FileStream(h, System.IO.FileAccess.ReadWrite, 1, isAsync: true);
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        return null;
    }

    private static string? GetInterfacePath(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data)
    {
        SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out var required, IntPtr.Zero);
        if (required == 0) return null;
        var buf = Marshal.AllocHGlobal((int)required);
        try
        {
            // SP_DEVICE_INTERFACE_DETAIL_DATA_W: cbSize は x64 で 8（x86 では 6）。この exe は win-x64 専用。
            Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetail(set, ref data, buf, required, out _, IntPtr.Zero)) return null;
            return Marshal.PtrToStringUni(buf + 4);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    // ---- P/Invoke ----

    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 1;
    private const uint FILE_SHARE_WRITE = 2;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const int HIDP_STATUS_SUCCESS = 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr preparsed);

    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsed);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsed, out HIDP_CAPS caps);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid classGuid, uint index, ref SP_DEVICE_INTERFACE_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint size, out uint required, IntPtr devInfo);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle h, byte[] buffer, uint count, out uint written, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle h, byte[] buffer, uint count, out uint read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(IntPtr h, IntPtr overlapped);
}
