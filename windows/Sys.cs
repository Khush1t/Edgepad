// Windows system controls, double-tap actions and settings.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;
using Windows.Media.Control;

namespace Edgepad;

public static class Sys
{
    // Volume and mute (Core Audio, default output/input device)
    static IAudioEndpointVolume? Endpoint(bool input)
    {
        try
        {
            var e = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            if (e.GetDefaultAudioEndpoint(input ? 1 : 0, 1, out var dev) != 0) return null;
            var iid = typeof(IAudioEndpointVolume).GUID;
            return dev.Activate(ref iid, 1, IntPtr.Zero, out var o) == 0 ? (IAudioEndpointVolume)o : null;
        }
        catch { return null; }
    }
    public static double? Volume => Endpoint(false) is { } v && v.GetMasterVolumeLevelScalar(out var l) == 0 ? l : null;
    public static void SetVolume(double v)
    {
        if (Endpoint(false) is not { } e) return;
        var ctx = Guid.Empty;
        e.SetMasterVolumeLevelScalar((float)v, ref ctx);
        if (v > 0) e.SetMute(false, ref ctx);
    }
    public static bool ToggleMute(bool input = false)
    {
        if (Endpoint(input) is not { } e) return false;
        var ctx = Guid.Empty;
        e.GetMute(out var m);
        e.SetMute(!m, ref ctx);
        return !m;
    }

