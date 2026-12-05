using System.IO;
using System.Text.Json;

namespace PersonalPcAgent.Desktop.Services;

public sealed record MonitorDockPosition(
    double RelativeX,
    double RelativeY,
    string DockEdge = "BottomRight");

public sealed class UiStateData
{
    public string Theme { get; set; } = "Dark";
    public string GlowPreset { get; set; } = "MistTeal";
    public string CharacterStyle { get; set; } = "Bot";
    public string ResponseMode { get; set; } = "WithPopup";
    public bool ShowFloatingCaptions { get; set; } = true;
    public bool ShowSpeechCaptions { get; set; } = false;
    public bool SpeakEnabled { get; set; } = true;
    public bool SpeakFullReplies { get; set; } = false;
    public string? LastMonitorKey { get; set; }
    public double QuickPanelWidth { get; set; } = 460;
    public double QuickPanelHeight { get; set; } = 420;
    public double UserPinnedPanelHeight { get; set; } = 0;
    public Dictionary<string, MonitorDockPosition> MonitorPositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, MonitorDockPosition> QuickPanelPositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Persists per-monitor presence/panel positions, size, theme, and companion character style outside the repo.
/// </summary>
public sealed class UiStateStore
{
    private readonly string _filePath;
    private readonly object _sync = new();
    private UiStateData _data = new();

    public UiStateStore(string rootDirectory)
    {
        _filePath = Path.Combine(rootDirectory, "ui-state.json");
    }

    public string Theme
    {
        get { lock (_sync) return _data.Theme; }
        set { lock (_sync) _data.Theme = value; }
    }

    public string GlowPreset
    {
        get { lock (_sync) return _data.GlowPreset; }
        set { lock (_sync) _data.GlowPreset = value; }
    }

    public string CharacterStyle
    {
        get { lock (_sync) return _data.CharacterStyle; }
        set { lock (_sync) _data.CharacterStyle = value; }
    }

    public string ResponseMode
    {
        get { lock (_sync) return _data.ResponseMode; }
        set { lock (_sync) _data.ResponseMode = value; }
    }

    public bool ShowFloatingCaptions
    {
        get { lock (_sync) return _data.ShowFloatingCaptions; }
        set { lock (_sync) _data.ShowFloatingCaptions = value; }
    }

    public bool ShowSpeechCaptions
    {
        get { lock (_sync) return _data.ShowSpeechCaptions; }
        set { lock (_sync) _data.ShowSpeechCaptions = value; }
    }

    public bool SpeakEnabled
    {
        get { lock (_sync) return _data.SpeakEnabled; }
        set { lock (_sync) _data.SpeakEnabled = value; }
    }

    public bool SpeakFullReplies
    {
        get { lock (_sync) return _data.SpeakFullReplies; }
        set { lock (_sync) _data.SpeakFullReplies = value; }
    }

    public string? LastMonitorKey
    {
        get { lock (_sync) return _data.LastMonitorKey; }
        set { lock (_sync) _data.LastMonitorKey = value; }
    }

    public double QuickPanelWidth
    {
        get { lock (_sync) return _data.QuickPanelWidth; }
        set { lock (_sync) _data.QuickPanelWidth = value; }
    }

    public double QuickPanelHeight
    {
        get { lock (_sync) return _data.QuickPanelHeight; }
        set { lock (_sync) _data.QuickPanelHeight = value; }
    }

    public double UserPinnedPanelHeight
    {
        get { lock (_sync) return _data.UserPinnedPanelHeight; }
        set { lock (_sync) _data.UserPinnedPanelHeight = value; }
    }

    public void Load()
    {
        lock (_sync)
        {
            if (!File.Exists(_filePath))
            {
                _data = new UiStateData();
                return;
            }

            try
            {
                var json = File.ReadAllText(_filePath);
                _data = JsonSerializer.Deserialize<UiStateData>(json) ?? new UiStateData();
            }
            catch
            {
                _data = new UiStateData();
            }
        }
    }

    public MonitorDockPosition? GetMonitorPosition(string monitorKey)
    {
        lock (_sync)
        {
            return _data.MonitorPositions.TryGetValue(monitorKey, out var pos) ? pos : null;
        }
    }

    public void SetMonitorPosition(string monitorKey, MonitorDockPosition pos)
    {
        lock (_sync)
        {
            _data.LastMonitorKey = monitorKey;
            _data.MonitorPositions[monitorKey] = pos;
        }

        Save();
    }

    public MonitorDockPosition? GetQuickPanelPosition(string monitorKey)
    {
        lock (_sync)
        {
            return _data.QuickPanelPositions.TryGetValue(monitorKey, out var pos) ? pos : null;
        }
    }

    public void SetQuickPanelPosition(string monitorKey, MonitorDockPosition pos)
    {
        lock (_sync)
        {
            _data.QuickPanelPositions[monitorKey] = pos;
        }

        Save();
    }

    public void Save()
    {
        lock (_sync)
        {
            try
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var json = JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_filePath, json);
            }
            catch
            {
                // Best-effort UI placement persistence.
            }
        }
    }
}
