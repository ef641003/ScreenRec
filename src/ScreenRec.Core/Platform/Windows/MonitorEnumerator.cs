using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ScreenRec.Core.Platform.Windows;

/// <summary>つながっているモニターと、それぞれを担当している GPU（DXGI のアダプター番号・出力番号）を調べる。</summary>
[SupportedOSPlatform("windows")]
public static class MonitorEnumerator
{
    public static List<MonitorInfo> GetMonitors(ILog? log = null)
    {
        var raw = new List<(IntPtr Handle, MONITORINFOEX Info, int Dpi)>();
        NativeMethods.MonitorEnumProc callback = (hMonitor, _, _, _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = "" };
            if (NativeMethods.GetMonitorInfo(hMonitor, ref mi))
            {
                int dpi = 96;
                try
                {
                    if (NativeMethods.GetDpiForMonitor(hMonitor, 0, out uint dx, out _) == 0 && dx > 0) dpi = (int)dx;
                }
                catch { /* 古い Windows では取れない */ }
                raw.Add((hMonitor, mi, dpi));
            }
            return true;
        };
        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);

        var dxgi = GetDxgiOutputs(log);
        var list = new List<MonitorInfo>();
        foreach (var r in raw)
        {
            dxgi.TryGetValue(r.Handle.ToInt64(), out var d);
            bool known = dxgi.ContainsKey(r.Handle.ToInt64());
            list.Add(new MonitorInfo
            {
                Handle = r.Handle.ToInt64(),
                DeviceName = r.Info.szDevice ?? "",
                Bounds = r.Info.rcMonitor.ToPixelRect(),
                IsPrimary = (r.Info.dwFlags & 1) != 0,
                Dpi = r.Dpi,
                AdapterIndex = known ? d.Adapter : -1,
                OutputIndex = known ? d.Output : -1,
                AdapterName = known ? d.Name : "",
            });
        }

        list = list.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.Bounds.X).ThenBy(m => m.Bounds.Y).ToList();
        for (int i = 0; i < list.Count; i++) list[i].Index = i;
        return list;
    }

    /// <summary>HMONITOR → （アダプター番号、出力番号、アダプター名）。</summary>
    internal static Dictionary<long, (int Adapter, int Output, string Name)> GetDxgiOutputs(ILog? log)
    {
        var map = new Dictionary<long, (int, int, string)>();
        IDXGIFactory1? factory = null;
        try
        {
            Guid iid = typeof(IDXGIFactory1).GUID;
            int hr = NativeMethods.CreateDXGIFactory1(ref iid, out factory);
            if (hr < 0 || factory == null)
            {
                log?.Warn($"DXGI を初期化できませんでした (hr=0x{hr:X8})");
                return map;
            }

            for (uint a = 0; a < 16; a++)
            {
                hr = factory.EnumAdapters1(a, out IDXGIAdapter1? adapter);
                if (hr < 0 || adapter == null) break;
                try
                {
                    string name = "";
                    if (adapter.GetDesc1(out DXGI_ADAPTER_DESC1 desc) >= 0) name = desc.Description ?? "";
                    for (uint o = 0; o < 16; o++)
                    {
                        hr = adapter.EnumOutputs(o, out IDXGIOutput? output);
                        if (hr < 0 || output == null) break;
                        try
                        {
                            if (output.GetDesc(out DXGI_OUTPUT_DESC od) >= 0 && od.AttachedToDesktop != 0)
                                map[od.Monitor.ToInt64()] = ((int)a, (int)o, name);
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(output);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(adapter);
                }
            }
        }
        catch (Exception ex)
        {
            log?.Error("DXGI の列挙で例外が出ました", ex);
        }
        finally
        {
            if (factory != null) Marshal.ReleaseComObject(factory);
        }
        return map;
    }

    /// <summary>ウィンドウが主に載っているモニターを返す。</summary>
    public static MonitorInfo? FindForWindow(IReadOnlyList<MonitorInfo> monitors, long hwnd)
    {
        IntPtr h = NativeMethods.MonitorFromWindow(new IntPtr(hwnd), NativeMethods.MONITOR_DEFAULTTONEAREST);
        return monitors.FirstOrDefault(m => m.Handle == h.ToInt64()) ?? monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
    }
}
