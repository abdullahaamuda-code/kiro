using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.States;
using PersonalPcAgent.Desktop.Interop;
using PersonalPcAgent.Desktop.Services;
using PersonalPcAgent.Desktop.Themes;
using PersonalPcAgent.Providers;
using PersonalPcAgent.Runtime;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;

namespace PersonalPcAgent.Desktop.Views;

public partial class CommandCentreWindow : Window
{
    private readonly AgentRuntime _runtime;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly UiStateStore _uiState;
    private readonly Func<Task> _summonQuickPanel;
    private readonly Action? _onCharacterStyleChanged;
    private readonly Func<string, Task>? _onResponseModeChanged;
    private readonly Action? _onFloatingCaptionsChanged;
    private readonly Action<string>? _onGlowPresetChanged;

    private bool _allowExit;
    private bool _isInitializingThemeUi = true;
    private IReadOnlyList<MemoryRecord> _loadedMemories = [];
    private IReadOnlyList<CartesiaVoiceInfo> _loadedVoices = [];
    private IReadOnlyList<string> _fetchedLlmModels = [];
    private string? _editingLlmProfileId;
    private readonly Dictionary<string, string> _keyTestMessages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool?> _keyTestPassed = new(StringComparer.OrdinalIgnoreCase);

    private sealed record KeyTargetOption(string TargetId, string DisplayName, ManagedKeyProvider ProviderKind, string? LlmProfileId, ApiKeyPool Pool);

    public CommandCentreWindow(
        AgentRuntime runtime,
        GlobalHotkeyService hotkeyService,
        UiStateStore uiState,
        Func<Task> summonQuickPanel,
        Action? onCharacterStyleChanged = null,
        Func<string, Task>? onResponseModeChanged = null,
        Action? onFloatingCaptionsChanged = null,
        Action<string>? onGlowPresetChanged = null)
    {
        InitializeComponent();
        Backdrop.Attach(this, BackdropKind.MicaAlt);
        _runtime = runtime;
        _hotkeyService = hotkeyService;
        _uiState = uiState;
        _summonQuickPanel = summonQuickPanel;
        _onCharacterStyleChanged = onCharacterStyleChanged;
        _onResponseModeChanged = onResponseModeChanged;
        _onFloatingCaptionsChanged = onFloatingCaptionsChanged;
        _onGlowPresetChanged = onGlowPresetChanged;

        _isInitializingThemeUi = true;
        if (string.Equals(_uiState.Theme, "Light", StringComparison.OrdinalIgnoreCase))
        {
            LightThemeRadio.IsChecked = true;
        }
        else
        {
            DarkThemeRadio.IsChecked = true;
        }

        if (string.Equals(_uiState.ResponseMode, "FloatingCompanion", StringComparison.OrdinalIgnoreCase))
        {
            FloatingCompanionModeRadio.IsChecked = true;
        }
        else
        {
            WithPopupModeRadio.IsChecked = true;
        }
        FloatingCaptionsCheck.IsChecked = _uiState.ShowFloatingCaptions;
        SpeechCaptionsCheck.IsChecked = _uiState.ShowSpeechCaptions;
        SpeakFullRepliesCheck.IsChecked = _uiState.SpeakFullReplies;

        switch (_uiState.GlowPreset?.ToLowerInvariant())
        {
            case "glacier": GlowGlacierRadio.IsChecked = true; break;
            case "lantern": GlowLanternRadio.IsChecked = true; break;
            case "sagefog": GlowSageFogRadio.IsChecked = true; break;
            default: GlowMistTealRadio.IsChecked = true; break;
        }
        _isInitializingThemeUi = false;

        SyncPermissionModeUi();
        ApplyCharacterStyleLocally();
    }

    public void AllowCloseForShutdown() => _allowExit = true;

    public void NavigateToSection(string sectionTag)
    {
        switch (sectionTag)
        {
            case "Home":
            case "General":
            case "Appearance":
                NavHome.IsChecked = true;
                break;
            case "Providers":
            case "Keys":
                NavProviders.IsChecked = true;
                break;
            case "Workspaces":
            case "Folders":
                NavWorkspaces.IsChecked = true;
                break;
            case "Memory":
                NavMemory.IsChecked = true;
                break;
            case "Activity":
            case "System":
                NavActivity.IsChecked = true;
                break;
        }
    }

    public async Task RefreshAsync()
    {
        var diag = await _runtime.GetDiagnosticsSnapshotAsync();
        RailStateSubtitle.Text = $"{diag.RuntimeState} · Kiro Companion";
        RailHotkeyText.Text = $"Hotkey: {_hotkeyService.ActiveBindingLabel}";
        RailCharacter.SetRuntimeState(diag.RuntimeState);
        ApplyCharacterStyleLocally();

        var sb = new StringBuilder();
        sb.AppendLine($"State:              {diag.RuntimeState}");
        sb.AppendLine($"Hotkey:             {_hotkeyService.ActiveBindingLabel} ({(_hotkeyService.IsRegistered ? "Registered" : "Conflict")})");
        if (!string.IsNullOrWhiteSpace(_hotkeyService.ConflictMessage))
        {
            sb.AppendLine($"Hotkey Notice:      {_hotkeyService.ConflictMessage}");
        }
        sb.AppendLine($"Data Directory:     {diag.DataDirectory}");
        sb.AppendLine($"Database Path:      {diag.DatabasePath}");
        sb.AppendLine($"SQLite Integrity:   {(diag.DatabaseIntegrityOk ? "OK" : "FAILED")}");
        sb.AppendLine($"FTS5 Available:     {diag.Fts5Enabled}");
        sb.AppendLine($"Workspaces / Tasks: {diag.WorkspaceCount} / {diag.TaskCount}");
        sb.AppendLine($"Active Session:     {diag.ActiveSessionId ?? "None (fresh on next summon)"}");
        sb.AppendLine($"Active Workspace:   {diag.ActiveWorkspaceName ?? "Unassigned"}");
        DiagnosticsBox.Text = sb.ToString();

        var workspaces = await _runtime.Store.ListWorkspacesAsync();
        _loadedMemories = await _runtime.Store.ListMemoriesAsync();
        var summaries = await _runtime.Store.ListRecentSummariesAsync(null, 20);
        var tasks = await _runtime.Store.ListTasksAsync();

        await RefreshProviderFieldsAsync();
        await RefreshKeyCardsAsync();
        SyncPermissionModeUi();
        RefreshHomeCards(diag, workspaces, tasks, _loadedMemories);
        await RefreshWorkspacesUiAsync(workspaces);
        RefreshMemoriesAndTasksUi(_loadedMemories, summaries, tasks);
        RefreshActivityAndToolsUi(diag);
    }

