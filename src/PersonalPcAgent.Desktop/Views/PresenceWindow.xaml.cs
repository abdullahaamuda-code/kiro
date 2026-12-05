using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.States;
using PersonalPcAgent.Desktop.Controls;
using PersonalPcAgent.Desktop.Interop;
using PersonalPcAgent.Desktop.Services;
using PersonalPcAgent.Providers;
using PersonalPcAgent.Runtime;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

namespace PersonalPcAgent.Desktop.Views;

public partial class PresenceWindow : Window
{
    private readonly AgentRuntime _runtime;
    private readonly UiStateStore _uiState;
    private readonly Func<Task> _toggleQuickPanel;
    private readonly Func<Task> _openCommandCentre;
    private readonly Func<bool> _isQuickPanelOpen;
    private readonly Func<bool> _toggleSpeakPreference;
    private readonly Action<ManagedKeyProvider, string> _openQuickPanelForMissingKey;
    private readonly Func<ApprovalRequest, Task>? _escalateApprovalToQuickPanel;
    private readonly Action? _toggleScreenWatch;
    private readonly Action? _toggleCallMute;

    private readonly DispatcherTimer _hoverHideTimer;
    private readonly DispatcherTimer _captionHideTimer;
    private readonly DispatcherTimer _linkHideTimer;

    private bool _isPointerDown;
    private bool _didDrag;
    private Point _dragStartScreen;
    private double _windowStartLeft;
    private double _windowStartTop;
    private PresenceVisualMode? _overrideMode;
    private string? _currentStageText;
    private SpeechAlignmentHelper? _speechAligner;
    private bool _isSpeakingCaptionActive;
    private Action<bool>? _floatingApprovalResolver;
    private ApprovalRequest? _pendingApprovalRequest;

    public PresenceWindow(
        AgentRuntime runtime,
        UiStateStore uiState,
        Func<Task> toggleQuickPanel,
        Func<Task> openCommandCentre,
        Func<bool> isQuickPanelOpen,
        Func<bool> toggleSpeakPreference,
        Action<ManagedKeyProvider, string> openQuickPanelForMissingKey,
        Func<ApprovalRequest, Task>? escalateApprovalToQuickPanel = null,
        Action? toggleScreenWatch = null,
        Action? toggleCallMute = null)
    {
        InitializeComponent();
        _runtime = runtime;
        _uiState = uiState;
        _toggleQuickPanel = toggleQuickPanel;
        _openCommandCentre = openCommandCentre;
        _isQuickPanelOpen = isQuickPanelOpen;
        _toggleSpeakPreference = toggleSpeakPreference;
        _openQuickPanelForMissingKey = openQuickPanelForMissingKey;
        _escalateApprovalToQuickPanel = escalateApprovalToQuickPanel;
        _toggleScreenWatch = toggleScreenWatch;
        _toggleCallMute = toggleCallMute;

        _hoverHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _hoverHideTimer.Tick += (_, _) =>
        {
            _hoverHideTimer.Stop();
            if (!HitSurface.IsMouseOver && !HoverActionsPanel.IsMouseOver)
            {
                HideHoverActions();
            }
        };

        _captionHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(5500) };
        _captionHideTimer.Tick += (_, _) =>
        {
            _captionHideTimer.Stop();
            if (_runtime.StateMachine.CurrentState == AgentRuntimeState.Idle && !_runtime.IsVoiceCapturing)
            {
                CaptionBubble.Visibility = Visibility.Collapsed;
            }
        };

        _linkHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _linkHideTimer.Tick += (_, _) =>
        {
            _linkHideTimer.Stop();
            LinkPopupCard.Visibility = Visibility.Collapsed;
        };

        _runtime.StateMachine.StateChanged += OnRuntimeStateChanged;
        _runtime.StageStatusChanged += OnStageStatusChanged;
        _runtime.TaskProgressChanged += OnTaskProgressChanged;
        _runtime.CapturePreviewCaptured += OnCapturePreviewCaptured;
        _runtime.UserTranscriptCaptured += OnUserTranscriptCaptured;
        _runtime.ReplyReadyForDisplay += OnReplyReadyForDisplay;
        _runtime.SpokenLinksDetected += OnSpokenLinksDetected;
        _runtime.VoiceNoticeRaised += OnVoiceNoticeRaised;
        _runtime.AudioInputFrame += OnAudioInputFrame;
        _runtime.AudioPlaybackFrame += OnAudioPlaybackFrame;

