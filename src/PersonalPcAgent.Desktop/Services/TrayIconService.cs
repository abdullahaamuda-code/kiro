using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using PersonalPcAgent.Core.States;

namespace PersonalPcAgent.Desktop.Services;

/// <summary>
/// Manages the restrained Windows system tray presence, Kiro orb icon, Explorer-restart recovery, and context menu.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _idleIcon;
    private readonly Icon _activeIcon;
    private readonly Icon _attentionIcon;
    private readonly TaskbarCreatedWindow _taskbarListener;
    private bool _disposed;

    public event EventHandler? ToggleQuickPanelRequested;
    public event EventHandler? TogglePresenceRequested;
    public event EventHandler? ToggleScreenWatchRequested;
    public event EventHandler? OpenCommandCentreRequested;
    public event EventHandler? StopOperationRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService()
    {
        _idleIcon = CreateKiroOrbIcon(Color.FromArgb(148, 224, 214), Color.FromArgb(20, 25, 31));
        _activeIcon = CreateKiroOrbIcon(Color.FromArgb(79, 214, 198), Color.FromArgb(16, 26, 30));
        _attentionIcon = CreateKiroOrbIcon(Color.FromArgb(230, 168, 86), Color.FromArgb(24, 22, 20));

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open / Hide Kiro Chat", null, (_, _) => ToggleQuickPanelRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("Show / Hide Floating Kiro", null, (_, _) => TogglePresenceRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("Start / Stop Screen Watch", null, (_, _) => ToggleScreenWatchRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("Kiro Command Centre", null, (_, _) => OpenCommandCentreRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("Stop Current Task", null, (_, _) => StopOperationRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit Kiro", null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        _notifyIcon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = "Kiro — Starting",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ToggleQuickPanelRequested?.Invoke(this, EventArgs.Empty);
            }
        };

        _taskbarListener = new TaskbarCreatedWindow(() => EnsureVisible());
    }

    public void EnsureVisible()
    {
        if (_disposed)
        {
            return;
        }

        // Re-assert shell tray registration if Explorer started slowly or restarted.
        _notifyIcon.Visible = false;
        _notifyIcon.Visible = true;
    }

    public void UpdateRuntimeState(AgentRuntimeState state, string hotkeyLabel)
    {
        if (_disposed)
        {
            return;
        }

        _notifyIcon.Icon = state switch
        {
            AgentRuntimeState.Listening or AgentRuntimeState.Interpreting or AgentRuntimeState.Planning
                or AgentRuntimeState.Executing or AgentRuntimeState.Verifying or AgentRuntimeState.Speaking => _activeIcon,
            AgentRuntimeState.AwaitingApproval or AgentRuntimeState.Error or AgentRuntimeState.Offline => _attentionIcon,
            _ => _idleIcon
        };

        var friendlyState = state switch
        {
            AgentRuntimeState.AwaitingApproval => "Approval needed",
            AgentRuntimeState.Idle => "Ready",
            _ => state.ToString()
        };
        var tip = $"Kiro — {friendlyState} ({hotkeyLabel})";
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public void ShowNotice(string title, string message, ToolTipIcon icon = ToolTipIcon.Info)
    {
        // Tray balloon pop-ups intentionally suppressed; actionable notices are shown inside the app UI.
    }

    private static Icon CreateKiroOrbIcon(Color eyeAccentColor, Color shellColor)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Dark circular Kiro orb body with subtle accent rim
        using var outerBrush = new SolidBrush(shellColor);
        g.FillEllipse(outerBrush, 2f, 2f, 28f, 28f);

        using var rimPen = new Pen(Color.FromArgb(190, eyeAccentColor), 1.8f);
        g.DrawEllipse(rimPen, 2.2f, 2.2f, 27.6f, 27.6f);

        // Inner dark visor recess
        using var visorPath = CreateRoundedRect(6f, 9f, 20f, 14f, 6.5f);
        using var visorBrush = new SolidBrush(Color.FromArgb(10, 14, 18));
        g.FillPath(visorBrush, visorPath);

        // Glowing twin visor eyes
        using var eyeGlowBrush = new SolidBrush(Color.FromArgb(85, eyeAccentColor));
        using var leftGlow = CreateRoundedRect(8.5f, 11.5f, 6f, 9f, 3f);
        using var rightGlow = CreateRoundedRect(17.5f, 11.5f, 6f, 9f, 3f);
        g.FillPath(eyeGlowBrush, leftGlow);
        g.FillPath(eyeGlowBrush, rightGlow);

        using var eyeBrush = new SolidBrush(eyeAccentColor);
        using var leftEye = CreateRoundedRect(9.5f, 12.5f, 4f, 7f, 2f);
        using var rightEye = CreateRoundedRect(18.5f, 12.5f, 4f, 7f, 2f);
        g.FillPath(eyeBrush, leftEye);
        g.FillPath(eyeBrush, rightEye);

        var hIcon = bmp.GetHicon();
        try
        {
            using var transient = Icon.FromHandle(hIcon);
            return (Icon)transient.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        var d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _taskbarListener.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _idleIcon.Dispose();
        _activeIcon.Dispose();
        _attentionIcon.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    private sealed class TaskbarCreatedWindow : NativeWindow, IDisposable
    {
        private readonly uint _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
        private readonly Action _onTaskbarCreated;

        public TaskbarCreatedWindow(Action onTaskbarCreated)
        {
            _onTaskbarCreated = onTaskbarCreated;
            // Top-level zero-size hidden window (not HWND_MESSAGE) so broadcast TaskbarCreated messages arrive.
            CreateHandle(new CreateParams { Caption = "KiroTrayMonitor" });
        }

        protected override void WndProc(ref Message m)
        {
            if (_taskbarCreatedMessage != 0 && m.Msg == (int)_taskbarCreatedMessage)
            {
                _onTaskbarCreated();
            }

            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }
}
