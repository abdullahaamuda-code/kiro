using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.States;
using PersonalPcAgent.Core.Tools;
using PersonalPcAgent.Desktop.Controls;
using PersonalPcAgent.Desktop.Interop;
using PersonalPcAgent.Desktop.Services;
using PersonalPcAgent.Desktop.Themes;
using PersonalPcAgent.Desktop.Views;
using PersonalPcAgent.Runtime;
using Application = System.Windows.Application;

namespace PersonalPcAgent.Desktop;

public partial class App : Application
{
    private const string SummonEventName = @"Local\PersonalPcAgent.SummonSignal";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _summonSignal;
    private RegisteredWaitHandle? _summonWaitRegistration;
    private AgentRuntime? _runtime;
    private UiStateStore? _uiState;
    private GlobalHotkeyService? _hotkeyService;
    private TrayIconService? _trayService;
    private PresenceWindow? _presenceWindow;
    private QuickPanelWindow? _quickPanel;
    private CommandCentreWindow? _commandCentre;
    private ScreenWatchService? _screenWatch;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            _runtime?.Logger.Error("UI", "Unhandled UI exception.", args.Exception);
            args.Handled = true;
            _quickPanel?.ShowErrorVisualState($"Unexpected UI issue: {args.Exception.Message}");
        };

        var captureArg = e.Args.FirstOrDefault(a => a.StartsWith("--capture-views=", StringComparison.OrdinalIgnoreCase));
        var isCaptureRun = captureArg is not null;

        if (!isCaptureRun)
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\PersonalPcAgent.SingleInstance", out var createdNew);
            if (!createdNew)
            {
                if (EventWaitHandle.TryOpenExisting(SummonEventName, out var existingSignal))
                {
                    existingSignal.Set();
                    existingSignal.Dispose();
                }

                Shutdown();
                return;
            }

            _summonSignal = new EventWaitHandle(false, EventResetMode.AutoReset, SummonEventName);
            _summonWaitRegistration = ThreadPool.RegisterWaitForSingleObject(
                _summonSignal,
                (_, _) => Dispatcher.InvokeAsync(async () => await SummonQuickPanelIfHiddenAsync()),
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }

        _runtime = new AgentRuntime();
        _uiState = new UiStateStore(_runtime.Paths.RootDirectory);
        _uiState.Load();
        _runtime.SpeakFullReplies = _uiState.SpeakFullReplies;

        var initialTheme = string.Equals(_uiState.Theme, "Light", StringComparison.OrdinalIgnoreCase)
            ? AppThemeMode.Light
            : AppThemeMode.Dark;
        ThemeManager.ApplyTheme(initialTheme);

        _hotkeyService = new GlobalHotkeyService();
        _trayService = new TrayIconService();

        _runtime.StateMachine.StateChanged += OnStateChanged;
        _trayService.ToggleQuickPanelRequested += async (_, _) => await ToggleQuickPanelAsync();
        _trayService.TogglePresenceRequested += async (_, _) => await TogglePresenceVisibilityAsync();
        _trayService.ToggleScreenWatchRequested += (_, _) => _screenWatch?.ToggleWatch();
        _trayService.OpenCommandCentreRequested += async (_, _) => await OpenCommandCentreAsync(null);
        _trayService.StopOperationRequested += (_, _) => _runtime.CancelActiveOperation();
        _trayService.ExitRequested += async (_, _) => await ShutdownCleanlyAsync();

        _hotkeyService.HotkeyPressed += async (_, _) => await ToggleQuickPanelAsync();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        try
        {
            await _runtime.InitializeAsync();
        }
        catch (Exception ex)
        {
            _runtime.Logger.Error("Runtime", "Failed to initialize runtime.", ex);
            await ShutdownCleanlyAsync();
            return;
        }

        _commandCentre = new CommandCentreWindow(
            _runtime,
            _hotkeyService,
            _uiState,
            SummonQuickPanelIfHiddenAsync,
            () =>
            {
                _presenceWindow?.SyncCharacterStyle();
                _quickPanel?.SyncCharacterStyle();
            },
            async mode =>
            {
                _presenceWindow?.SyncHoverButtonsForMode();
                if (_quickPanel is null) return;
                if (string.Equals(mode, "FloatingCompanion", StringComparison.OrdinalIgnoreCase))
                {
                    if (_quickPanel.IsVisible)
                    {
                        await _quickPanel.DismissAsync();
                    }
                }
                else
                {
                    await SummonQuickPanelIfHiddenAsync();
                }
            },
            () => _presenceWindow?.SyncCaptionsPreference(),
            preset => _screenWatch?.SetPreset(preset, flashPreview: true));
        _quickPanel = new QuickPanelWindow(
            _runtime,
            _uiState,
            OpenCommandCentreAsync,
            mode => _presenceWindow?.SetOverrideVisualMode(mode),
            () => _presenceWindow?.SyncSpeakToggleUi(),
            () => _screenWatch?.StartWatch());

        _presenceWindow = new PresenceWindow(
            _runtime,
            _uiState,
            ToggleQuickPanelAsync,
            () => OpenCommandCentreAsync(null),
            () => _quickPanel?.IsVisible == true,
            () =>
            {
                _uiState.SpeakEnabled = !_uiState.SpeakEnabled;
                _uiState.Save();
                _quickPanel?.UpdateSpeakToggleUi();
                return _uiState.SpeakEnabled;
            },
            (provider, reason) => Dispatcher.InvokeAsync(async () =>
            {
                await SummonQuickPanelIfHiddenAsync();
                _quickPanel.PromptForMissingKey(provider, reason);
            }),
            async req =>
            {
                await SummonQuickPanelIfHiddenAsync();
                _quickPanel.ShowAsyncApprovalRequest(req);
            },
            () => _screenWatch?.ToggleWatch(),
            () => _screenWatch?.HandleOrbClickDuringCall());

        _screenWatch = new ScreenWatchService(_presenceWindow, _runtime, _uiState.GlowPreset);
        _runtime.CapturePreviewCaptured += (_, _) =>
            _ = Dispatcher.InvokeAsync(async () =>
            {
                if (_screenWatch is not null)
                {
                    await _screenWatch.FlashScreenshotAsync();
                }
            });
        _runtime.AudioInputFrame += (_, bands) => _screenWatch?.FeedAudioBands(bands);

        _runtime.ApprovalRequested += OnApprovalRequested;

        var hotkeyOk = _hotkeyService.TryRegisterDefault();
        if (!hotkeyOk)
        {
            _runtime.Logger.Warn("Hotkey", _hotkeyService.ConflictMessage ?? "Hotkey registration failed.");
            _quickPanel.SetHotkeyWarning(_hotkeyService.ConflictMessage);
        }

        _trayService.UpdateRuntimeState(_runtime.StateMachine.CurrentState, _hotkeyService.ActiveBindingLabel);

        if (isCaptureRun)
        {
            var outDir = captureArg!["--capture-views=".Length..].Trim('"');
            try
            {
                await RunVisualVerificationCaptureAsync(outDir);
            }
            catch (Exception ex)
            {
                _runtime.Logger.Error("UI", "Capture verification failed.", ex);
            }
            finally
            {
                await ShutdownCleanlyAsync();
            }
            return;
        }

        var startHidden = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        if (!startHidden)
        {
            // Dock floating presence character to monitor edge/corner (never centered).
            _presenceWindow.EnsureDockedAndVisible();
            _runtime.Logger.Info("UI", $"Presence docked: Left={_presenceWindow.Left:0.#}, Top={_presenceWindow.Top:0.#}.");

            if (!string.Equals(_uiState.ResponseMode, "FloatingCompanion", StringComparison.OrdinalIgnoreCase))
            {
                var hint = hotkeyOk
                    ? $"Press {_hotkeyService.ActiveBindingLabel} anytime to toggle Kiro (Esc to hide)."
                    : null;
                await _quickPanel.SummonAsync(foregroundSnapshot: null, startupHint: hint);
            }
        }

        _ = Dispatcher.InvokeAsync(() => _trayService?.EnsureVisible(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private async Task TogglePresenceVisibilityAsync()
    {
        if (_presenceWindow is null)
        {
            return;
        }

        if (_presenceWindow.IsVisible)
        {
            if (_quickPanel is { IsVisible: true })
            {
                await _quickPanel.DismissAsync();
            }

            _presenceWindow.Hide();
        }
        else
        {
            _presenceWindow.EnsureDockedAndVisible();
        }
    }

    private async Task SummonQuickPanelIfHiddenAsync()
    {
        if (_quickPanel is null || _presenceWindow is null)
        {
            return;
        }

        _presenceWindow.EnsureDockedAndVisible();
        if (!_quickPanel.IsVisible)
        {
            var panelHwnd = new WindowInteropHelper(_quickPanel).Handle;
            var fg = NativeMethods.CaptureForegroundSnapshot(panelHwnd);
            await _quickPanel.SummonAsync(fg);
        }
        else
        {
            _quickPanel.Activate();
        }
    }

    private async Task ToggleQuickPanelAsync()
    {
        if (_quickPanel is null || _presenceWindow is null)
        {
            return;
        }

        _presenceWindow.EnsureDockedAndVisible();
        if (_quickPanel.IsVisible)
        {
            await _quickPanel.DismissAsync();
        }
        else
        {
            var panelHwnd = new WindowInteropHelper(_quickPanel).Handle;
            var fg = NativeMethods.CaptureForegroundSnapshot(panelHwnd);
            await _quickPanel.SummonAsync(fg);
        }
    }

    private void OnApprovalRequested(object? sender, ApprovalRequest request)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            if (_quickPanel is null || _presenceWindow is null || _uiState is null)
            {
                return;
            }

            if (_quickPanel.IsVisible)
            {
                _quickPanel.ShowAsyncApprovalRequest(request);
                return;
            }

            var preferPopup = string.Equals(_uiState.ResponseMode, "WithPopup", StringComparison.OrdinalIgnoreCase)
                              && !(_runtime?.IsFloatingInitiatedTurn ?? false);
            if (preferPopup)
            {
                await SummonQuickPanelIfHiddenAsync();
                _quickPanel.ShowAsyncApprovalRequest(request);
            }
            else
            {
                _presenceWindow.EnsureDockedAndVisible();
                _presenceWindow.ShowAsyncApprovalRequest(request);
            }
        });
    }

    private async Task OpenCommandCentreAsync(string? sectionTag)
    {
        if (_commandCentre is null)
        {
            return;
        }

        await _commandCentre.RefreshAsync();
        if (!string.IsNullOrWhiteSpace(sectionTag))
        {
            _commandCentre.NavigateToSection(sectionTag);
        }

        if (!_commandCentre.IsVisible)
        {
            _commandCentre.Show();
        }

        if (_commandCentre.WindowState == WindowState.Minimized)
        {
            _commandCentre.WindowState = WindowState.Normal;
        }

        _commandCentre.Activate();
    }

    private void OnStateChanged(object? sender, RuntimeStateTransition transition)
    {
        if (_trayService is not null && _hotkeyService is not null)
        {
            Dispatcher.InvokeAsync(() =>
                _trayService.UpdateRuntimeState(transition.CurrentState, _hotkeyService.ActiveBindingLabel));
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _presenceWindow?.ReclampForDisplayChange();
            if (_quickPanel is { IsVisible: true })
            {
                _quickPanel.RepositionCenteredOrSaved();
            }
        });
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend && _quickPanel is { IsVisible: true })
        {
            Dispatcher.InvokeAsync(async () => await _quickPanel.DismissAsync());
        }
    }

    private async Task RunVisualVerificationCaptureAsync(string outDir)
    {
        if (_presenceWindow is null || _quickPanel is null || _commandCentre is null || _runtime is null || _uiState is null)
        {
            return;
        }

        Directory.CreateDirectory(outDir);

        // Temporarily ensure unpinned compact/expanded layout for clean capture without modifying user's saved file
        var origPinned = _uiState.UserPinnedPanelHeight;
        _uiState.UserPinnedPanelHeight = 0;

        _presenceWindow.EnsureDockedAndVisible();
        await Task.Delay(350);

        // 0. Compact floating bar (before messages expand it)
        await _quickPanel.SummonAsync(null, null, forceCenter: true);
        await Task.Delay(350);
        CaptureScreenRegionForPresenceAndPanel(Path.Combine(outDir, "00-compact-bar.png"));

        // 1. Idle (corner-docked presence + expanded chat bar with Markdig Table, Named Link, Code & Bullets)
        _quickPanel.AddUserMessageBubble("compare dotnet 8 vs 9 wpf");
        _quickPanel.AddAssistantMessageBubble(
            "## WPF Desktop Updates\n\n" +
            "| Feature | .NET 8 | .NET 9 |\n" +
            "| :--- | :--- | :--- |\n" +
            "| Theme API | Community | Fluent native |\n" +
            "| DPI Scaling | `PerMonitorV2` | `PerMonitorV2` |\n\n" +
            "- See [What's new in WPF](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/whats-new/net90) for full notes.\n" +
            "- Works cleanly inside Kiro's floating and chat surfaces.\n\n" +
            "```powershell\ndotnet build PersonalPcAgent.sln\n```");
        await Task.Delay(400);
        CaptureScreenRegionForPresenceAndPanel(Path.Combine(outDir, "01-idle.png"));

        // 2. Listening
        _runtime.StateMachine.TryTransition(AgentRuntimeState.Listening, "Visual capture: Listening", out _);
        _presenceWindow.SetOverrideVisualMode(PresenceVisualMode.Listening);
        await Task.Delay(350);
        CaptureScreenRegionForPresenceAndPanel(Path.Combine(outDir, "02-listening.png"));

        // 3. Thinking (thoughtful gaze, NO speaking bars)
        _runtime.StateMachine.TryTransition(AgentRuntimeState.Interpreting, "Visual capture: Thinking", out _);
        _presenceWindow.SetOverrideVisualMode(PresenceVisualMode.Thinking);
        await Task.Delay(350);
        CaptureScreenRegionForPresenceAndPanel(Path.Combine(outDir, "03-thinking.png"));

        // 3b. Speaking (voice bars appear ONLY while speaking)
        _runtime.StateMachine.TryTransition(AgentRuntimeState.Speaking, "Visual capture: Speaking", out _);
        _presenceWindow.SetOverrideVisualMode(PresenceVisualMode.Speaking);
        await Task.Delay(300);
        CaptureScreenRegionForPresenceAndPanel(Path.Combine(outDir, "03b-speaking.png"));

        // 3c. Floating Companion Hover Actions + Listening Caption Bubble (Popup Hidden — verify zero overlap)
        _runtime.StateMachine.TryTransition(AgentRuntimeState.Listening, "Visual capture: Floating hover", out _);
        _presenceWindow.SetOverrideVisualMode(PresenceVisualMode.Listening);
        _presenceWindow.SetCaptureFloatingPreview(true, "Listening... click Mic again to send");
        await Task.Delay(250);
        CaptureWindowBounds(_presenceWindow, Path.Combine(outDir, "03c-floating-companion.png"));
        _presenceWindow.SetCaptureFloatingPreview(false);

        // 3d. ReadingPage unique visual state (micro lines + tracking gaze)
        _presenceWindow.SetOverrideVisualMode(PresenceVisualMode.ReadingPage);
        _presenceWindow.SetCaptureFloatingPreview(false);
        await Task.Delay(250);
        CaptureWindowBounds(_presenceWindow, Path.Combine(outDir, "03d-reading-page.png"));

        // 3g. Searching unique visual state (determined brows + blue-teal radar)
        _presenceWindow.SetOverrideVisualMode(PresenceVisualMode.Searching);
        await Task.Delay(250);
        CaptureWindowBounds(_presenceWindow, Path.Combine(outDir, "03g-searching.png"));

        // 3h. Verifying unique visual state (crisp checkmark inside visor)
        _presenceWindow.SetOverrideVisualMode(PresenceVisualMode.Verifying);
        await Task.Delay(250);
        CaptureWindowBounds(_presenceWindow, Path.Combine(outDir, "03h-verifying-check.png"));

        // 3e. Headless Floating Approval Card above Kiro (Async ApprovalRequest preview)
        _presenceWindow.ShowAsyncApprovalRequest(new ApprovalRequest(
            ApprovalId: "preview-floating",
            ToolName: "fs.edit_file",
            Title: "Edit config file",
            TargetScope: "src/config/settings.json",
            RiskLevel: ToolPermissionClass.ReversibleLocalMutation,
            CanApproveForSession: true,
            Reason: "Update default search timeout to 15s."));
        await Task.Delay(250);
        CaptureWindowBounds(_presenceWindow, Path.Combine(outDir, "03e-floating-approval.png"));
        _presenceWindow.ClearFloatingApproval();

        // 3f. Floating 2-3 Line Rolling Teleprompter + Read full reply button
        _presenceWindow.SetOverrideVisualMode(PresenceVisualMode.Speaking);
        _presenceWindow.SetCaptureFloatingPreview(true, ".NET 9 brings native Fluent theming while keeping PerMonitorV2 DPI scaling.", showReadFullButton: true);
        await Task.Delay(250);
        CaptureWindowBounds(_presenceWindow, Path.Combine(outDir, "03f-teleprompter-long.png"));
        _presenceWindow.SetCaptureFloatingPreview(false);

        // 4. Awaiting Approval (Headed Approval Card with ToolName + Risk Badge + Session Option)
        _runtime.StateMachine.TryTransition(AgentRuntimeState.Idle, "Reset before approval", out _);
        _quickPanel.ShowAsyncApprovalRequest(new ApprovalRequest(
            ApprovalId: "preview-headed",
            ToolName: "process.run",
            Title: "Run build & tests",
            TargetScope: "dotnet test PersonalPcAgent.sln",
            RiskLevel: ToolPermissionClass.LowRiskLocalAction,
            CanApproveForSession: true,
            Reason: "Verify all 29 tests after editing file."));
        await Task.Delay(350);
        CaptureScreenRegionForPresenceAndPanel(Path.Combine(outDir, "04-approval.png"));

        // 5. Error
        _runtime.ResolveAwaitingApprovalState(approved: false);
        await Task.Delay(80);
        _quickPanel.ShowErrorVisualState("Couldn't reach the search endpoint right now. Add a Tavily or Brave key in Settings > Keys to continue.");
        await Task.Delay(350);
        CaptureScreenRegionForPresenceAndPanel(Path.Combine(outDir, "05-error.png"));

        await _quickPanel.DismissAsync();
        _presenceWindow.Hide();

        // 6. Command Centre Home
        await OpenCommandCentreAsync("Home");
        await Task.Delay(450);
        CaptureWindowBounds(_commandCentre, Path.Combine(outDir, "06-command-centre-home.png"));

        // 7. Command Centre Settings > Keys
        await OpenCommandCentreAsync("Keys");
        await Task.Delay(450);
        CaptureWindowBounds(_commandCentre, Path.Combine(outDir, "07-settings-keys.png"));

        // 8. Command Centre Providers & Search (with live search provider check)
        await OpenCommandCentreAsync("Providers");
        await _commandCentre.RunSearchTestAsync();
        await Task.Delay(350);
        CaptureWindowBounds(_commandCentre, Path.Combine(outDir, "08-providers-search.png"));

        // 9. Command Centre Appearance & Styles
        await OpenCommandCentreAsync("Appearance");
        await Task.Delay(400);
        CaptureWindowBounds(_commandCentre, Path.Combine(outDir, "09-appearance-styles.png"));

        // 10. Command Centre Workspaces & Approved Folder Permissions
        await OpenCommandCentreAsync("Workspaces");
        await Task.Delay(400);
        CaptureWindowBounds(_commandCentre, Path.Combine(outDir, "10-workspaces-permissions.png"));

        _uiState.UserPinnedPanelHeight = origPinned;
    }

    private void CaptureScreenRegionForPresenceAndPanel(string filePath)
    {
        if (_presenceWindow is null || _quickPanel is null)
        {
            return;
        }

        _presenceWindow.UpdateLayout();
        _quickPanel.UpdateLayout();

        var scale = NativeMethods.GetDpiScale(_quickPanel);
        var minX = Math.Min(_presenceWindow.Left, _quickPanel.Left) - 20;
        var minY = Math.Min(_presenceWindow.Top, _quickPanel.Top) - 20;
        var maxX = Math.Max(_presenceWindow.Left + _presenceWindow.ActualWidth, _quickPanel.Left + _quickPanel.ActualWidth) + 20;
        var maxY = Math.Max(_presenceWindow.Top + _presenceWindow.ActualHeight, _quickPanel.Top + _quickPanel.ActualHeight) + 20;

        var dipW = Math.Max(100, maxX - minX);
        var dipH = Math.Max(100, maxY - minY);

        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // Dark misty slate desktop backdrop for clear contrast verification
            var bg = new System.Windows.Media.LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(0x0D, 0x11, 0x16),
                System.Windows.Media.Color.FromRgb(0x18, 0x20, 0x28),
                45);
            dc.DrawRectangle(bg, null, new Rect(0, 0, dipW, dipH));

            DrawWindowVisual(dc, _quickPanel, _quickPanel.Left - minX, _quickPanel.Top - minY);
            DrawWindowVisual(dc, _presenceWindow, _presenceWindow.Left - minX, _presenceWindow.Top - minY);
        }

        SaveDrawingVisualToPng(dv, dipW, dipH, scale, filePath);
    }

    private static void DrawWindowVisual(System.Windows.Media.DrawingContext dc, Window win, double offsetX, double offsetY)
    {
        if (win.ActualWidth <= 0 || win.ActualHeight <= 0)
        {
            return;
        }

        if (win.Content is System.Windows.Media.Visual rootVisual)
        {
            var vb = new System.Windows.Media.VisualBrush(rootVisual) { Stretch = System.Windows.Media.Stretch.None };
            dc.DrawRectangle(vb, null, new Rect(offsetX, offsetY, win.ActualWidth, win.ActualHeight));
        }
    }

    private static void CaptureWindowBounds(Window window, string filePath)
    {
        window.UpdateLayout();
        var scale = NativeMethods.GetDpiScale(window);
        var w = Math.Max(100, window.ActualWidth);
        var h = Math.Max(100, window.ActualHeight);

        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var isTransparent = window.AllowsTransparency || window.Background is null ||
                                (window.Background is System.Windows.Media.SolidColorBrush sb && sb.Color.A == 0);
            var bgBrush = isTransparent
                ? (System.Windows.Media.Brush)new System.Windows.Media.LinearGradientBrush(
                    System.Windows.Media.Color.FromRgb(0x0D, 0x11, 0x16),
                    System.Windows.Media.Color.FromRgb(0x18, 0x20, 0x28),
                    45)
                : window.Background!;
            dc.DrawRectangle(bgBrush, null, new Rect(0, 0, w, h));
            if (window.Content is System.Windows.Media.Visual rootVisual)
            {
                var vb = new System.Windows.Media.VisualBrush(rootVisual) { Stretch = System.Windows.Media.Stretch.None };
                dc.DrawRectangle(vb, null, new Rect(0, 0, w, h));
            }
        }

        SaveDrawingVisualToPng(dv, w, h, scale, filePath);
    }

    private static void SaveDrawingVisualToPng(
        System.Windows.Media.DrawingVisual dv,
        double dipWidth,
        double dipHeight,
        double dpiScale,
        string filePath)
    {
        var pxW = Math.Max(1, (int)Math.Ceiling(dipWidth * dpiScale));
        var pxH = Math.Max(1, (int)Math.Ceiling(dipHeight * dpiScale));
        var dpi = 96.0 * dpiScale;

        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
            pxW, pxH, dpi, dpi, System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(dv);

        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    private async Task ShutdownCleanlyAsync()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        _summonWaitRegistration?.Unregister(null);
        _summonSignal?.Dispose();

        if (_runtime is not null)
        {
            await _runtime.DismissSessionAsync();
        }

        _commandCentre?.AllowCloseForShutdown();
        _commandCentre?.Close();
        _screenWatch?.Dispose();
        _quickPanel?.Close();
        _presenceWindow?.Close();
        _hotkeyService?.Dispose();
        _trayService?.Dispose();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