    private void RefreshHomeCards(
        RuntimeDiagnosticsSnapshot diag,
        IReadOnlyList<Workspace> workspaces,
        IReadOnlyList<TaskRecord> tasks,
        IReadOnlyList<MemoryRecord> memories)
    {
        var activeLlmPool = _runtime.GetActiveLlmKeyPool();

        HomeHeroTitle.Text = diag.RuntimeState == AgentRuntimeState.Idle
            ? "Kiro is ready"
            : $"Kiro · {diag.RuntimeState}";
        HomeHeroSubtitle.Text = $"Active workspace: {diag.ActiveWorkspaceName ?? "Auto"} · {workspaces.Count} workspace(s) · {memories.Count} memor{(memories.Count == 1 ? "y" : "ies")} · Hotkey {_hotkeyService.ActiveBindingLabel}";

        HomeReadinessList.Children.Clear();
        var activeProfile = _runtime.GetActiveLlmProfile();
        var llmLabel = activeProfile is not null ? $"LLM ({activeProfile.Name})" : "LLM Chat";
        AddReadinessRow(HomeReadinessList, llmLabel,
            !string.IsNullOrWhiteSpace(_runtime.CurrentProviderConfig.LlmBaseUrl) && !string.IsNullOrWhiteSpace(_runtime.CurrentProviderConfig.LlmModelId),
            activeLlmPool.HasAnyKey ? $"{_runtime.CurrentProviderConfig.LlmModelId} ready" : (!string.IsNullOrWhiteSpace(_runtime.CurrentProviderConfig.LlmBaseUrl) ? "Local/keyless endpoint set" : "Set endpoint & key"));
        AddReadinessRow(HomeReadinessList, "Tavily Search", _runtime.TavilyKeyPool.HasAnyKey, _runtime.TavilyKeyPool.HasAnyKey ? "First-class search ready" : "Optional key missing (DuckDuckGo fallback)");
        AddReadinessRow(HomeReadinessList, "Groq Whisper STT", _runtime.GroqSttKeyPool.HasAnyKey, _runtime.GroqSttKeyPool.HasAnyKey ? "Voice input ready" : "Add Groq key for mic");
        AddReadinessRow(HomeReadinessList, "Cartesia Sonic TTS", _runtime.CartesiaTtsKeyPool.HasAnyKey, _runtime.CartesiaTtsKeyPool.HasAnyKey ? "Voice output ready" : "Add Cartesia key for speech");
    }

    private void AddReadinessRow(System.Windows.Controls.Panel host, string name, bool ready, string detail)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new System.Windows.Shapes.Ellipse
        {
            Width = 8,
            Height = 8,
            Margin = new Thickness(0, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = (System.Windows.Media.Brush)FindResource(ready ? "SuccessBrush" : "WarningBrush")
        };
        Grid.SetColumn(dot, 0);

        var title = new TextBlock
        {
            Text = name,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(title, 1);

        var desc = new TextBlock
        {
            Text = detail,
            FontSize = 11.5,
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(desc, 2);

        row.Children.Add(dot);
        row.Children.Add(title);
        row.Children.Add(desc);
        host.Children.Add(row);
    }

    private async Task RefreshWorkspacesUiAsync(IReadOnlyList<Workspace> workspaces)
    {
        WorkspaceRootTargetCombo.Items.Clear();
        foreach (var w in workspaces)
        {
            WorkspaceRootTargetCombo.Items.Add(new ComboBoxItem { Content = w.Name, Tag = w.Id });
        }
        if (WorkspaceRootTargetCombo.Items.Count == 0)
        {
            WorkspaceRootTargetCombo.Items.Add(new ComboBoxItem { Content = "Personal (Auto-create)", Tag = "__auto__" });
        }
        WorkspaceRootTargetCombo.SelectedIndex = 0;

        WorkspacesItems.Items.Clear();
        WorkspacesEmptyState.Visibility = workspaces.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        WorkspacesScroll.Visibility = workspaces.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        foreach (var w in workspaces)
        {
            var roots = await _runtime.Store.GetWorkspaceRootsAsync(w.Id);

            var card = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource("InputSurfaceBrush"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var outer = new StackPanel();
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel();
            info.Children.Add(new TextBlock
            {
                Text = w.Name,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            });
            info.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(w.Description) ? "No description provided" : w.Description,
                FontSize = 12,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                Margin = new Thickness(0, 2, 0, 0)
            });

            var badge = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource("AccentSoftBrush"),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 4, 8, 4),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"{w.Kind} · {roots.Count} folder(s)",
                    FontSize = 11,
                    Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush")
                }
            };
            Grid.SetColumn(badge, 1);

            grid.Children.Add(info);
            grid.Children.Add(badge);
            outer.Children.Add(grid);

            if (roots.Count > 0)
            {
                var rootsStack = new StackPanel { Margin = new Thickness(0, 9, 0, 0) };
                foreach (var root in roots)
                {
                    var isRw = root.PermissionProfile.Equals("ReadWrite", StringComparison.OrdinalIgnoreCase);
                    var rootRow = new Border
                    {
                        Background = (System.Windows.Media.Brush)FindResource("CardSurfaceBrush"),
                        BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(7),
                        Padding = new Thickness(9, 6, 9, 6),
                        Margin = new Thickness(0, 0, 0, 5)
                    };
                    var rg = new Grid();
                    rg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    rg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    rg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    rg.Children.Add(new TextBlock
                    {
                        Text = root.CanonicalPath,
                        FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFontFamily"),
                        FontSize = 11.5,
                        Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });

                    var permBtn = new Button
                    {
                        Content = isRw ? "ReadWrite" : "ReadOnly",
                        Style = (Style)FindResource(isRw ? "AccentButton" : "ModernButton"),
                        Padding = new Thickness(9, 3, 9, 3),
                        FontSize = 11,
                        Margin = new Thickness(8, 0, 6, 0),
                        ToolTip = "Click to toggle between ReadOnly and ReadWrite"
                    };
                    var rootId = root.Id;
                    var nextPerm = isRw ? "ReadOnly" : "ReadWrite";
                    permBtn.Click += async (_, _) =>
                    {
                        await _runtime.Store.UpdateWorkspaceRootPermissionAsync(rootId, nextPerm);
                        ShowBanner($"Updated folder permission to {nextPerm}.", isError: false, isWarning: false);
                        await RefreshAsync();
                    };
                    Grid.SetColumn(permBtn, 1);

                    var rmBtn = new Button
                    {
                        Content = "Remove",
                        Style = (Style)FindResource("DangerSubtleButton"),
                        Padding = new Thickness(8, 3, 8, 3),
                        FontSize = 11
                    };
                    rmBtn.Click += async (_, _) =>
                    {
                        await _runtime.Store.RemoveWorkspaceRootAsync(rootId);
                        ShowBanner("Folder root removed.", isError: false, isWarning: false);
                        await RefreshAsync();
                    };
                    Grid.SetColumn(rmBtn, 2);

                    rg.Children.Add(permBtn);
                    rg.Children.Add(rmBtn);
                    rootRow.Child = rg;
                    rootsStack.Children.Add(rootRow);
                }
                outer.Children.Add(rootsStack);
            }

