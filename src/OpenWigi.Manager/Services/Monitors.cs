using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace OpenWigi.Manager.Services;

/// <summary>Um monitor do Windows, com retângulos em pixels físicos da área de trabalho.</summary>
/// <param name="Id">
/// Caminho do monitor (<c>\\?\DISPLAY#...</c>): o mesmo enquanto ele ficar na mesma porta, mesmo que mude de
/// ordem ou de posição. Sem o caminho, vale o nome do adaptador (<c>\\.\DISPLAY2</c>), que muda mais.
/// </param>
public sealed record MonitorInfo(IntPtr Handle, string Id, string Name, Monitors.Rect Bounds, Monitors.Rect Work, bool Primary);

/// <summary>Lista os monitores e acha o de uma janela, pelo Win32.</summary>
public static class Monitors
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;

        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    public static IReadOnlyList<MonitorInfo> All()
    {
        var list = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr _, ref Rect _, IntPtr _) =>
        {
            if (Describe(handle) is { } monitor)
                list.Add(monitor);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>O monitor onde está a maior parte da janela (ou o mais perto dela).</summary>
    public static MonitorInfo? Of(IntPtr hwnd) => Describe(MonitorFromWindow(hwnd, MonitorDefaultToNearest));

    /// <summary>O monitor com esse <see cref="MonitorInfo.Id"/>, se ele estiver ligado agora.</summary>
    public static MonitorInfo? Find(string id)
    {
        foreach (var monitor in All())
            if (string.Equals(monitor.Id, id, StringComparison.OrdinalIgnoreCase))
                return monitor;
        return null;
    }

    public static MonitorInfo? Primary()
    {
        foreach (var monitor in All())
            if (monitor.Primary)
                return monitor;
        return null;
    }

    private static MonitorInfo? Describe(IntPtr handle)
    {
        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        if (handle == IntPtr.Zero || !GetMonitorInfo(handle, ref info))
            return null;

        // O nome do adaptador (\\.\DISPLAY2) leva ao monitor ligado nele: o caminho dá o id, a descrição dá o nome.
        var id = info.Device;
        var name = info.Device;
        var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        if (EnumDisplayDevices(info.Device, 0, ref device, GetDeviceInterfaceName) && !string.IsNullOrEmpty(device.DeviceId))
        {
            id = device.DeviceId;
            if (!string.IsNullOrWhiteSpace(device.DeviceString))
                name = device.DeviceString;
        }
        return new MonitorInfo(handle, id, name, info.Monitor, info.Work, (info.Flags & MonitorInfoPrimary) != 0);
    }

    private const int MonitorDefaultToNearest = 2;
    private const uint MonitorInfoPrimary = 1;
    private const uint GetDeviceInterfaceName = 1;

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref Rect rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW")]
    private static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice info, uint flags);
}