    // Brightness of the built-in screen (WMI). Writes are slow, so they're coalesced on a worker.
    public static double? Brightness
    {
        get
        {
            try
            {
                using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
                foreach (var o in s.Get()) return (byte)o["CurrentBrightness"] / 100.0;
            }
            catch { }
            return null;
        }
    }
    static int pendingBrightness = -1;
    static Task brightnessWriter = Task.CompletedTask;
    public static void SetBrightness(double v)
    {
        if (System.Threading.Interlocked.Exchange(ref pendingBrightness, (int)Math.Round(v * 100)) != -1 || !brightnessWriter.IsCompleted) return;
        brightnessWriter = Task.Run(() =>
        {
            int b;
            while ((b = System.Threading.Interlocked.Exchange(ref pendingBrightness, -1)) != -1)
                try
                {
                    using var c = new ManagementClass(@"root\WMI", "WmiMonitorBrightnessMethods", null);
                    foreach (ManagementObject o in c.GetInstances()) o.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)b });
                }
                catch { }
        });
    }

    // Media: keys for play/pause/next/previous, the system media session for seeking
    public static void Key(params byte[] keys) // press in order, release in reverse
    {
        foreach (var k in keys) keybd_event(k, 0, 0, 0);
        foreach (var k in keys.Reverse()) keybd_event(k, 0, 2, 0);
    }
    public const byte VK_LWIN = 0x5B, VK_TAB = 0x09, VK_D = 0x44, VK_S = 0x53, PLAY_PAUSE = 0xB3, NEXT = 0xB0, PREVIOUS = 0xB1;

    static async Task<GlobalSystemMediaTransportControlsSession?> Session() =>
        (await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()).GetCurrentSession();
    /// Seconds into whatever is playing, or null if nothing is.
    public static async Task<double?> NowPlaying()
    {
        try
        {
            if (await Session() is not { } s) return null;
            var tl = s.GetTimelineProperties();
            var pos = tl.Position;
            if (s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                pos += DateTimeOffset.Now - tl.LastUpdatedTime;
            return pos.TotalSeconds;
        }
        catch { return null; }
    }
    public static async Task Seek(double seconds)
    {
        try { if (await Session() is { } s) await s.TryChangePlaybackPositionAsync((long)(seconds * 10_000_000)); } catch { }
    }

    public static void Open(string target) { try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { } }
    public static void Lock() => LockWorkStation();
    public static void SleepDisplay() => PostMessage((IntPtr)0xFFFF, 0x0112, (IntPtr)0xF170, (IntPtr)2); // SC_MONITORPOWER off

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public static bool StartsWithWindows
    {
        get => Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue("Edgepad") != null;
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue("Edgepad", $"\"{Environment.ProcessPath}\" --startup"); else k.DeleteValue("Edgepad", false);
        }
    }

    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, uint extra);
    [DllImport("user32.dll")] static extern bool LockWorkStation();
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator { int EnumAudioEndpoints(); [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice { [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume // vtable order matters
    {
        int RegisterControlChangeNotify(IntPtr p); int UnregisterControlChangeNotify(IntPtr p); int GetChannelCount(out uint c);
        int SetMasterVolumeLevel(float db, ref Guid ctx); [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        int GetMasterVolumeLevel(out float db); [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint ch, float db, ref Guid ctx); int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
        int GetChannelVolumeLevel(uint ch, out float db); int GetChannelVolumeLevelScalar(uint ch, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx); [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}

public enum SlotAction { None, Mute, MuteMic, PlayPause, NextTrack, PreviousTrack, TaskView, ShowDesktop, Search, Screenshot, Lock, SleepDisplay, OpenApp }

public static class Actions
{
    public static readonly SlotAction[][] Groups =
    {
        new[] { SlotAction.None }, new[] { SlotAction.Mute, SlotAction.MuteMic },
        new[] { SlotAction.PlayPause, SlotAction.NextTrack, SlotAction.PreviousTrack },
        new[] { SlotAction.TaskView, SlotAction.ShowDesktop, SlotAction.Search }, new[] { SlotAction.Screenshot, SlotAction.Lock, SlotAction.SleepDisplay },
    };
    public static string Title(this SlotAction a) => a switch
    {
        SlotAction.None => "Nothing", SlotAction.Mute => "Mute Sound", SlotAction.MuteMic => "Mute Microphone", SlotAction.PlayPause => "Play or Pause",
        SlotAction.NextTrack => "Next Track", SlotAction.PreviousTrack => "Previous Track", SlotAction.TaskView => "Task View",
        SlotAction.ShowDesktop => "Show Desktop", SlotAction.Search => "Search", SlotAction.Screenshot => "Screenshot",
        SlotAction.Lock => "Lock", SlotAction.SleepDisplay => "Turn Off Display", _ => "Open App",
    };
    /// Segoe Fluent Icons glyph.
    public static string Glyph(this SlotAction a) => a switch
    {
        SlotAction.None => "\uE710", SlotAction.Mute => "\uE74F", SlotAction.MuteMic => "\uE720", SlotAction.PlayPause => "\uE768",
        SlotAction.NextTrack => "\uE893", SlotAction.PreviousTrack => "\uE892", SlotAction.TaskView => "\uE7C4", SlotAction.ShowDesktop => "\uE7F4",
        SlotAction.Search => "\uE721", SlotAction.Screenshot => "\uE722", SlotAction.Lock => "\uE72E", SlotAction.SleepDisplay => "\uE708", _ => "\uE7AC",
    };

    /// Runs the action; returns text to show instead of its title (e.g. "Muted"), if any.
    public static string? Run(this SlotAction a, string? app)
    {
        switch (a)
        {
            case SlotAction.Mute: return Sys.ToggleMute() ? "Muted" : "Sound on";
            case SlotAction.MuteMic: return Sys.ToggleMute(input: true) ? "Mic off" : "Mic on";
            case SlotAction.PlayPause: Sys.Key(Sys.PLAY_PAUSE); break;
            case SlotAction.NextTrack: Sys.Key(Sys.NEXT); break;
            case SlotAction.PreviousTrack: Sys.Key(Sys.PREVIOUS); break;
            case SlotAction.TaskView: Sys.Key(Sys.VK_LWIN, Sys.VK_TAB); break;
            case SlotAction.ShowDesktop: Sys.Key(Sys.VK_LWIN, Sys.VK_D); break;
            case SlotAction.Search: Sys.Key(Sys.VK_LWIN, Sys.VK_S); break;
            case SlotAction.Screenshot: Sys.Open("ms-screenclip:"); break;
            case SlotAction.Lock: Sys.Lock(); break;
            case SlotAction.SleepDisplay: Sys.SleepDisplay(); break;
            case SlotAction.OpenApp: if (app != null) Sys.Open(app); break;
        }
        return null;
    }
}

/// Saved in %AppData%\Edgepad\settings.json.
public sealed class Settings
{
    public bool Enabled { get; set; } = true;
    public bool MediaEdge { get; set; } = true;
    public bool TypingGuard { get; set; } = true;
    public double Sensitivity { get; set; } = 2;
    public double EdgeWidth { get; set; } = 0.12;
    public Dictionary<Zone, SlotAction> Slots { get; set; } = new()
        { [Zone.TopLeft] = SlotAction.Screenshot, [Zone.TopRight] = SlotAction.Mute, [Zone.BottomLeft] = SlotAction.SleepDisplay, [Zone.BottomRight] = SlotAction.Lock };
    public Dictionary<Zone, string> Apps { get; set; } = new();

    public SlotAction Action(Zone z) => Slots.GetValueOrDefault(z);
    public string Title(Zone z) => Action(z) == SlotAction.OpenApp && Apps.TryGetValue(z, out var p) ? Path.GetFileNameWithoutExtension(p) : Action(z).Title();

    static readonly string File = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Edgepad", "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static Settings Load() { try { return JsonSerializer.Deserialize<Settings>(System.IO.File.ReadAllText(File), Json) ?? new(); } catch { return new(); } }
    public void Save() { Directory.CreateDirectory(Path.GetDirectoryName(File)!); System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this, Json)); }
}
