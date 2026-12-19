using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace ScreenRec.Core.Platform.Windows;

/// <summary>録画対象として選べるウィンドウ（タスクバーに出るような、見えているウィンドウ）を列挙する。</summary>
[SupportedOSPlatform("windows")]
public static class WindowEnumerator
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
    };

    public static List<WindowInfo> GetWindows(int excludeProcessId = 0)
    {
        var list = new List<WindowInfo>();
        NativeMethods.EnumWindowsProc callback = (hWnd, _) =>
        {
            try
            {
                var info = Describe(hWnd, excludeProcessId);
                if (info != null) list.Add(info);
            }
            catch { /* 途中で閉じられたウィンドウなど */ }
            return true;
        };
        NativeMethods.EnumWindows(callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return list;
    }

    private static WindowInfo? Describe(IntPtr hWnd, int excludeProcessId)
    {
        if (!NativeMethods.IsWindowVisible(hWnd)) return null;
        int len = NativeMethods.GetWindowTextLength(hWnd);
        if (len <= 0) return null;

        long exStyle = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        bool appWindow = (exStyle & NativeMethods.WS_EX_APPWINDOW) != 0;
        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0 && !appWindow) return null;
        if (NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER) != IntPtr.Zero && !appWindow) return null;

        // 別の仮想デスクトップにある、または隠されている UWP ウィンドウ
        if (NativeMethods.DwmGetWindowAttributeInt(hWnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return null;

        var cls = new StringBuilder(256);
        NativeMethods.GetClassName(hWnd, cls, cls.Capacity);
        if (IgnoredClasses.Contains(cls.ToString())) return null;

        NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
        if (excludeProcessId != 0 && pid == (uint)excludeProcessId) return null;

        var title = new StringBuilder(len + 2);
        NativeMethods.GetWindowText(hWnd, title, title.Capacity);

        string processName = "";
        try
        {
            using var p = Process.GetProcessById((int)pid);
            processName = p.ProcessName;
        }
        catch { /* 権限が無い、またはすでに終了 */ }

        return new WindowInfo
        {
            Handle = hWnd.ToInt64(),
            Title = title.ToString(),
            ProcessName = processName,
            ProcessId = (int)pid,
            Bounds = GetVisibleBounds(hWnd),
            IsMinimized = NativeMethods.IsIconic(hWnd),
        };
    }

    /// <summary>影を含まない、見えている枠の矩形（物理ピクセル）。</summary>
    public static PixelRect GetVisibleBounds(IntPtr hWnd)
    {
        if (NativeMethods.DwmGetWindowAttributeRect(hWnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, Marshal.SizeOf<RECT>()) == 0)
        {
            var rect = r.ToPixelRect();
            if (!rect.IsEmpty) return rect;
        }
        return NativeMethods.GetWindowRect(hWnd, out RECT wr) ? wr.ToPixelRect() : default;
    }

    public static bool Exists(long hwnd) => NativeMethods.IsWindow(new IntPtr(hwnd));
}
