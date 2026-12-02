using System.Diagnostics;
using PxRect = System.Drawing.Rectangle;

namespace Kiro.Interop;

public enum ScreenTargetKind { Monitor, Window }

/// <summary>What Kiro can watch: a whole display or one window. Bounds are physical pixels at enumeration time.</summary>
public sealed record ScreenTarget(
    ScreenTargetKind Kind,
    IntPtr Handle,            // HMONITOR for monitors, HWND for windows
    string Title,             // "Display 2" or the window title
    string Subtitle,          // "2560×1440 · Primary" or the process name
    PxRect Bounds,
    bool IsPrimary = false)
{
    /// <summary>"Display 2" or "Window title · chrome" — for tooltips and logs.</summary>
    public string Label => Kind == ScreenTargetKind.Monitor ? Title : $"{Title} · {Subtitle}";
}

public static class ScreenTargets
{
    static readonly Dictionary<uint, string> ProcessNames = new();

    public static IReadOnlyList<ScreenTarget> Monitors()
    {
        var monitors = Native.EnumMonitors();
        var list = new List<ScreenTarget>(monitors.Count);
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            list.Add(new ScreenTarget(
                ScreenTargetKind.Monitor, m.Handle, $"Display {i + 1}",
                $"{m.Bounds.Width}×{m.Bounds.Height}" + (m.Primary ? " · Primary" : ""),
                m.Bounds, m.Primary));
        }
        return list;
    }

    /// <summary>Monitors first, then windows (Kiro's own windows excluded).</summary>
    public static IReadOnlyList<ScreenTarget> Enumerate()
    {
        var list = new List<ScreenTarget>(Monitors());
        uint self = (uint)Environment.ProcessId;
        foreach (var w in Native.EnumCandidateWindows())
        {
            if (w.Pid == self) continue;
            list.Add(new ScreenTarget(ScreenTargetKind.Window, w.Handle, w.Title, ProcessName(w.Pid), w.Bounds));
        }
        return list;
    }

    public static ScreenTarget PrimaryMonitor()
    {
        var all = Monitors();
        return all.FirstOrDefault(m => m.IsPrimary) ?? all[0];
    }

    public static ScreenTarget MonitorUnder(IntPtr hwnd)
    {
        var handle = Native.MonitorOf(hwnd);
        return Monitors().FirstOrDefault(m => m.Handle == handle) ?? PrimaryMonitor();
    }

    /// <summary>The monitor containing the centre of <paramref name="bounds"/> (falls back to primary).</summary>
    public static ScreenTarget MonitorContaining(PxRect bounds)
    {
        var centre = new System.Drawing.Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        return Monitors().FirstOrDefault(m => m.Bounds.Contains(centre)) ?? PrimaryMonitor();
    }

    static string ProcessName(uint pid)
    {
        if (ProcessNames.TryGetValue(pid, out var cached)) return cached;
        string name;
        try { name = Process.GetProcessById((int)pid).ProcessName; }
        catch { name = "app"; }
        return ProcessNames[pid] = name;
    }
}
