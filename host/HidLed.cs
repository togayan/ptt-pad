using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PttPad;

/// <summary>
/// ptt-pad のベンダー定義 HID インターフェース (usage page 0xFF00) に、
/// 出力レポート [0x00, キー1 の LED, キー2, キー3, キー4] を送る（4 キー版ファーム用。キーは前面から見て左から 1〜4）。
/// LED の動作: 0 = 消灯, 1 = 点灯, 2 = ゆっくり点滅, 3 = 速い点滅。
/// 今は Teams のミュート状態を、指定した 1 つのキーの LED にだけ反映する（他のキーは消灯）。
/// 外部ライブラリなしで Windows の HID API を直接呼ぶ。
/// </summary>
internal sealed class HidLed : IDisposable
{
    private const ushort VendorUsagePage = 0xFF00;

    private readonly ushort _vid;
    private readonly ushort _pid;
    private SafeFileHandle? _handle;
    private int _outputLength;

    public HidLed(ushort vid, ushort pid)
    {
        _vid = vid;
        _pid = pid;
    }

    public bool IsOpen => _handle is { IsInvalid: false, IsClosed: false };

    /// <summary>未接続なら探して開く。開けたら true。</summary>
    public bool EnsureOpen()
    {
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

    /// <summary>指定したキー (1〜4) の LED の動作を送る（他のキーは消灯）。失敗したらハンドルを閉じて false（次回また探す）。</summary>
    public bool Send(int key, byte led)
    {
        if (!EnsureOpen()) return false;
        var buf = new byte[Math.Max(_outputLength, 5)];
        buf[0] = 0x00; // レポート ID なし
        buf[Math.Clamp(key, 1, 4)] = led;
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
        _handle?.Dispose();
        _handle = null;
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
                Log.Info($"ptt-pad に接続しました (出力レポート長 {_outputLength})");
                return true;
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        return false;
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
}