            card.Child = outer;
            WorkspacesItems.Items.Add(card);
        }
    }

    private void RefreshMemoriesAndTasksUi(IReadOnlyList<MemoryRecord> memories, IReadOnlyList<SessionSummary> summaries, IReadOnlyList<TaskRecord> tasks)
    {
        MemoriesItems.Items.Clear();
        MemoriesEmptyState.Visibility = memories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MemoriesScroll.Visibility = memories.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        foreach (var m in memories)
        {
            var card = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource("InputSurfaceBrush"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = m.Content,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            });

            var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
            metaRow.Children.Add(new TextBlock
            {
                Text = $"{m.Category} · {m.Status} · {m.SourceType}",
                FontSize = 11,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });

            if (!string.IsNullOrWhiteSpace(m.SourceId))
            {
                var shortSource = m.SourceId[..Math.Min(8, m.SourceId.Length)];
                var sessionLinkBtn = new Button
                {
                    Content = $"Session {shortSource}",
                    Style = (Style)FindResource("ModernButton"),
                    Padding = new Thickness(7, 1, 7, 1),
                    FontSize = 10.5,
                    Margin = new Thickness(8, 0, 0, 0),
                    ToolTip = "Inspect linked conversation transcript"
                };
                sessionLinkBtn.Click += async (_, _) => await OpenSessionInspectorAsync(m.SourceId);
                metaRow.Children.Add(sessionLinkBtn);
            }
            sp.Children.Add(metaRow);

            var delBtn = new Button
            {
                Content = "Delete",
                Style = (Style)FindResource("DangerSubtleButton"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
                Tag = m.Id
            };
            delBtn.Click += async (_, _) =>
            {
                await _runtime.Store.DeleteMemoryAsync(m.Id);
                ShowBanner("Memory entry removed.", isError: false, isWarning: false);
                await RefreshAsync();
            };
            Grid.SetColumn(delBtn, 1);

            grid.Children.Add(sp);
            grid.Children.Add(delBtn);
            card.Child = grid;
            MemoriesItems.Items.Add(card);
        }

        SessionSummariesItems.Items.Clear();
        SessionSummariesEmptyState.Visibility = summaries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SessionSummariesScroll.Visibility = summaries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        foreach (var s in summaries)
        {
            var card = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource("InputSurfaceBrush"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = s.SummaryText,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            });
            sp.Children.Add(new TextBlock
            {
                Text = $"{s.CreatedAtUtc.ToLocalTime():MMM dd HH:mm} · Session {s.SessionId[..Math.Min(8, s.SessionId.Length)]}",
                FontSize = 11,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(0, 3, 0, 0)
            });

            var actionsPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };

            var inspectBtn = new Button
            {
                Content = "Inspect",
                Style = (Style)FindResource("ModernButton"),
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = "View full session transcript and linked memories"
            };
            inspectBtn.Click += async (_, _) => await OpenSessionInspectorAsync(s.SessionId);

            var delBtn = new Button
            {
                Content = "Delete",
                Style = (Style)FindResource("DangerSubtleButton"),
                Tag = s.Id
            };
            delBtn.Click += async (_, _) =>
            {
                await _runtime.Store.DeleteSessionSummaryAsync(s.Id);
                ShowBanner("Session summary deleted.", isError: false, isWarning: false);
                await RefreshAsync();
            };

            actionsPanel.Children.Add(inspectBtn);
            actionsPanel.Children.Add(delBtn);
            Grid.SetColumn(actionsPanel, 1);

            grid.Children.Add(sp);
            grid.Children.Add(actionsPanel);
            card.Child = grid;
            SessionSummariesItems.Items.Add(card);
        }

        TasksItems.Items.Clear();
        TasksEmptyState.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TasksScroll.Visibility = tasks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        foreach (var t in tasks)
        {
            var card = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource("InputSurfaceBrush"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = t.Title,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            });
            sp.Children.Add(new TextBlock
            {
                Text = $"{t.Status} · Updated {t.UpdatedAtUtc.ToLocalTime():g}",
                FontSize = 11,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                Margin = new Thickness(0, 3, 0, 0)
            });
            card.Child = sp;
            TasksItems.Items.Add(card);
        }
    }

    private void RefreshActivityAndToolsUi(RuntimeDiagnosticsSnapshot diag)
    {
        LogsItems.Items.Clear();
        var logs = diag.RecentLogs.Reverse().ToList();
        LogsEmptyState.Visibility = logs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LogsScroll.Visibility = logs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        foreach (var l in logs)
        {
            LogsItems.Items.Add(new TextBlock
            {
                Text = $"{l.TimestampUtc.ToLocalTime():HH:mm:ss}  [{l.Level}]  {l.Category}: {l.Message}",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFontFamily"),
                FontSize = 11.5,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                Margin = new Thickness(0, 0, 0, 5),
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private IReadOnlyList<KeyTargetOption> BuildKeyTargetOptions()
    {
        var list = new List<KeyTargetOption>();
        var profiles = _runtime.CurrentProviderConfig.LlmProfiles;
        if (profiles.Count == 0)
        {
            list.Add(new KeyTargetOption("llm:default", "LLM (Default OpenAI-Compatible)", ManagedKeyProvider.Llm, "default", _runtime.LlmKeyPool));
        }
        else
        {
            foreach (var profile in profiles)
            {
                var isActive = string.Equals(profile.Id, _runtime.CurrentProviderConfig.ActiveLlmProfileId, StringComparison.OrdinalIgnoreCase);
                var label = isActive ? $"LLM: {profile.Name} (Active)" : $"LLM: {profile.Name}";
                list.Add(new KeyTargetOption($"llm:{profile.Id}", label, ManagedKeyProvider.Llm, profile.Id, _runtime.GetLlmKeyPool(profile.Id)));
            }
        }

        list.Add(new KeyTargetOption("groq", "Groq Whisper (STT)", ManagedKeyProvider.Groq, null, _runtime.GroqSttKeyPool));
        list.Add(new KeyTargetOption("cartesia", "Cartesia Sonic (TTS)", ManagedKeyProvider.Cartesia, null, _runtime.CartesiaTtsKeyPool));
        list.Add(new KeyTargetOption("tavily", "Tavily Web Search", ManagedKeyProvider.Tavily, null, _runtime.TavilyKeyPool));
        return list;
    }

    private async Task RefreshKeyCardsAsync()
    {
        var options = BuildKeyTargetOptions();

        KeyCardsContainer.Children.Clear();
        foreach (var opt in options)
        {
            var subtitle = opt.ProviderKind switch
            {
                ManagedKeyProvider.Llm => opt.LlmProfileId is not null && _runtime.CurrentProviderConfig.LlmProfiles.FirstOrDefault(p => p.Id == opt.LlmProfileId) is { } prof
                    ? $"{prof.BaseUrl} · model: {prof.ModelId}"
                    : "Used for chat reasoning and assistant replies with your configured endpoint.",
                ManagedKeyProvider.Groq => "Used for push-to-talk speech transcription (whisper-large-v3-turbo).",
                ManagedKeyProvider.Cartesia => "Used for optional spoken replies and voice selection.",
                ManagedKeyProvider.Tavily => "Primary search provider — fast, structured web answers with no CAPTCHA blocks.",
                _ => string.Empty
            };

            var maskedKeys = await opt.Pool.GetMaskedKeysAsync();
            KeyCardsContainer.Children.Add(BuildKeyCard(opt, subtitle, maskedKeys));
        }
    }

    private Border BuildKeyCard(
        KeyTargetOption target,
        string subtitle,
        IReadOnlyList<string> maskedKeys)
    {
        var card = new Border
        {
            Style = (Style)FindResource("CardBorder"),
            Padding = new Thickness(14, 11, 14, 11),
            Margin = new Thickness(0, 0, 0, 9)
        };

        var root = new StackPanel();

        // Header row: title + status badge
        var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock
        {
            Text = target.DisplayName,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11.5,
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            Margin = new Thickness(0, 2, 0, 0)
        });

        var hasKeys = maskedKeys.Count > 0;
        var badge = new Border
        {
            Background = (System.Windows.Media.Brush)FindResource(hasKeys ? "SuccessSoftBrush" : "InputSurfaceBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource(hasKeys ? "SuccessBrush" : "SubtleBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 4, 9, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = hasKeys ? $"{maskedKeys.Count} key(s) stored" : "No key",
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = (System.Windows.Media.Brush)FindResource(hasKeys ? "SuccessBrush" : "TextMutedBrush")
            }
        };
        Grid.SetColumn(badge, 1);

        header.Children.Add(titleStack);
        header.Children.Add(badge);
        root.Children.Add(header);

        // Masked key chips with individual Remove button
        if (maskedKeys.Count > 0)
        {
            var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            for (var i = 0; i < maskedKeys.Count; i++)
            {
                var keyIndex = i;
                var chip = new Border
                {
                    Background = (System.Windows.Media.Brush)FindResource("InputSurfaceBrush"),
                    BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 4, 6, 4),
                    Margin = new Thickness(0, 0, 8, 6)
                };

                var chipContent = new StackPanel { Orientation = Orientation.Horizontal };
                chipContent.Children.Add(new TextBlock
                {
                    Text = maskedKeys[i],
                    FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFontFamily"),
                    FontSize = 11.5,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                });

                var removeOne = new Button
                {
                    Content = "Remove",
                    Style = (Style)FindResource("DangerSubtleButton"),
                    Padding = new Thickness(7, 2, 7, 2),
                    FontSize = 10.5
                };
                removeOne.Click += async (_, _) =>
                {
                    await target.Pool.RemoveKeyAtAsync(keyIndex);
                    _keyTestMessages.Remove(target.TargetId);
                    _keyTestPassed.Remove(target.TargetId);
                    ShowBanner($"Removed masked key from {target.DisplayName}.", isError: false, isWarning: false);
                    await RefreshAsync();
                };
                chipContent.Children.Add(removeOne);
                chip.Child = chipContent;
                chips.Children.Add(chip);
            }

            root.Children.Add(chips);
        }

        // Input + Add + Test + Remove All row
        var actionGrid = new Grid();
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var pwdBox = new PasswordBox
        {
            Style = (Style)FindResource("ModernPasswordBox"),
            ToolTip = $"Paste {target.DisplayName} API key (never shown after saving)"
        };

        var addBtn = new Button
        {
            Content = "Add",
            Style = (Style)FindResource("AccentButton"),
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(14, 6, 14, 6)
        };
        addBtn.Click += async (_, _) =>
        {
            var raw = pwdBox.Password.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                ShowBanner($"Paste a key for {target.DisplayName} before clicking Add.", isError: false, isWarning: true);
                return;
            }

            await target.Pool.AddKeysAsync([raw]);
            pwdBox.Clear();
            ShowBanner($"{target.DisplayName} key encrypted and saved in DPAPI vault.", isError: false, isWarning: false);
            await RefreshAsync();
        };
        Grid.SetColumn(addBtn, 1);

        var testBtn = new Button
        {
            Content = "Test",
            Style = (Style)FindResource("ModernButton"),
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(14, 6, 14, 6)
        };
        testBtn.Click += async (_, _) =>
        {
            testBtn.IsEnabled = false;
            testBtn.Content = "Testing...";
            try
            {
                var res = target.ProviderKind == ManagedKeyProvider.Llm
                    ? await _runtime.TestLlmProfileAsync(target.LlmProfileId)
                    : await _runtime.TestProviderKeyAsync(target.ProviderKind);
                _keyTestPassed[target.TargetId] = res.Success;
                _keyTestMessages[target.TargetId] = $"{(res.Success ? "PASS" : "FAIL")} · {res.Message} ({res.ElapsedMs} ms)";
                await RefreshKeyCardsAsync();
            }
            finally
            {
                testBtn.IsEnabled = true;
                testBtn.Content = "Test";
            }
        };
        Grid.SetColumn(testBtn, 2);

        var clearBtn = new Button
        {
            Content = "Remove All",
            Style = (Style)FindResource("DangerSubtleButton"),
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(11, 6, 11, 6),
            IsEnabled = maskedKeys.Count > 0
        };
        clearBtn.Click += async (_, _) =>
        {
            await target.Pool.ClearKeysAsync();
            _keyTestMessages.Remove(target.TargetId);
            _keyTestPassed.Remove(target.TargetId);
            ShowBanner($"Cleared all {target.DisplayName} keys from DPAPI store.", isError: false, isWarning: false);
            await RefreshAsync();
        };
        Grid.SetColumn(clearBtn, 3);

        actionGrid.Children.Add(pwdBox);
        actionGrid.Children.Add(addBtn);
        actionGrid.Children.Add(testBtn);
        actionGrid.Children.Add(clearBtn);
        root.Children.Add(actionGrid);

        if (_keyTestMessages.TryGetValue(target.TargetId, out var msg))
        {
            var ok = _keyTestPassed.TryGetValue(target.TargetId, out var p) && p == true;
            root.Children.Add(new Border
            {
                Background = (System.Windows.Media.Brush)FindResource(ok ? "SuccessSoftBrush" : "DangerSoftBrush"),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 8, 0, 0),
                Child = new TextBlock
                {
                    Text = msg,
                    FontSize = 11.5,
                    Foreground = (System.Windows.Media.Brush)FindResource(ok ? "SuccessBrush" : "DangerBrush")
                }
            });
        }

        card.Child = root;
        return card;
    }

    private Task RefreshProviderFieldsAsync()
    {
        var cfg = _runtime.CurrentProviderConfig;
        RefreshSavedLlmProfilesUi(cfg);

        var editing = string.IsNullOrWhiteSpace(_editingLlmProfileId)
            ? _runtime.GetActiveLlmProfile()
            : cfg.LlmProfiles.FirstOrDefault(p => p.Id.Equals(_editingLlmProfileId, StringComparison.OrdinalIgnoreCase))
              ?? _runtime.GetActiveLlmProfile();

        if (editing is not null)
        {
            _editingLlmProfileId = editing.Id;
            LlmProfileNameBox.Text = editing.Name;
            LlmBaseUrlBox.Text = editing.BaseUrl;
            LlmModelIdBox.Text = editing.ModelId;
            LlmVisionCheck.IsChecked = editing.SupportsVision;
            LlmToolsCheck.IsChecked = editing.SupportsToolCalls;
            LlmContextWindowBox.Text = (editing.MaxContextTokens > 0 ? editing.MaxContextTokens : 128_000).ToString();
        }
        else
        {
            LlmProfileNameBox.Text = string.Empty;
            LlmBaseUrlBox.Text = cfg.LlmBaseUrl;
            LlmModelIdBox.Text = cfg.LlmModelId;
            LlmVisionCheck.IsChecked = cfg.LlmSupportsVision;
            LlmToolsCheck.IsChecked = cfg.LlmSupportsToolCalls;
            LlmContextWindowBox.Text = (cfg.LlmMaxContextTokens > 0 ? cfg.LlmMaxContextTokens : 128_000).ToString();
        }

        VisionModelBox.Text = cfg.VisionModelId;
        SttModelBox.Text = string.IsNullOrWhiteSpace(cfg.SttModelId) ? "whisper-large-v3-turbo" : cfg.SttModelId;
        SttLangBox.Text = string.IsNullOrWhiteSpace(cfg.SttLanguage) ? "en" : cfg.SttLanguage;

        TtsModelBox.Text = string.IsNullOrWhiteSpace(cfg.TtsModelId) ? "sonic-3.6" : cfg.TtsModelId;
        TtsVoiceIdBox.Text = cfg.TtsVoiceId;
        SearXngUrlBox.Text = cfg.SearXngBaseUrl;

        var targetTag = cfg.SearchEngine switch
        {
            "Tavily" => "Tavily",
            "SearXNG" => "SearXNG",
            "DuckDuckGo" => "DuckDuckGo",
            _ => "Auto"
        };
        foreach (ComboBoxItem item in SearchEngineCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), targetTag, StringComparison.OrdinalIgnoreCase))
            {
                SearchEngineCombo.SelectedItem = item;
                break;
            }
        }

        return Task.CompletedTask;
    }

    private void RefreshSavedLlmProfilesUi(ProviderConfig cfg)
    {
        SavedLlmProfilesPanel.Children.Clear();
        if (cfg.LlmProfiles.Count == 0)
        {
            SavedLlmProfilesPanel.Children.Add(new TextBlock
            {
                Text = "No saved LLM profiles yet — pick a preset or enter Base URL + Model ID below.",
                FontSize = 12,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(0, 0, 0, 4)
            });
            return;
        }

        foreach (var profile in cfg.LlmProfiles)
        {
            var isActive = string.Equals(profile.Id, cfg.ActiveLlmProfileId, StringComparison.OrdinalIgnoreCase);
            var keyCount = _runtime.GetLlmKeyPool(profile.Id).HasAnyKey;

            var row = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource(isActive ? "AccentSoftBrush" : "InputSurfaceBrush"),
                BorderBrush = (System.Windows.Media.Brush)FindResource(isActive ? "AccentBrush" : "SubtleBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel();
            info.Children.Add(new TextBlock
            {
                Text = isActive ? $"{profile.Name}  ·  ACTIVE" : profile.Name,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource(isActive ? "AccentBrush" : "TextPrimaryBrush")
            });
            info.Children.Add(new TextBlock
            {
                Text = $"{profile.ModelId}  ·  {profile.BaseUrl}  ·  {(keyCount ? "Key stored" : "No key")}",
                FontSize = 11.5,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (!isActive)
            {
                var useBtn = new Button { Content = "Use", Style = (Style)FindResource("AccentButton"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
                useBtn.Click += async (_, _) =>
                {
                    _editingLlmProfileId = profile.Id;
                    await _runtime.SetActiveLlmProfileAsync(profile.Id);
                    ShowBanner($"Switched active LLM to {profile.Name} ({profile.ModelId}).", isError: false, isWarning: false);
                    await RefreshAsync();
                };
                actions.Children.Add(useBtn);
            }

            var editBtn = new Button { Content = "Edit", Style = (Style)FindResource("ModernButton"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
            editBtn.Click += async (_, _) =>
            {
                _editingLlmProfileId = profile.Id;
                await RefreshProviderFieldsAsync();
            };
            actions.Children.Add(editBtn);

            var delBtn = new Button { Content = "Delete", Style = (Style)FindResource("DangerSubtleButton"), Padding = new Thickness(10, 4, 10, 4) };
            delBtn.Click += async (_, _) =>
            {
                if (_editingLlmProfileId == profile.Id)
                {
                    _editingLlmProfileId = null;
                }
                await _runtime.DeleteLlmProfileAsync(profile.Id);
                ShowBanner($"Deleted LLM profile '{profile.Name}'.", isError: false, isWarning: false);
                await RefreshAsync();
            };
            actions.Children.Add(delBtn);
            Grid.SetColumn(actions, 1);

            grid.Children.Add(info);
            grid.Children.Add(actions);
            row.Child = grid;
            SavedLlmProfilesPanel.Children.Add(row);
        }
    }

    private void ShowBanner(string message, bool isError, bool isWarning)
    {
        InAppBannerText.Text = message;
        if (isError)
        {
            InAppBanner.Background = (System.Windows.Media.Brush)FindResource("DangerSoftBrush");
            InAppBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("DangerBrush");
            InAppBannerIcon.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            InAppBannerIcon.Text = "\uE783";
        }
        else if (isWarning)
        {
            InAppBanner.Background = (System.Windows.Media.Brush)FindResource("WarningSoftBrush");
            InAppBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("WarningBrush");
            InAppBannerIcon.Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush");
            InAppBannerIcon.Text = "\uE7BA";
        }
        else
        {
            InAppBanner.Background = (System.Windows.Media.Brush)FindResource("SuccessSoftBrush");
            InAppBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("SuccessBrush");
            InAppBannerIcon.Foreground = (System.Windows.Media.Brush)FindResource("SuccessBrush");
            InAppBannerIcon.Text = "\uE73E";
        }

        InAppBanner.Visibility = Visibility.Visible;
    }

    private void DismissInAppBanner_Click(object sender, RoutedEventArgs e) => InAppBanner.Visibility = Visibility.Collapsed;

    private void NavRail_Checked(object sender, RoutedEventArgs e)
    {
        if (HomeSection is null || sender is not System.Windows.Controls.RadioButton rb || rb.Tag is not string tag)
        {
            return;
        }

        HomeSection.Visibility = tag is "General" or "Home" ? Visibility.Visible : Visibility.Collapsed;
        ProvidersSection.Visibility = tag == "Providers" ? Visibility.Visible : Visibility.Collapsed;
        WorkspacesSection.Visibility = tag == "Workspaces" ? Visibility.Visible : Visibility.Collapsed;
        MemorySection.Visibility = tag == "Memory" ? Visibility.Visible : Visibility.Collapsed;
        ActivitySection.Visibility = tag is "System" or "Activity" ? Visibility.Visible : Visibility.Collapsed;

        (PageTitleText.Text, PageSubtitleText.Text) = tag switch
        {
            "General" or "Home" => ("General", "Presence, appearance, screen glow, and assistant readiness"),
            "Providers" => ("AI, Voice & Search", "Models, Vision routing, Voice, Web Search, and rotating API keys"),
            "Workspaces" => ("Folders & Access", "Grant ReadOnly or ReadWrite access to local folders"),
            "Memory" => ("Memory", "Editable durable memories and persisted tasks"),
            "System" or "Activity" => ("System & Logs", "Database maintenance, runtime diagnostics, and redacted activity logs"),
            _ => ("Command Centre", "")
        };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        NativeMethods.ApplyDarkWindowChrome(this, enableSystemBackdrop: true, isDark: ThemeManager.CurrentTheme == AppThemeMode.Dark);
        await RefreshAsync();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowExit)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private async void CleanEmptySessions_Click(object sender, RoutedEventArgs e)
    {
        var removed = await _runtime.Store.DeleteEmptySessionSummariesAsync();
        ShowBanner(
            removed == 0 ? "No empty sessions to clean." : $"Removed {removed} empty session(s).",
            isError: false,
            isWarning: false);
        await RefreshAsync();
    }

    private void CloseSessionInspector_Click(object sender, RoutedEventArgs e)
    {
        SessionInspectorBorder.Visibility = Visibility.Collapsed;
        SessionInspectorMessages.Items.Clear();
        SessionInspectorLinksPanel.Children.Clear();
    }

    private async Task OpenSessionInspectorAsync(string sessionId)
    {
        var resolved = await _runtime.Store.ResolveSessionIdAsync(sessionId) ?? sessionId;
        var turns = await _runtime.Store.GetSessionTranscriptAsync(resolved, maxMessages: 100);
        var linkedMemories = await _runtime.Store.ListMemoriesBySessionAsync(resolved);
        var linkedDecisions = await _runtime.Store.ListDecisionsBySessionAsync(resolved);

        var shortId = resolved[..Math.Min(8, resolved.Length)];
        SessionInspectorTitle.Text = $"Session {shortId}";
        SessionInspectorMeta.Text = $"{turns.Count} message(s) · {linkedMemories.Count} linked memor{(linkedMemories.Count == 1 ? "y" : "ies")}";

        SessionInspectorLinksPanel.Children.Clear();
        if (linkedMemories.Count > 0 || linkedDecisions.Count > 0)
        {
            SessionInspectorLinksPanel.Visibility = Visibility.Visible;
            foreach (var mem in linkedMemories)
            {
                var badge = new Border
                {
                    Background = (System.Windows.Media.Brush)FindResource("AccentSoftBrush"),
                    BorderBrush = (System.Windows.Media.Brush)FindResource("AccentBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(8, 5, 8, 5),
                    Margin = new Thickness(0, 0, 0, 5)
                };
                badge.Child = new TextBlock
                {
                    Text = $"[{mem.Category}] {mem.Content}",
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
                };
                SessionInspectorLinksPanel.Children.Add(badge);
            }
            foreach (var dec in linkedDecisions)
            {
                var badge = new Border
                {
                    Background = (System.Windows.Media.Brush)FindResource("InputSurfaceBrush"),
                    BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(8, 5, 8, 5),
                    Margin = new Thickness(0, 0, 0, 5)
                };
                badge.Child = new TextBlock
                {
                    Text = $"[Decision] {dec.Title}: {dec.Decision}",
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush")
                };
                SessionInspectorLinksPanel.Children.Add(badge);
            }
        }
        else
        {
            SessionInspectorLinksPanel.Visibility = Visibility.Collapsed;
        }

        SessionInspectorMessages.Items.Clear();
        if (turns.Count == 0)
        {
            SessionInspectorMessages.Items.Add(new TextBlock
            {
                Text = "No persisted messages found for this session.",
                FontSize = 12,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(0, 8, 0, 0)
            });
        }
        else
        {
            foreach (var turn in turns)
            {
                var isUser = string.Equals(turn.Role, "user", StringComparison.OrdinalIgnoreCase);
                var msgCard = new Border
                {
                    Background = (System.Windows.Media.Brush)FindResource(isUser ? "AccentSoftBrush" : "InputSurfaceBrush"),
                    BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(9, 7, 9, 7),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                var msgStack = new StackPanel();
                msgStack.Children.Add(new TextBlock
                {
                    Text = $"{(isUser ? "You" : "Kiro")} · {turn.TimestampUtc.ToLocalTime():HH:mm}",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (System.Windows.Media.Brush)FindResource(isUser ? "AccentBrush" : "TextMutedBrush"),
                    Margin = new Thickness(0, 0, 0, 2)
                });
                msgStack.Children.Add(new TextBlock
                {
                    Text = turn.ContentSnippet,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
                });
                msgCard.Child = msgStack;
                SessionInspectorMessages.Items.Add(msgCard);
            }
        }

        SessionInspectorBorder.Visibility = Visibility.Visible;
    }

    private async void SummonPanel_Click(object sender, RoutedEventArgs e) => await _summonQuickPanel();
    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void BackupButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var backupPath = await _runtime.BackupService.CreateBackupAsync(_runtime.Paths.BackupsDirectory);
            var ok = await _runtime.BackupService.VerifyIntegrityAsync(backupPath);
            ShowBanner($"Backup {(ok ? "created and verified" : "created with integrity warning")}: {backupPath}", isError: !ok, isWarning: false);
        }
        catch (Exception ex)
        {
            ShowBanner($"Backup failed: {ex.Message}", isError: true, isWarning: false);
        }
    }

    private async void ImportKeysFromFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import API Keys (.env or .json)",
            Filter = "Key files (*.env;*.json;*.txt)|*.env;*.json;*.txt|All files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var summary = await KeyImportService.ImportFromFileAsync(dialog.FileName, _runtime.ManagedKeyPools);
            await RefreshAsync();

            if (summary.TotalImported == 0)
            {
                ShowBanner("No new keys were imported from that file (either already stored or unrecognized key names).", isError: false, isWarning: true);
            }
            else
            {
                var parts = summary.ImportedCounts.Select(kv => $"{kv.Key}: +{kv.Value}");
                ShowBanner($"Imported and encrypted keys ({string.Join(", ", parts)}). Masked previews updated below.", isError: false, isWarning: false);
            }
        }
        catch (Exception ex)
        {
            ShowBanner($"Could not import key file: {ex.Message}", isError: true, isWarning: false);
        }
    }

    private void NewLlmProfile_Click(object sender, RoutedEventArgs e)
    {
        _editingLlmProfileId = "llm-" + Guid.NewGuid().ToString("N")[..6];
        LlmProfileNameBox.Text = string.Empty;
        LlmBaseUrlBox.Text = string.Empty;
        LlmModelIdBox.Text = string.Empty;
        LlmVisionCheck.IsChecked = false;
        LlmToolsCheck.IsChecked = true;
        LlmContextWindowBox.Text = "128000";
        FetchedModelsCombo.ItemsSource = null;
        LlmProfileNameBox.Focus();
    }

    private void LlmPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string preset)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_editingLlmProfileId))
        {
            _editingLlmProfileId = "llm-" + Guid.NewGuid().ToString("N")[..6];
        }

        switch (preset)
        {
            case "Cupbearer":
                LlmProfileNameBox.Text = "Cupbearer (Local)";
                LlmBaseUrlBox.Text = "http://127.0.0.1:4143/v1";
                LlmModelIdBox.Text = "gemini";
                LlmVisionCheck.IsChecked = false;
                LlmToolsCheck.IsChecked = true;
                LlmContextWindowBox.Text = "1000000";
                VisionModelBox.Text = "vision";
                break;
            case "Groq":
                LlmProfileNameBox.Text = "Groq LLM";
                LlmBaseUrlBox.Text = "https://api.groq.com/openai/v1";
                LlmModelIdBox.Text = "openai/gpt-oss-120b";
                LlmVisionCheck.IsChecked = false;
                LlmToolsCheck.IsChecked = true;
                LlmContextWindowBox.Text = "128000";
                break;
            case "OpenAI":
                LlmProfileNameBox.Text = "OpenAI";
                LlmBaseUrlBox.Text = "https://api.openai.com/v1";
                LlmModelIdBox.Text = "gpt-4o-mini";
                LlmVisionCheck.IsChecked = true;
                LlmToolsCheck.IsChecked = true;
                LlmContextWindowBox.Text = "128000";
                break;
            case "OpenRouter":
                LlmProfileNameBox.Text = "OpenRouter";
                LlmBaseUrlBox.Text = "https://openrouter.ai/api/v1";
                LlmModelIdBox.Text = "openrouter/auto";
                LlmVisionCheck.IsChecked = true;
                LlmToolsCheck.IsChecked = true;
                LlmContextWindowBox.Text = "128000";
                break;
            case "Ollama":
                LlmProfileNameBox.Text = "Ollama Local";
                LlmBaseUrlBox.Text = "http://127.0.0.1:11434/v1";
                LlmModelIdBox.Text = "llama3.1:8b";
                LlmVisionCheck.IsChecked = false;
                LlmToolsCheck.IsChecked = true;
                LlmContextWindowBox.Text = "32768";
                break;
        }
    }

    private async void FetchLlmModels_Click(object sender, RoutedEventArgs e)
    {
        var baseUrl = LlmBaseUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            ShowBanner("Enter a Base URL first before fetching models.", isError: false, isWarning: true);
            return;
        }

        try
        {
            _fetchedLlmModels = await _runtime.FetchAvailableLlmModelsAsync(baseUrl, _editingLlmProfileId);
            FetchedModelsCombo.ItemsSource = _fetchedLlmModels;
            if (_fetchedLlmModels.Count > 0)
            {
                var currentIdx = _fetchedLlmModels.ToList().FindIndex(m => string.Equals(m, LlmModelIdBox.Text.Trim(), StringComparison.OrdinalIgnoreCase));
                FetchedModelsCombo.SelectedIndex = currentIdx >= 0 ? currentIdx : 0;
            }

            ShowBanner($"Fetched {_fetchedLlmModels.Count} model(s) from endpoint.", isError: false, isWarning: false);
        }
        catch (Exception ex)
        {
            ShowBanner($"Could not fetch models: {ex.Message}", isError: false, isWarning: true);
        }
    }

    private void FetchedModelsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FetchedModelsCombo.SelectedItem is string modelId && !string.IsNullOrWhiteSpace(modelId))
        {
            LlmModelIdBox.Text = modelId;
        }
    }

    private async void TestEditingLlmProfile_Click(object sender, RoutedEventArgs e)
    {
        await SaveCurrentLlmEditorToRuntimeAsync();
        var res = await _runtime.TestLlmProfileAsync(_editingLlmProfileId);
        ShowBanner($"LLM Test: {res.Message} ({res.ElapsedMs} ms)", isError: !res.Success, isWarning: false);
    }

    private async void SaveLlmProfile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await SaveCurrentLlmEditorToRuntimeAsync();
            await RefreshAsync();
            ShowBanner("LLM provider saved and activated.", isError: false, isWarning: false);
        }
        catch (Exception ex)
        {
            ShowBanner($"Failed to save LLM provider: {ex.Message}", isError: true, isWarning: false);
        }
    }

    private async Task SaveCurrentLlmEditorToRuntimeAsync()
    {
        var baseUrl = LlmBaseUrlBox.Text.Trim();
        var modelId = LlmModelIdBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("Enter an LLM Base URL.");
        }

        var profileId = string.IsNullOrWhiteSpace(_editingLlmProfileId)
            ? (_runtime.CurrentProviderConfig.ActiveLlmProfileId ?? "default")
            : _editingLlmProfileId;
        var name = string.IsNullOrWhiteSpace(LlmProfileNameBox.Text)
            ? (baseUrl.Contains("groq.com", StringComparison.OrdinalIgnoreCase) ? "Groq LLM" : "Custom LLM")
            : LlmProfileNameBox.Text.Trim();

        var rawContext = (LlmContextWindowBox.Text ?? string.Empty).Replace(",", "").Replace(" ", "").Trim();
        var maxContextTokens = int.TryParse(rawContext, out var parsedCtx) && parsedCtx > 0
            ? Math.Clamp(parsedCtx, 8_192, 2_000_000)
            : 128_000;

        _editingLlmProfileId = profileId;
        await _runtime.SaveLlmProfileAsync(new LlmProviderProfile
        {
            Id = profileId,
            Name = name,
            BaseUrl = baseUrl,
            ModelId = modelId,
            SupportsVision = LlmVisionCheck.IsChecked == true,
            SupportsToolCalls = LlmToolsCheck.IsChecked == true,
            MaxContextTokens = maxContextTokens
        }, setActive: true);

        var updatedWithVision = _runtime.CurrentProviderConfig with
        {
            VisionModelId = VisionModelBox.Text.Trim()
        };
        await _runtime.SaveProviderConfigAsync(updatedWithVision);
    }

    private async void SaveProviders_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(LlmBaseUrlBox.Text))
            {
                await SaveCurrentLlmEditorToRuntimeAsync();
            }

            var selectedEngine = (SearchEngineCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
            var current = _runtime.CurrentProviderConfig;
            var config = current with
            {
                VisionModelId = VisionModelBox.Text.Trim(),
                SttModelId = SttModelBox.Text.Trim(),
                SttLanguage = SttLangBox.Text.Trim(),
                TtsModelId = TtsModelBox.Text.Trim(),
                TtsVoiceId = TtsVoiceIdBox.Text.Trim(),
                SearchEngine = selectedEngine,
                SearXngBaseUrl = SearXngUrlBox.Text.Trim()
            };

            await _runtime.SaveProviderConfigAsync(config);
            await RefreshAsync();
            ShowBanner("Provider settings saved cleanly.", isError: false, isWarning: false);
        }
        catch (Exception ex)
        {
            ShowBanner($"Failed to save provider settings: {ex.Message}", isError: true, isWarning: false);
        }
    }

    private async void FetchCartesiaVoices_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_runtime.TtsProvider is not CartesiaTtsProvider cartesia)
            {
                return;
            }

            _loadedVoices = await cartesia.ListVoicesAsync();
            CartesiaVoicesCombo.ItemsSource = _loadedVoices.Select(v => $"{v.Name} ({v.Language})").ToList();
            if (_loadedVoices.Count > 0)
            {
                CartesiaVoicesCombo.SelectedIndex = 0;
            }
            ShowBanner($"Fetched {_loadedVoices.Count} Cartesia voice(s).", isError: false, isWarning: false);
        }
        catch (Exception ex)
        {
            ShowBanner($"Couldn't fetch Cartesia voices: {ex.Message}", isError: false, isWarning: true);
        }
    }

    private void CartesiaVoicesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var idx = CartesiaVoicesCombo.SelectedIndex;
        if (idx >= 0 && idx < _loadedVoices.Count)
        {
            TtsVoiceIdBox.Text = _loadedVoices[idx].Id;
        }
    }

    private async void TestCartesiaVoice_Click(object sender, RoutedEventArgs e)
    {
        var btn = sender as Button;
        if (btn is not null)
        {
            btn.IsEnabled = false;
            btn.Content = "Playing...";
        }

        try
        {
            var voiceId = TtsVoiceIdBox.Text.Trim();
            var ttsModel = string.IsNullOrWhiteSpace(TtsModelBox.Text) ? "sonic-3.6" : TtsModelBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(voiceId))
            {
                var updated = _runtime.CurrentProviderConfig with
                {
                    TtsVoiceId = voiceId,
                    TtsModelId = ttsModel
                };
                await _runtime.SaveProviderConfigAsync(updated);
            }

            await _runtime.TtsProvider.SpeakAsync("Kiro voice check ready. Can you hear me clearly?", CancellationToken.None);
            ShowBanner("Voice check played through your Windows audio output.", isError: false, isWarning: false);
        }
        catch (Exception ex)
        {
            ShowBanner($"Voice test couldn't play: {ex.Message}", isError: true, isWarning: false);
        }
        finally
        {
            if (btn is not null)
            {
                btn.IsEnabled = true;
                btn.Content = "Test Voice";
            }
        }
    }

    private async void TestSearch_Click(object sender, RoutedEventArgs e) => await RunSearchTestAsync();

    public async Task RunSearchTestAsync()
    {
        SearchTestResultsPanel.Children.Clear();
        SearchTestResultsPanel.Children.Add(new TextBlock
        {
            Text = "Testing Tavily, SearXNG, and DuckDuckGo...",
            FontSize = 12,
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            Margin = new Thickness(0, 4, 0, 6)
        });

        var checks = await _runtime.TestAllSearchProvidersAsync();
        SearchTestResultsPanel.Children.Clear();

        foreach (var c in checks)
        {
            var bgKey = c.Passed ? "SuccessSoftBrush" : (c.Skipped ? "InputSurfaceBrush" : "DangerSoftBrush");
            var fgKey = c.Passed ? "SuccessBrush" : (c.Skipped ? "TextMutedBrush" : "DangerBrush");
            var statusLabel = c.Passed ? "PASS" : (c.Skipped ? "SKIPPED" : "FAIL");

            var row = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource(bgKey),
                BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameTxt = new TextBlock
            {
                Text = c.Provider,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var statusTxt = new TextBlock
            {
                Text = statusLabel,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource(fgKey),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(statusTxt, 1);

            var msgTxt = new TextBlock
            {
                Text = c.Message,
                FontSize = 12,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(msgTxt, 2);

            var timeTxt = new TextBlock
            {
                Text = $"{c.ElapsedMs} ms",
                FontSize = 11,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };
            Grid.SetColumn(timeTxt, 3);

            grid.Children.Add(nameTxt);
            grid.Children.Add(statusTxt);
            grid.Children.Add(msgTxt);
            grid.Children.Add(timeTxt);
            row.Child = grid;
            SearchTestResultsPanel.Children.Add(row);
        }

        var passedCount = checks.Count(x => x.Passed);
        ShowBanner(
            passedCount > 0
                ? $"Search test complete: {passedCount} provider(s) passed."
                : "No search provider succeeded — add a Tavily key in AI, Voice & Search for reliable search.",
            isError: false,
            isWarning: passedCount == 0);
    }

    private async void AddWorkspace_Click(object sender, RoutedEventArgs e)
    {
        var name = NewWorkspaceName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowBanner("Enter a workspace name before adding.", isError: false, isWarning: true);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        await _runtime.Store.SaveWorkspaceAsync(new Workspace
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            Kind = WorkspaceKind.Project,
            Description = NewWorkspaceDesc.Text.Trim(),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        NewWorkspaceName.Clear();
        NewWorkspaceDesc.Clear();
        ShowBanner($"Workspace '{name}' created.", isError: false, isWarning: false);
        await RefreshAsync();
    }

    private void BrowseFolderRoot_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select a folder Kiro can access",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            NewRootPathBox.Text = dlg.SelectedPath;
        }
    }

    private async void AddWorkspaceRoot_Click(object sender, RoutedEventArgs e)
    {
        var rawPath = NewRootPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(rawPath) || !Directory.Exists(rawPath))
        {
            ShowBanner("Enter or browse to an existing folder path first.", isError: false, isWarning: true);
            return;
        }

        var perm = (NewRootPermCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ReadOnly";
        var targetTag = (WorkspaceRootTargetCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        string workspaceId;

        if (string.IsNullOrWhiteSpace(targetTag) || targetTag == "__auto__")
        {
            var existing = (await _runtime.Store.ListWorkspacesAsync()).FirstOrDefault();
            if (existing is not null)
            {
                workspaceId = existing.Id;
            }
            else
            {
                var now = DateTimeOffset.UtcNow;
                workspaceId = Guid.NewGuid().ToString("N");
                await _runtime.Store.SaveWorkspaceAsync(new Workspace
                {
                    Id = workspaceId,
                    Name = "Personal",
                    Kind = WorkspaceKind.General,
                    Description = "Approved local user folders",
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
            }
        }
        else
        {
            workspaceId = targetTag;
        }

        await _runtime.RegisterWorkspaceRootAsync(workspaceId, rawPath, perm);
        NewRootPathBox.Clear();
        ShowBanner($"Granted {perm} access to {rawPath}.", isError: false, isWarning: false);
        await RefreshAsync();
    }

    private void ApplyCharacterStyleLocally()
    {
        RailCharacter.SetStyleByName("Bot");
        HomeCharacter.SetStyleByName("Bot");
    }

    private async void ResponseModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializingThemeUi || sender is not System.Windows.Controls.RadioButton rb || rb.Tag is not string mode)
        {
            return;
        }

        _uiState.ResponseMode = mode;
        _uiState.Save();

        if (_onResponseModeChanged is not null)
        {
            await _onResponseModeChanged(mode);
        }

        var friendly = string.Equals(mode, "FloatingCompanion", StringComparison.OrdinalIgnoreCase)
            ? "Floating Companion (No Popup) active — Quick Panel stays hidden unless you click Chat."
            : "With Popup (Chat Window) active — Quick Panel opens for responses and Ctrl+Alt+Space.";
        ShowBanner(friendly, isError: false, isWarning: false);
    }

    private void FloatingCaptionsCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializingThemeUi)
        {
            return;
        }

        _uiState.ShowFloatingCaptions = FloatingCaptionsCheck.IsChecked == true;
        _uiState.Save();
        _onFloatingCaptionsChanged?.Invoke();
        ShowBanner(
            _uiState.ShowFloatingCaptions
                ? "Live activity & step status enabled above Kiro."
                : "Live activity & step status turned off.",
            isError: false,
            isWarning: false);
    }

    private void SpeechCaptionsCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializingThemeUi)
        {
            return;
        }

        _uiState.ShowSpeechCaptions = SpeechCaptionsCheck.IsChecked == true;
        _uiState.Save();
        _onFloatingCaptionsChanged?.Invoke();
        ShowBanner(
            _uiState.ShowSpeechCaptions
                ? "Live speech transcript captions enabled while Kiro speaks."
                : "Live speech transcript captions turned off.",
            isError: false,
            isWarning: false);
    }

    private void SpeakFullRepliesCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_isInitializingThemeUi)
        {
            return;
        }

        _uiState.SpeakFullReplies = SpeakFullRepliesCheck.IsChecked == true;
        _uiState.Save();
        _runtime.SpeakFullReplies = _uiState.SpeakFullReplies;
        ShowBanner(
            _uiState.SpeakFullReplies
                ? "Full spoken replies enabled — Kiro will read complete answers aloud instead of summarizing."
                : "Concise spoken summaries enabled — use the speaker icon on any reply to hear it in full.",
            isError: false,
            isWarning: false);
    }

    private void ThemeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializingThemeUi)
        {
            return;
        }

        var mode = LightThemeRadio.IsChecked == true ? AppThemeMode.Light : AppThemeMode.Dark;
        ThemeManager.ApplyTheme(mode);
        _uiState.Theme = mode.ToString();
        _uiState.Save();
        NativeMethods.ApplyDarkWindowChrome(this, enableSystemBackdrop: true, isDark: mode == AppThemeMode.Dark);
    }

    private void GlowPresetRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializingThemeUi || sender is not System.Windows.Controls.RadioButton rb || rb.Tag is not string preset)
        {
            return;
        }

        _uiState.GlowPreset = preset;
        _uiState.Save();
        _onGlowPresetChanged?.Invoke(preset);
        var label = preset switch
        {
            "Glacier" => "Glacier (#8CC7D9)",
            "Lantern" => "Lantern (#E0AE62)",
            "SageFog" => "Sage Fog (#A9C3A4)",
            _ => "Mist Teal (#66BEB4)"
        };
        ShowBanner($"Screen border glow preset set to {label}.", isError: false, isWarning: false);
    }

    private bool _isSyncingPermissionUi;

    private void SyncPermissionModeUi()
    {
        _isSyncingPermissionUi = true;
        try
        {
            var mode = _runtime.CurrentExecutionPermissionMode;
            PermModeAskAllRadio.IsChecked = mode == ExecutionPermissionMode.AskEverything;
            PermModeAutoReadRadio.IsChecked = mode == ExecutionPermissionMode.AutoReadAskWrite;
            PermModeAutonomousRadio.IsChecked = mode == ExecutionPermissionMode.AutonomousApproved;
            UpdatePermissionModeHintText(mode);
        }
        finally
        {
            _isSyncingPermissionUi = false;
        }
    }

    private void UpdatePermissionModeHintText(ExecutionPermissionMode mode)
    {
        PermissionModeHintText.Text = mode switch
        {
            ExecutionPermissionMode.AskEverything =>
                "Mode 1 (Ask Everything): Every file read, edit, command, and browser action asks for approval first.",
            ExecutionPermissionMode.AutonomousApproved =>
                "Mode 3 (Autonomous in Approved): Reads, creates, edits, and allowlisted project commands run automatically inside ReadWrite approved folders.",
            _ =>
                "Mode 2 (Auto-Read, Ask Write): File reads & searches run automatically in approved folders; writes, edits, and commands ask first."
        };
    }

    private async void PermissionModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializingThemeUi || _isSyncingPermissionUi)
        {
            return;
        }

        if (sender is not System.Windows.Controls.RadioButton rb || rb.Tag is not string tag)
        {
            return;
        }

        if (!Enum.TryParse<ExecutionPermissionMode>(tag, ignoreCase: true, out var mode))
        {
            return;
        }

        await _runtime.SetExecutionPermissionModeAsync(mode);
        UpdatePermissionModeHintText(mode);
        var modeLabel = mode switch
        {
            ExecutionPermissionMode.AskEverything => "Mode 1: Ask Everything",
            ExecutionPermissionMode.AutonomousApproved => "Mode 3: Autonomous in Approved",
            _ => "Mode 2: Auto-Read, Ask Write"
        };
        ShowBanner($"Execution permission mode set to {modeLabel}.", isError: false, isWarning: false);
    }
}