        SyncCharacterStyle();
        SyncSpeakToggleUi();
        UpdateHoverRecordButtonVisual();
        UpdateFromRuntimeState(_runtime.StateMachine.CurrentState);
        SourceInitialized += (_, _) => NativeMethods.ExcludeWindowFromCapture(this);
    }

    public void SyncCharacterStyle()
    {
        Character.SetStyleByName("Bot");
    }

    public void SyncCaptionsPreference()
    {
        if ((!_uiState.ShowFloatingCaptions && !_uiState.ShowSpeechCaptions)
            || (!_uiState.ShowSpeechCaptions && _isSpeakingCaptionActive))
        {
            _captionHideTimer.Stop();
            _isSpeakingCaptionActive = false;
            CaptionBubble.Visibility = Visibility.Collapsed;
        }
    }

    public void SyncSpeakToggleUi()
    {
        var speakOn = _uiState.SpeakEnabled && _runtime.TtsProvider.IsAvailable;
        if (speakOn)
        {
            HoverSpeakButton.Content = "\uE767";
            HoverSpeakButton.Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush");
            HoverSpeakButton.Background = (System.Windows.Media.Brush)FindResource("AccentSoftBrush");
            HoverSpeakButton.ToolTip = "Voice reply: On (click to mute)";
        }
        else
        {
            HoverSpeakButton.Content = "\uE74F";
            HoverSpeakButton.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
            HoverSpeakButton.Background = (System.Windows.Media.Brush)FindResource("CardElevatedBrush");
            HoverSpeakButton.ToolTip = "Voice reply: Off (click to enable)";
        }
    }

    public void EnsureDockedAndVisible()
    {
        if (!IsVisible)
        {
            NativeMethods.RestoreOrDockPresence(this, _uiState);
            Show();
        }
        else
        {
            NativeMethods.RestoreOrDockPresence(this, _uiState);
        }
    }

    public void ReclampForDisplayChange()
    {
        NativeMethods.RestoreOrDockPresence(this, _uiState);
        NativeMethods.SavePresencePosition(this, _uiState);
    }

    public void SetOverrideVisualMode(PresenceVisualMode? mode)
    {
        _overrideMode = mode;
        if (mode.HasValue)
        {
            Character.ApplyVisualMode(mode.Value);
        }
        else
        {
            Character.SetRuntimeState(_runtime.StateMachine.CurrentState);
        }
    }

    public void SetCaptureFloatingPreview(bool showHoverAndCaption, string captionText = "Listening... click Mic again to send", bool showReadFullButton = false)
    {
        if (showHoverAndCaption)
        {
            UpdateHoverRecordButtonVisual();
            SyncSpeakToggleUi();
            HoverActionsPanel.Visibility = Visibility.Visible;
            HoverActionsPanel.Opacity = 1;
            ShowFloatingBubbleText(captionText, highlightAll: !showReadFullButton, showReadFullButton: showReadFullButton);
            if (showReadFullButton)
            {
                var aligner = new SpeechAlignmentHelper(captionText + " Extra details live safely inside chat.");
                var slice = aligner.GetWindowSlice(0.45f, 155);
                CaptionSpokenRun.Text = slice.SpokenPart;
                CaptionRemainingRun.Text = slice.RemainingPart;
            }
        }
        else
        {
            HoverActionsPanel.Visibility = Visibility.Collapsed;
            HoverActionsPanel.Opacity = 0;
            CaptionBubble.Visibility = Visibility.Collapsed;
            FloatingApprovalCard.Visibility = Visibility.Collapsed;
        }
    }

    public void ShowFloatingApproval(string detail, Action<bool>? onDecision = null)
    {
        _captionHideTimer.Stop();
        CaptionBubble.Visibility = Visibility.Collapsed;
        _pendingApprovalRequest = null;
        _floatingApprovalResolver = onDecision;
        FloatingApprovalTitle.Text = "Approval needed";
        FloatingApprovalMeta.Text = string.Empty;
        FloatingApprovalSessionCheck.IsChecked = false;
        FloatingApprovalSessionCheck.Visibility = Visibility.Collapsed;
        FloatingApprovalScopePanel.Visibility = Visibility.Collapsed;
        FloatingApprovalDetailText.Text = detail;
        FloatingApprovalCard.Visibility = Visibility.Visible;
        SetOverrideVisualMode(PresenceVisualMode.AwaitingApproval);
    }

    public void ShowAsyncApprovalRequest(ApprovalRequest request)
    {
        _captionHideTimer.Stop();
        CaptionBubble.Visibility = Visibility.Collapsed;
        _floatingApprovalResolver = null;
        _pendingApprovalRequest = request;
        FloatingApprovalTitle.Text = request.Title;
        FloatingApprovalMeta.Text = $"{request.ToolName} · {request.RiskLevel}";
        FloatingApprovalSessionCheck.IsChecked = false;
        FloatingApprovalSessionCheck.Visibility = request.CanApproveForSession ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(request.SuggestedGrantProfile))
        {
            var preferWrite = string.Equals(request.SuggestedGrantProfile, "ReadWrite", StringComparison.OrdinalIgnoreCase);
            FloatingScopeReadWriteRadio.IsChecked = preferWrite;
            FloatingScopeReadOnlyRadio.IsChecked = !preferWrite;
            FloatingApprovalScopePanel.Visibility = Visibility.Visible;
        }
        else
        {
            FloatingApprovalScopePanel.Visibility = Visibility.Collapsed;
        }
        FloatingApprovalDetailText.Text = string.IsNullOrWhiteSpace(request.Reason)
            ? request.TargetScope
            : $"{request.TargetScope} — {request.Reason}";
        FloatingApprovalCard.Visibility = Visibility.Visible;
        SetOverrideVisualMode(PresenceVisualMode.AwaitingApproval);
    }

    public void ClearFloatingApproval()
    {
        FloatingApprovalCard.Visibility = Visibility.Collapsed;
        _floatingApprovalResolver = null;
        _pendingApprovalRequest = null;
        SetOverrideVisualMode(null);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        SyncCharacterStyle();
        NativeMethods.RestoreOrDockPresence(this, _uiState);
    }

    private void OnRuntimeStateChanged(object? sender, RuntimeStateTransition transition)
    {
        Dispatcher.InvokeAsync(() =>
        {
            UpdateFromRuntimeState(transition.CurrentState);
            UpdateHoverRecordButtonVisual();
        });
    }

    private void OnUserTranscriptCaptured(object? sender, string transcript)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (ShouldSuppressFloatingBubble())
            {
                return;
            }

            _captionHideTimer.Stop();
            ShowFloatingBubbleText($"You: {transcript}", highlightAll: true);
        });
    }

    private void OnVoiceNoticeRaised(object? sender, string notice)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (ShouldSuppressFloatingBubble())
            {
                return;
            }

            _captionHideTimer.Stop();
            ShowFloatingBubbleText(notice, highlightAll: true);
            _captionHideTimer.Start();
        });
    }

    private void OnTaskProgressChanged(object? sender, TaskProgressUpdate update)
    {
        Dispatcher.InvokeAsync(() =>
        {
            var mapped = update.Phase switch
            {
                "Searching" => $"Searching: {update.TargetDetail ?? update.ShortLabel}",
                "ReadingPage" => $"Reading: {update.TargetDetail ?? update.ShortLabel}",
                "Capturing" => $"Capturing: {update.TargetDetail ?? update.ShortLabel}",
                _ => update.ShortLabel
            };
            _currentStageText = mapped;
            UpdateFromRuntimeState(_runtime.StateMachine.CurrentState);

            if (ShouldSuppressFloatingBubble())
            {
                return;
            }

            if (update.IsCompleted)
            {
                _captionHideTimer.Stop();
                _captionHideTimer.Start();
                return;
            }

            var stepPrefix = update.TotalSteps > 1
                ? $"Step {update.StepIndex}/{update.TotalSteps} · "
                : (update.StepIndex > 0 ? $"Step {update.StepIndex} · " : string.Empty);
            ShowFloatingBubbleText($"{stepPrefix}{update.ShortLabel}", highlightAll: true, showReadFullButton: false);
        });
    }

    private void OnCapturePreviewCaptured(object? sender, CaptureAttachmentPreview preview)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (ShouldSuppressFloatingBubble())
            {
                return;
            }

            var title = string.IsNullOrWhiteSpace(preview.WindowTitle) ? "Screen captured" : $"Captured: {preview.WindowTitle}";
            ShowFloatingBubbleText(title, highlightAll: true, showReadFullButton: false);
            _captionHideTimer.Stop();
            _captionHideTimer.Start();
        });
    }

    private void OnStageStatusChanged(object? sender, string stageText)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _currentStageText = stageText;
            UpdateFromRuntimeState(_runtime.StateMachine.CurrentState);

            if (ShouldSuppressFloatingBubble())
            {
                if (stageText is "Ready" or "On call")
                {
                    CaptionBubble.Visibility = Visibility.Collapsed;
                }
                return;
            }

            if (stageText is "Ready" or "On call")
            {
                _isSpeakingCaptionActive = false;
                _captionHideTimer.Stop();
                _captionHideTimer.Start();
                return;
            }

            if (stageText != "Speaking")
            {
                if (string.Equals(stageText, "Reviewing...", StringComparison.OrdinalIgnoreCase) &&
                    CaptionBubble.Visibility == Visibility.Visible)
                {
                    return;
                }

                _isSpeakingCaptionActive = false;
                _captionHideTimer.Stop();
                ShowFloatingBubbleText(stageText, highlightAll: true, showReadFullButton: false);
            }
        });
    }

    private void OnSpokenLinksDetected(object? sender, IReadOnlyList<SpokenLinkItem> links)
    {
        if (links is null || links.Count == 0)
        {
            return;
        }

        Dispatcher.InvokeAsync(() =>
        {
            _linkHideTimer.Stop();
            LinkPopupTitle.Text = links.Count == 1 ? "Link mentioned" : $"{links.Count} links mentioned";
            LinkPopupItemsPanel.Children.Clear();

            foreach (var link in links.Take(4))
            {
                var row = new System.Windows.Controls.Border
                {
                    Background = (System.Windows.Media.Brush)FindResource("InputSurfaceBrush"),
                    BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(8, 6, 8, 6),
                    Margin = new Thickness(0, 0, 0, 5)
                };

                var grid = new System.Windows.Controls.Grid();
                grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });

                var textStack = new System.Windows.Controls.StackPanel { VerticalAlignment = VerticalAlignment.Center };
                textStack.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = link.Label,
                    FontFamily = (System.Windows.Media.FontFamily)FindResource("AppFontFamily"),
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                textStack.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = link.Url,
                    FontFamily = (System.Windows.Media.FontFamily)FindResource("AppFontFamily"),
                    FontSize = 10,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var copyBtn = new System.Windows.Controls.Button
                {
                    Content = "Copy",
                    Style = (Style)FindResource("ModernButton"),
                    Padding = new Thickness(8, 3, 8, 3),
                    FontSize = 10.5,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "Copy link URL"
                };
                copyBtn.Click += (_, _) =>
                {
                    try
                    {
                        System.Windows.Clipboard.SetText(link.Url);
                        copyBtn.Content = "Copied!";
                        _linkHideTimer.Stop();
                        _linkHideTimer.Start();
                    }
                    catch
                    {
                        // Ignore clipboard lock contention.
                    }
                };
                System.Windows.Controls.Grid.SetColumn(copyBtn, 1);

                grid.Children.Add(textStack);
                grid.Children.Add(copyBtn);
                row.Child = grid;
                LinkPopupItemsPanel.Children.Add(row);
            }

            LinkPopupCard.Visibility = Visibility.Visible;
            _linkHideTimer.Start();
        });
    }

    private void DismissLinkPopup_Click(object sender, RoutedEventArgs e)
    {
        _linkHideTimer.Stop();
        LinkPopupCard.Visibility = Visibility.Collapsed;
    }

    private async void OpenChatFromLinkPopup_Click(object sender, RoutedEventArgs e)
    {
        _linkHideTimer.Stop();
        LinkPopupCard.Visibility = Visibility.Collapsed;
        if (!_isQuickPanelOpen())
        {
            await _toggleQuickPanel();
        }
    }

    private void OnReplyReadyForDisplay(object? sender, InteractionReply reply)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (ShouldSuppressSpeechBubble())
            {
                _captionHideTimer.Stop();
                _isSpeakingCaptionActive = false;
                CaptionBubble.Visibility = Visibility.Collapsed;
                return;
            }

            _captionHideTimer.Stop();
            var spokenSource = !string.IsNullOrWhiteSpace(reply.SpokenText)
                ? reply.SpokenText
                : reply.ResponseText;

            _speechAligner = new SpeechAlignmentHelper(spokenSource);
            var fullVisualNormalized = SpeechAlignmentHelper.NormalizeForCaption(reply.ResponseText);
            _isSpeakingCaptionActive = _uiState.SpeakEnabled && _runtime.TtsProvider.IsAvailable;

            var initialSlice = _speechAligner.GetWindowSlice(0f, maxWindowChars: 155);
            var visualHasExtra = fullVisualNormalized.Length > initialSlice.SpokenPart.Length + initialSlice.RemainingPart.Length + 24;
            var hasMore = initialSlice.HasMoreContent || visualHasExtra;

            if (_isSpeakingCaptionActive)
            {
                // Teleprompter starts with upcoming first phrase highlighted progressively by live PCM playback!
                var previewText = initialSlice.SpokenPart + initialSlice.RemainingPart;
                ShowFloatingBubbleText(previewText, highlightAll: false, showReadFullButton: hasMore);
            }
            else
            {
                var concise = fullVisualNormalized.Length > 155
                    ? fullVisualNormalized[..152].TrimEnd() + "..."
                    : fullVisualNormalized;
                ShowFloatingBubbleText(concise, highlightAll: true, showReadFullButton: fullVisualNormalized.Length > 155);
                _captionHideTimer.Start();
            }
        });
    }

    private void OnAudioInputFrame(object? sender, float[] bands)
    {
        Dispatcher.InvokeAsync(() => Character.UpdateListeningAudioBands(bands));
    }

    private void OnAudioPlaybackFrame(object? sender, (float[] Bands, float Progress) frame)
    {
        Dispatcher.InvokeAsync(() =>
        {
            Character.UpdateAudioReactiveBands(frame.Bands);
            if (_isSpeakingCaptionActive && CaptionBubble.Visibility == Visibility.Visible && _speechAligner is not null)
            {
                var slice = _speechAligner.GetWindowSlice(frame.Progress, maxWindowChars: 155);
                CaptionSpokenRun.Text = slice.SpokenPart;
                CaptionRemainingRun.Text = slice.RemainingPart;
                TeleprompterOpenFullButton.Visibility = slice.HasMoreContent ? Visibility.Visible : TeleprompterOpenFullButton.Visibility;
            }
        });
    }

    private bool ShouldSuppressFloatingBubble()
    {
        if (!_uiState.ShowFloatingCaptions)
        {
            return true;
        }

        var isFloatingMode = string.Equals(_uiState.ResponseMode, "FloatingCompanion", StringComparison.OrdinalIgnoreCase);
        return _isQuickPanelOpen() && !isFloatingMode;
    }

    private bool ShouldSuppressSpeechBubble()
    {
        if (!_uiState.ShowSpeechCaptions)
        {
            return true;
        }

        var isFloatingMode = string.Equals(_uiState.ResponseMode, "FloatingCompanion", StringComparison.OrdinalIgnoreCase);
        return _isQuickPanelOpen() && !isFloatingMode;
    }

    private void ShowFloatingBubbleText(string text, bool highlightAll, bool showReadFullButton = false)
    {
        var turns = _runtime.ActiveSessionTurnCount;
        CaptionSessionTag.Text = turns <= 0 ? "Kiro" : (turns == 1 ? "Kiro · 1 msg" : $"Kiro · {turns} msgs");

        if (highlightAll)
        {
            CaptionSpokenRun.Text = text;
            CaptionRemainingRun.Text = string.Empty;
        }
        else
        {
            CaptionSpokenRun.Text = string.Empty;
            CaptionRemainingRun.Text = text;
        }

        TeleprompterOpenFullButton.Visibility = showReadFullButton ? Visibility.Visible : Visibility.Collapsed;
        CaptionBubble.Visibility = Visibility.Visible;
    }

    private void UpdateFromRuntimeState(AgentRuntimeState state)
    {
        if (_overrideMode.HasValue && state == AgentRuntimeState.Idle)
        {
            Character.ApplyVisualMode(_overrideMode.Value);
            return;
        }

        if (state != AgentRuntimeState.Idle)
        {
            _overrideMode = null;
        }

        if (state == AgentRuntimeState.Idle)
        {
            _currentStageText = null;
        }

        Character.ApplyVisualMode(PresenceVisualModeHelper.FromRuntimeAndStage(state, _currentStageText));
    }

    public void SyncHoverButtonsForMode() => UpdateHoverRecordButtonVisual();

    private void UpdateHoverRecordButtonVisual()
    {
        var isHeadless = string.Equals(_uiState.ResponseMode, "FloatingCompanion", StringComparison.OrdinalIgnoreCase);

        if (_runtime.IsVoiceCapturing)
        {
            HoverRecordButton.Visibility = Visibility.Visible;
            HoverRecordButton.Content = "\uE711";
            HoverRecordButton.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            HoverRecordButton.Background = (System.Windows.Media.Brush)FindResource("DangerSoftBrush");
            HoverRecordButton.ToolTip = "Discard recording";
        }
        else if (isHeadless)
        {
            HoverRecordButton.Visibility = Visibility.Collapsed;
            DiscardRecordingCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            HoverRecordButton.Visibility = Visibility.Visible;
            HoverRecordButton.Content = "\uE720";
            HoverRecordButton.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
            HoverRecordButton.Background = (System.Windows.Media.Brush)FindResource("CardElevatedBrush");
            HoverRecordButton.ToolTip = "Talk to Kiro (continues active session)";
            DiscardRecordingCard.Visibility = Visibility.Collapsed;
        }
    }

    private void HoverZone_MouseEnter(object sender, MouseEventArgs e)
    {
        _hoverHideTimer.Stop();
        if (HoverActionsPanel.Visibility != Visibility.Visible)
        {
            UpdateHoverRecordButtonVisual();
            SyncSpeakToggleUi();
            HoverActionsPanel.Visibility = Visibility.Visible;
            HoverActionsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        }
    }

    private void HoverZone_MouseLeave(object sender, MouseEventArgs e)
    {
        _hoverHideTimer.Stop();
        _hoverHideTimer.Start();
    }

    private void HideHoverActions()
    {
        var anim = new DoubleAnimation(HoverActionsPanel.Opacity, 0, TimeSpan.FromMilliseconds(120));
        anim.Completed += (_, _) =>
        {
            if (!HitSurface.IsMouseOver && !HoverActionsPanel.IsMouseOver)
            {
                HoverActionsPanel.Visibility = Visibility.Collapsed;
            }
        };
        HoverActionsPanel.BeginAnimation(OpacityProperty, anim);
    }

    private async void HoverRecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime.IsVoiceCapturing)
        {
            DiscardRecordingCard.Visibility = Visibility.Visible;
            return;
        }

        await ToggleOrbRecordingAsync();
    }

    private void DiscardRecordingKeep_Click(object sender, RoutedEventArgs e)
    {
        DiscardRecordingCard.Visibility = Visibility.Collapsed;
    }

    private void DiscardRecordingConfirm_Click(object sender, RoutedEventArgs e)
    {
        DiscardRecordingCard.Visibility = Visibility.Collapsed;
        _runtime.DiscardPushToTalkCapture();
        UpdateHoverRecordButtonVisual();
        if (!ShouldSuppressFloatingBubble())
        {
            ShowFloatingBubbleText("Recording discarded.", highlightAll: true);
            _captionHideTimer.Stop();
            _captionHideTimer.Start();
        }
    }

    private async Task ToggleOrbRecordingAsync()
    {
        if (!_runtime.GroqSttKeyPool.HasAnyKey && !_runtime.IsVoiceCapturing)
        {
            _openQuickPanelForMissingKey(ManagedKeyProvider.Groq, "Voice input uses Groq Whisper. Enter your Groq API key below (saved encrypted in DPAPI).");
            return;
        }

        if (!_runtime.IsVoiceCapturing)
        {
            try
            {
                _captionHideTimer.Stop();
                DiscardRecordingCard.Visibility = Visibility.Collapsed;
                _runtime.IsFloatingInitiatedTurn = true;
                await _runtime.EnsureOrContinueSessionAsync();
                _runtime.StartPushToTalkCapture();
                UpdateHoverRecordButtonVisual();
                if (!ShouldSuppressFloatingBubble())
                {
                    ShowFloatingBubbleText("Listening...", highlightAll: true);
                }
            }
            catch (Exception ex)
            {
                _runtime.IsFloatingInitiatedTurn = false;
                if (!ShouldSuppressFloatingBubble())
                {
                    ShowFloatingBubbleText($"Mic error: {ex.Message}", highlightAll: true);
                    _captionHideTimer.Start();
                }
            }
            return;
        }

        HoverRecordButton.IsEnabled = false;
        DiscardRecordingCard.Visibility = Visibility.Collapsed;
        try
        {
            _runtime.IsFloatingInitiatedTurn = true;
            if (!ShouldSuppressFloatingBubble())
            {
                ShowFloatingBubbleText("Transcribing voice...", highlightAll: true);
            }
            var speak = _uiState.SpeakEnabled && _runtime.TtsProvider.IsAvailable;
            var reply = await _runtime.StopPushToTalkAndSubmitAsync(speak);
            if (reply is null && !ShouldSuppressFloatingBubble())
            {
                ShowFloatingBubbleText("Didn't hear any speech — try again.", highlightAll: true);
                _captionHideTimer.Start();
            }
        }
        catch (Exception ex)
        {
            if (!ShouldSuppressFloatingBubble())
            {
                ShowFloatingBubbleText($"Voice error: {ex.Message}", highlightAll: true);
                _captionHideTimer.Start();
            }
        }
        finally
        {
            _runtime.IsFloatingInitiatedTurn = false;
            HoverRecordButton.IsEnabled = true;
            UpdateHoverRecordButtonVisual();
        }
    }

    private void HoverSpeakButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiState.SpeakEnabled && !_runtime.CartesiaTtsKeyPool.HasAnyKey)
        {
            _openQuickPanelForMissingKey(ManagedKeyProvider.Cartesia, "Voice replies use Cartesia TTS. Enter your Cartesia API key below.");
            return;
        }

        if (!_uiState.SpeakEnabled && string.IsNullOrWhiteSpace(_runtime.CurrentProviderConfig.TtsVoiceId))
        {
            _openQuickPanelForMissingKey(ManagedKeyProvider.Cartesia, "Pick or enter a Cartesia Voice ID in Providers & Search to enable spoken replies.");
            return;
        }

        _toggleSpeakPreference();
        SyncSpeakToggleUi();
    }

    private async void HoverChatButton_Click(object sender, RoutedEventArgs e) => await _toggleQuickPanel();
    private async void CaptionBubble_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => await _toggleQuickPanel();
    private async void TeleprompterOpenFull_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!_isQuickPanelOpen())
        {
            await _toggleQuickPanel();
        }
    }

    private async void FloatingApprovalDetails_Click(object sender, RoutedEventArgs e)
    {
        var req = _pendingApprovalRequest;
        ClearFloatingApproval();
        if (req is not null && _escalateApprovalToQuickPanel is not null)
        {
            await _escalateApprovalToQuickPanel(req);
            return;
        }

        if (!_isQuickPanelOpen())
        {
            await _toggleQuickPanel();
        }
    }

    private async void FloatingApprovalApprove_Click(object sender, RoutedEventArgs e)
    {
        var req = _pendingApprovalRequest;
        var allowSession = FloatingApprovalSessionCheck.IsChecked == true;
        string? chosenScope = FloatingApprovalScopePanel.Visibility == Visibility.Visible
            ? (FloatingScopeReadWriteRadio.IsChecked == true ? "ReadWrite" : "ReadOnly")
            : null;
        var resolver = _floatingApprovalResolver;
        ClearFloatingApproval();

        if (req is not null)
        {
            await _runtime.ResolveApprovalAsync(
                req.ApprovalId,
                approved: true,
                allowForSession: allowSession,
                grantedScopeProfile: chosenScope);
            return;
        }

        _runtime.ResolveAwaitingApprovalState(approved: true);
        resolver?.Invoke(true);
    }

    private async void FloatingApprovalDeny_Click(object sender, RoutedEventArgs e)
    {
        var req = _pendingApprovalRequest;
        var resolver = _floatingApprovalResolver;
        ClearFloatingApproval();

        if (req is not null)
        {
            await _runtime.ResolveApprovalAsync(req.ApprovalId, approved: false);
        }
        else
        {
            _runtime.ResolveAwaitingApprovalState(approved: false);
            resolver?.Invoke(false);
        }

        if (_uiState.ShowFloatingCaptions && !ShouldSuppressFloatingBubble())
        {
            ShowFloatingBubbleText("Cancelled — nothing was changed.", highlightAll: true);
            _captionHideTimer.Start();
        }
    }

    private void HitSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        _isPointerDown = true;
        _didDrag = false;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _windowStartLeft = Left;
        _windowStartTop = Top;
        HitSurface.CaptureMouse();
        e.Handled = true;
    }

    private void HitSurface_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPointerDown || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var currentScreen = PointToScreen(e.GetPosition(this));
        var scale = NativeMethods.GetDpiScale(this);
        var dx = (currentScreen.X - _dragStartScreen.X) / scale;
        var dy = (currentScreen.Y - _dragStartScreen.Y) / scale;

        if (!_didDrag && (Math.Abs(dx) >= 4 || Math.Abs(dy) >= 4))
        {
            _didDrag = true;
        }

        if (_didDrag)
        {
            Left = _windowStartLeft + dx;
            Top = _windowStartTop + dy;
        }
    }

    private async void HitSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPointerDown)
        {
            return;
        }

        _isPointerDown = false;
        if (HitSurface.IsMouseCaptured)
        {
            HitSurface.ReleaseMouseCapture();
        }

        if (_didDrag)
        {
            NativeMethods.SavePresencePosition(this, _uiState);
        }
        else if (_runtime.IsLiveCallActive && _toggleCallMute is not null)
        {
            _toggleCallMute();
        }
        else if (_runtime.IsVoiceCapturing || string.Equals(_uiState.ResponseMode, "FloatingCompanion", StringComparison.OrdinalIgnoreCase))
        {
            // Headless mode (or active voice capture): clicking the Kiro orb starts or stops & sends recording.
            await ToggleOrbRecordingAsync();
        }
        else
        {
            await _toggleQuickPanel();
        }
    }

    private async void TogglePanelMenu_Click(object sender, RoutedEventArgs e) => await _toggleQuickPanel();
    private void ToggleScreenWatchMenu_Click(object sender, RoutedEventArgs e) => _toggleScreenWatch?.Invoke();

    private async void NewSessionMenu_Click(object sender, RoutedEventArgs e)
    {
        await _runtime.BeginFreshSessionAsync();
        if (_uiState.ShowFloatingCaptions)
        {
            ShowFloatingBubbleText("Started a new session.", highlightAll: true);
            _captionHideTimer.Stop();
            _captionHideTimer.Start();
        }
    }

    private async void OpenCommandCentreMenu_Click(object sender, RoutedEventArgs e) => await _openCommandCentre();
    private void HidePresenceMenu_Click(object sender, RoutedEventArgs e) => Hide();
}
