using System;
using System.Runtime.InteropServices;

namespace PttPad;

/// <summary>PowerPoint のスライドショーの、レーザーポインターとペンの状態。</summary>
internal readonly record struct SlideShowState(bool Running, bool Laser, bool Pen);

/// <summary>
/// PowerPoint のスライドショー（SlideShowView）を COM で読み書きする。キー送信ではない。
/// 起動中の PowerPoint にだけつなぐ（起動はしない）。スライドショーが無いときは何もしない。PowerPoint Live は対象外。
/// 呼び出しは MTA のスレッドから。PowerPoint が忙しくて拒否された（RPC_E_CALL_REJECTED など）ときは、前回の状態を返す。
/// </summary>
internal sealed class Presentation
{
    // PpSlideShowPointerType
    private const int PointerArrow = 1;
    private const int PointerPen = 2;
    private const int PointerAutoArrow = 4; // スライドショーの既定（約 3 秒動かさないと矢印が消える）

    [DllImport("ole32.dll")]
    private static extern int CLSIDFromProgID([MarshalAs(UnmanagedType.LPWStr)] string progId, out Guid clsid);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object obj);

    private object? _app;
    private SlideShowState _last;
    private bool _warnedNoLaser;
    private int? _basePointer; // ペン・レーザーを入れる前の PointerType（切るときに戻す）

    /// <summary>今の状態を読む。</summary>
    public SlideShowState Poll()
    {
        try
        {
            var view = GetView();
            if (view == null)
            {
                _last = default;
                _basePointer = null;
                return _last;
            }
            dynamic v = view;
            bool laser = false;
            try { laser = (bool)v.LaserPointerEnabled; }
            catch (Exception ex) when (ex is not COMException { HResult: unchecked((int)0x80010001) })
            {
                if (!_warnedNoLaser) { _warnedNoLaser = true; Log.Info("LaserPointerEnabled を読めません（古い PowerPoint？）"); }
            }
            var type = (int)v.PointerType;
            var pen = type == PointerPen;
            if (!laser && !pen) _basePointer = type; // 画面側で変えられても追従する
            _last = new SlideShowState(true, laser, !laser && pen);
        }
        catch (Exception ex)
        {
            if (IsBusy(ex)) return _last; // 忙しいだけ。前回の状態のまま
            Drop();
            _last = default;
        }
        return _last;
    }

    /// <summary>レーザーポインターを入れ替える。スライドショーが無ければ false。</summary>
    public bool ToggleLaser()
    {
        try
        {
            var view = GetView();
            if (view == null) return false;
            dynamic v = view;
            var on = (bool)v.LaserPointerEnabled;
            if (!on)
            {
                RememberBase(v);
                v.PointerType = PointerArrow; // ペンと同時には使えない
                v.LaserPointerEnabled = true;
            }
            else
            {
                v.LaserPointerEnabled = false;
                v.PointerType = _basePointer ?? PointerAutoArrow; // 入れる前の設定に戻す
            }
            Log.Info($"レーザーポインター: {(!on ? "オン" : "オフ")}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("レーザーポインターの切り替えに失敗", ex);
            if (!IsBusy(ex)) Drop();
            return false;
        }
    }

    /// <summary>ペンと矢印を入れ替える。スライドショーが無ければ false。</summary>
    public bool TogglePen()
    {
        try
        {
            var view = GetView();
            if (view == null) return false;
            dynamic v = view;
            var pen = (int)v.PointerType == PointerPen && !(bool)v.LaserPointerEnabled;
            if (pen)
            {
                v.PointerType = _basePointer ?? PointerAutoArrow; // ペンを入れる前の設定に戻す
            }
            else
            {
                RememberBase(v);
                try { v.LaserPointerEnabled = false; } catch { /* 読めない版では飛ばす */ }
                v.PointerType = PointerPen;
            }
            Log.Info($"ペン: {(!pen ? "オン" : "オフ")}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("ペンの切り替えに失敗", ex);
            if (!IsBusy(ex)) Drop();
            return false;
        }
    }

    /// <summary>ペン・レーザーのどちらでもないときの PointerType を覚える（すでにどちらかなら、覚えている値を保つ）。</summary>
    private void RememberBase(dynamic v)
    {
        try
        {
            var laser = false;
            try { laser = (bool)v.LaserPointerEnabled; } catch { }
            var type = (int)v.PointerType;
            if (!laser && type != PointerPen) _basePointer = type;
        }
        catch
        {
            // 読めなければ、覚えている値（なければ既定）に戻す
        }
    }

    /// <summary>最初のスライドショーウィンドウの View。起動中の PowerPoint が無い／スライドショーが無いときは null。</summary>
    private object? GetView()
    {
        if (_app == null)
        {
            if (CLSIDFromProgID("PowerPoint.Application", out var clsid) != 0) return null;
            if (GetActiveObject(ref clsid, IntPtr.Zero, out var app) != 0) return null;
            _app = app;
        }
        dynamic a = _app;
        dynamic windows = a.SlideShowWindows;
        if ((int)windows.Count < 1) return null;
        dynamic w = windows[1];
        return w.View;
    }

    private static bool IsBusy(Exception ex) =>
        ex is COMException { HResult: unchecked((int)0x80010001) or unchecked((int)0x8001010A) }
        || (ex.InnerException is COMException { HResult: unchecked((int)0x80010001) or unchecked((int)0x8001010A) });

    private void Drop()
    {
        try { if (_app != null) Marshal.ReleaseComObject(_app); } catch { }
        _app = null;
    }
}
