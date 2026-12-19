// Reads finger positions from a Windows Precision Touchpad via Raw Input + HID parsing,
// and keyboard activity (for the typing guard), in the background.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Edgepad;

public sealed class Touchpad
{
    /// Each complete frame of touching fingers: normalized 0..1, y up, palms excluded.
    public event Action<List<(double X, double Y)>, double>? Frame;
    public double LastKeyDown { get; private set; } = double.NegativeInfinity; // seconds, same clock as frames
    public bool Listening { get; private set; }
    public bool Found { get; private set; } // a readable touchpad has sent input
    int framesLogged;
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    readonly HwndSource window = new(new HwndSourceParameters("EdgepadInput") { Width = 0, Height = 0, WindowStyle = 0 });
    readonly Dictionary<IntPtr, Device?> devices = new(); // null = not a touchpad we can read

    public Touchpad() => window.AddHook(WndProc);

    /// Start or stop receiving input. Stopped costs nothing (used while locked or asleep).
    public void Listen(bool on)
    {
        if (on == Listening) return;
        var target = on ? window.Handle : IntPtr.Zero;
        uint flags = on ? RIDEV_INPUTSINK : RIDEV_REMOVE;
        var devs = new[] { new RAWINPUTDEVICE(0x0D, 0x05, flags, target), new RAWINPUTDEVICE(0x01, 0x06, flags, target) }; // touchpad, keyboard
        bool ok = RegisterRawInputDevices(devs, (uint)devs.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        Log.Write($"Raw input {(on ? "start" : "stop")}: {(ok ? "ok" : $"failed, Win32 error {Marshal.GetLastWin32Error()}")}");
        Listening = ok && on;
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_INPUT) return IntPtr.Zero;
        uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>(), size = 0;
        GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, headerSize);
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(lParam, RID_INPUT, buf, ref size, headerSize) != size) return IntPtr.Zero;
            var header = Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
            if (header.Type == RIM_TYPEKEYBOARD) { LastKeyDown = Now; return IntPtr.Zero; }
            if (header.Type != RIM_TYPEHID) return IntPtr.Zero;
            var dev = DeviceFor(header.Device);
            if (dev == null) return IntPtr.Zero;
            int sizeHid = Marshal.ReadInt32(buf, (int)headerSize), count = Marshal.ReadInt32(buf, (int)headerSize + 4);
            var report = new byte[sizeHid];
            for (int i = 0; i < count; i++)
            {
                Marshal.Copy(buf + (int)headerSize + 8 + i * sizeHid, report, 0, sizeHid);
                if (dev.Parse(report) is not { } fingers) continue;
                if (framesLogged++ < 5) Log.Write($"Frame: {fingers.Count} finger(s) {string.Join(" ", fingers.ConvertAll(f => $"({f.X:0.00},{f.Y:0.00})"))}");
                Frame?.Invoke(fingers, Now);
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return IntPtr.Zero;
    }

    Device? DeviceFor(IntPtr handle)
    {
        if (devices.TryGetValue(handle, out var known)) return known;
        uint size = 0;
        GetRawInputDeviceInfo(handle, RIDI_PREPARSEDDATA, IntPtr.Zero, ref size);
        var pp = Marshal.AllocHGlobal((int)size); // kept for the device's lifetime
        if (GetRawInputDeviceInfo(handle, RIDI_PREPARSEDDATA, pp, ref size) == unchecked((uint)-1)) { Marshal.FreeHGlobal(pp); return devices[handle] = null; }
        var d = Device.From(pp, out var info);
        Log.Write($"HID device {handle}: {info}");
        Found |= d != null;
        return devices[handle] = d;
    }

    /// One touchpad's report layout: which link collections hold fingers, and their coordinate ranges.
    sealed class Device
    {
        IntPtr pp;
        ushort countLink;
        readonly List<(ushort Link, int MaxX, int MaxY)> fingers = new();
        readonly List<(double X, double Y)> frame = new();
        int expected, seen;

        public static Device? From(IntPtr pp, out string info)
        {
            info = "no HID capabilities";
            if (HidP_GetCaps(pp, out var caps) != HIDP_STATUS_SUCCESS) return null;
            info = $"usage {caps.UsagePage:X}/{caps.Usage:X}, {caps.NumberInputValueCaps} value caps";
            var vcs = new HIDP_VALUE_CAPS[caps.NumberInputValueCaps];
            ushort n = (ushort)vcs.Length;
            if (n == 0 || HidP_GetValueCaps(0, vcs, ref n, pp) != HIDP_STATUS_SUCCESS) return null;
            var d = new Device { pp = pp };
            var maxY = new Dictionary<ushort, int>();
            foreach (var vc in vcs)
            {
                if (vc.UsagePage == 0x01 && vc.UsageMin == 0x31) maxY[vc.LinkCollection] = vc.LogicalMax;
                if (vc.UsagePage == 0x0D && vc.UsageMin == 0x54) d.countLink = vc.LinkCollection; // contact count
            }
            foreach (var vc in vcs)
                if (vc.UsagePage == 0x01 && vc.UsageMin == 0x30 && maxY.TryGetValue(vc.LinkCollection, out var my))
                    d.fingers.Add((vc.LinkCollection, vc.LogicalMax, my));
            info += d.fingers.Count > 0
                ? $" → touchpad, {d.fingers.Count} finger slots, range {d.fingers[0].MaxX}×{d.fingers[0].MaxY}, contact count in collection {d.countLink}"
                : " → no finger X/Y found, ignored";
            return d.fingers.Count > 0 ? d : null;
        }

        /// Returns a finished frame, or null while a multi-report frame is still arriving.
        public List<(double X, double Y)>? Parse(byte[] report)
        {
            uint len = (uint)report.Length;
            if (HidP_GetUsageValue(0, 0x0D, countLink, 0x54, out var count, pp, report, len) == HIDP_STATUS_SUCCESS && count > 0)
            { expected = (int)count; frame.Clear(); seen = 0; }
            else if (expected == 0) return null; // stray continuation report
            var usages = new ushort[16];
            foreach (var (link, maxX, maxY) in fingers)
            {
                if (seen >= expected) break;
                seen++;
                uint n = (uint)usages.Length;
                if (HidP_GetUsages(0, 0x0D, link, usages, ref n, pp, report, len) != HIDP_STATUS_SUCCESS) continue;
                bool tip = false, confident = false;
                for (int i = 0; i < n; i++) { tip |= usages[i] == 0x42; confident |= usages[i] == 0x47; }
                if (!tip || !confident) continue; // lifted, or a palm
                HidP_GetUsageValue(0, 0x01, link, 0x30, out var x, pp, report, len);
                HidP_GetUsageValue(0, 0x01, link, 0x31, out var y, pp, report, len);
                frame.Add((x / (double)maxX, 1 - y / (double)maxY));
            }
            if (seen < expected) return null;
            expected = 0;
            return new List<(double X, double Y)>(frame);
        }
    }

    // Win32
    const int WM_INPUT = 0x00FF;
    const uint RID_INPUT = 0x10000003, RIDI_PREPARSEDDATA = 0x20000005, RIDEV_INPUTSINK = 0x100, RIDEV_REMOVE = 0x1;
    const uint RIM_TYPEKEYBOARD = 1, RIM_TYPEHID = 2;
    const int HIDP_STATUS_SUCCESS = 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    record struct RAWINPUTDEVICE(ushort UsagePage, ushort Usage, uint Flags, IntPtr Target);
    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTHEADER { public uint Type, Size; public IntPtr Device, WParam; }
    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
            NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices, NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_VALUE_CAPS // 72 bytes
    {
        public ushort UsagePage; public byte ReportID, IsAlias; public ushort BitField, LinkCollection, LinkUsage, LinkUsagePage;
        public byte IsRange, IsStringRange, IsDesignatorRange, IsAbsolute, HasNull, Reserved;
        public ushort BitSize, ReportCount, R0, R1, R2, R3, R4;
        public uint UnitsExp, Units; public int LogicalMin, LogicalMax, PhysicalMin, PhysicalMax;
        public ushort UsageMin, UsageMax, S0, S1, D0, D1, I0, I1;
    }

    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr input, uint command, IntPtr data, ref uint size, uint headerSize);
    [DllImport("user32.dll")] static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, IntPtr data, ref uint size);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr pp, out HIDP_CAPS caps);
    [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int type, [Out] HIDP_VALUE_CAPS[] caps, ref ushort length, IntPtr pp);
    [DllImport("hid.dll")] static extern int HidP_GetUsageValue(int type, ushort page, ushort link, ushort usage, out uint value, IntPtr pp, byte[] report, uint length);
    [DllImport("hid.dll")] static extern int HidP_GetUsages(int type, ushort page, ushort link, [Out] ushort[] usages, ref uint length, IntPtr pp, byte[] report, uint length2);
}
