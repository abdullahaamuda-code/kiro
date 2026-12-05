using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.States;
using PersonalPcAgent.Desktop.Controls;
using PersonalPcAgent.Desktop.Interop;
using PersonalPcAgent.Desktop.Services;
using PersonalPcAgent.Desktop.Themes;
using PersonalPcAgent.Providers;
using PersonalPcAgent.Runtime;
using Color = System.Windows.Media.Color;

namespace PersonalPcAgent.Desktop.Views;

public partial class QuickPanelWindow : Window
{
    private readonly AgentRuntime _runtime;
    private readonly UiStateStore _uiState;
    private readonly Func<string?, Task> _openCommandCentre;
    private readonly Action<PresenceVisualMode?> _setPresenceOverride;
    private readonly Action? _onSpeakPreferenceChanged;
    private readonly Action? _onStartLiveCall;

    private string? _hotkeyWarning;
    private ManagedKeyProvider? _pendingKeyProvider;
    private string? _pendingRetryPrompt;
    private Func<Task>? _pendingApprovedAction;
    private ApprovalRequest? _pendingApprovalRequest;
    private CaptureAttachmentPreview? _attachedCapture;
    private bool _isClosingAnimated;
    private bool _replyPastedForCurrentTurn;
    private bool _resizedVertically;
    private string? _currentStageText;
    private PresenceVisualMode? _localVisualOverride;
    private readonly List<(string OperationId, string Label, bool Completed, bool Error)> _currentTurnSteps = [];

    public QuickPanelWindow(
        AgentRuntime runtime,
        UiStateStore uiState,
        Func<string?, Task> openCommandCentre,
        Action<PresenceVisualMode?> setPresenceOverride,
        Action? onSpeakPreferenceChanged = null,
        Action? onStartLiveCall = null)
    {
        InitializeComponent();
        _runtime = runtime;
        _uiState = uiState;
        _openCommandCentre = openCommandCentre;
        _setPresenceOverride = setPresenceOverride;
        _onSpeakPreferenceChanged = onSpeakPreferenceChanged;
        _onStartLiveCall = onStartLiveCall;

        _runtime.CanPlaySpeechCheck = () =>
            _runtime.IsLiveCallActive
            || _runtime.IsFloatingInitiatedTurn
            || string.Equals(_uiState.ResponseMode, "FloatingCompanion", StringComparison.OrdinalIgnoreCase)
            || (IsVisible && !_isClosingAnimated);

        _runtime.StateMachine.StateChanged += OnRuntimeStateChanged;
        _runtime.StageStatusChanged += OnStageStatusChanged;
        _runtime.TaskProgressChanged += OnTaskProgressChanged;
        _runtime.CapturePreviewCaptured += OnCapturePreviewCaptured;
        _runtime.UserTranscriptCaptured += OnUserTranscriptCaptured;
        _runtime.ReplyReadyForDisplay += OnReplyReadyForDisplay;
        _runtime.VoiceNoticeRaised += OnVoiceNoticeRaised;
        _runtime.ActiveSessionChanged += OnActiveSessionChanged;
        _runtime.AudioInputFrame += OnAudioInputFrame;
        _runtime.AudioPlaybackFrame += OnAudioPlaybackFrame;

        SyncCharacterStyle();
        UpdateVisualState(_runtime.StateMachine.CurrentState);
        UpdateSpeakToggleUi();
    }

    public bool IsSpeakEnabled => _uiState.SpeakEnabled && _runtime.TtsProvider.IsAvailable;

    public void SyncCharacterStyle()
    {
        MiniCharacter.SetStyleByName("Bot");
    }

    public void SetHotkeyWarning(string? warning)
    {
        _hotkeyWarning = warning;
        if (!string.IsNullOrWhiteSpace(warning))
        {
            ShowInlineNotice(warning, isError: false, isWarning: true);
        }
    }

    public void RepositionCenteredOrSaved(bool forceCenter = false)
    {
        var isCompact = ChatMessagesPanel.Children.Count == 0
                        && NoticeBanner.Visibility != Visibility.Visible
                        && ApprovalCard.Visibility != Visibility.Visible
                        && MissingKeyCard.Visibility != Visibility.Visible;
        NativeMethods.PositionQuickPanelCenteredOrSaved(this, _uiState, forceCenter, isCompact);
    }

    public async Task SummonAsync(ForegroundContextSnapshot? foregroundSnapshot, string? startupHint = null, bool forceCenter = false)
    {
        _isClosingAnimated = false;
        SyncCharacterStyle();

        // Continue active session if one exists (keeps voice/popup turns unified), or start fresh if none.
        var session = await _runtime.EnsureOrContinueSessionAsync(foregroundSnapshot);
        UpdateSessionChip(session);

        StagePill.Visibility = Visibility.Collapsed;
        ApprovalCard.Visibility = Visibility.Collapsed;
        MissingKeyCard.Visibility = Visibility.Collapsed;
        _localVisualOverride = null;
        _setPresenceOverride(null);

        if (!string.IsNullOrWhiteSpace(_hotkeyWarning))
        {
            ShowInlineNotice(_hotkeyWarning, isError: false, isWarning: true);
        }
        else if (!string.IsNullOrWhiteSpace(startupHint) && ChatMessagesPanel.Children.Count == 0)
        {
            ShowInlineNotice(startupHint, isError: false, isWarning: false);
        }
        else
        {
            NoticeBanner.Visibility = Visibility.Collapsed;
        }

        UpdateCompactOrExpandedState(animateHeight: false);
        PromptInput.Clear();
        RefreshMicAndTtsAvailability();

        Opacity = 0;
        Show();
        UpdateLayout();
        RepositionCenteredOrSaved(forceCenter);
        PlayOpenAnimation();

        Activate();
        PromptInput.Focus();

        _runtime.Logger.Info("UI", $"QuickPanel shown: Left={Left:0.#}, Top={Top:0.#}, Size={ActualWidth:0.#}x{ActualHeight:0.#}.");
    }

    public async Task DismissAsync()
    {
        if (!IsVisible || _isClosingAnimated)
        {
            return;
        }

        // In WithPopup mode, closing a popup-initiated turn stops speaking immediately unless Live Call is active.
        if (!_runtime.IsLiveCallActive
            && !_runtime.IsFloatingInitiatedTurn
            && !string.Equals(_uiState.ResponseMode, "FloatingCompanion", StringComparison.OrdinalIgnoreCase))
        {
            CartesiaTtsProvider.StopPlayback();
            _runtime.CancelActiveOperation();
        }

        _isClosingAnimated = true;
        _localVisualOverride = null;
        _setPresenceOverride(null);

        await PlayCloseAnimationAsync();
        Hide();
        _isClosingAnimated = false;
    }

    private void UpdateCompactOrExpandedState(bool animateHeight = true)
    {
        var hasMessages = ChatMessagesPanel.Children.Count > 0;
        var hasStagePill = StagePill.Visibility == Visibility.Visible || LiveStepsExpander.Visibility == Visibility.Visible;
        var hasCards = NoticeBanner.Visibility == Visibility.Visible
                       || ApprovalCard.Visibility == Visibility.Visible
                       || MissingKeyCard.Visibility == Visibility.Visible
                       || CaptureAttachmentBanner.Visibility == Visibility.Visible;

        ChatScroll.Visibility = (hasMessages || hasStagePill) ? Visibility.Visible : Visibility.Collapsed;

        double targetHeight;
        if (_uiState.UserPinnedPanelHeight >= 110)
        {
            // Respect the user's chosen/resized panel height (even in compact mode) without auto-expanding.
            targetHeight = _uiState.UserPinnedPanelHeight;
        }
        else if (hasMessages)
        {
            targetHeight = _uiState.QuickPanelHeight > 260 ? _uiState.QuickPanelHeight : 460;
        }
        else if (hasCards || hasStagePill)
        {
            targetHeight = 220;
        }
        else
        {
            targetHeight = 124;
        }

        if (!animateHeight || !IsVisible)
        {
            BeginAnimation(HeightProperty, null);
            Height = targetHeight;
            return;
        }

        var currentH = ActualHeight > 0 ? ActualHeight : Height;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var anim = new DoubleAnimation(currentH, targetHeight, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = ease
        };
        anim.Completed += (_, _) =>
        {
            Height = targetHeight;
            BeginAnimation(HeightProperty, null);
        };
        BeginAnimation(HeightProperty, anim);
    }

    private void PlayOpenAnimation()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
        PanelSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        PanelScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
        PanelScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
    }

    private Task PlayCloseAnimationAsync()
    {
        var tcs = new TaskCompletionSource();
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(110)) { EasingFunction = ease };
        fade.Completed += (_, _) => tcs.TrySetResult();
        BeginAnimation(OpacityProperty, fade);
        PanelSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 8, TimeSpan.FromMilliseconds(110)) { EasingFunction = ease });
        return tcs.Task;
    }

    public void AddUserMessageBubble(string text)
    {
        ChatMessagesPanel.Children.Add(ChatBubbleControl.CreateUserBubble(text, "Sent"));
        UpdateCompactOrExpandedState();
        ChatScroll.ScrollToEnd();
    }

    private ChatBubbleControl? _activeSpokenBubble;

    public void AddAssistantMessageBubble(string markdownText)
    {
        var bubble = ChatBubbleControl.CreateAssistantBubble(markdownText);
        bubble.SpeakRequested += async (_, md) => await HandleBubbleSpeakRequestedAsync(bubble, md);
        ChatMessagesPanel.Children.Add(bubble);
        UpdateCompactOrExpandedState();
        ChatScroll.ScrollToEnd();
    }

    private async Task HandleBubbleSpeakRequestedAsync(ChatBubbleControl bubble, string markdownText)
    {
        if (_activeSpokenBubble == bubble && _runtime.StateMachine.CurrentState == AgentRuntimeState.Speaking)
        {
            CartesiaTtsProvider.StopPlayback();
            _activeSpokenBubble.SetSpeakingState(false);
            _activeSpokenBubble = null;
            return;
        }

        if (!_runtime.CartesiaTtsKeyPool.HasAnyKey)
        {
            PromptForMissingKey(ManagedKeyProvider.Cartesia, "Voice playback uses Cartesia TTS. Add your Cartesia API key below.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_runtime.CurrentProviderConfig.TtsVoiceId))
        {
            PromptForMissingKey(ManagedKeyProvider.Cartesia, "Set a Cartesia Voice ID in AI, Voice & Search to read replies aloud.");
            return;
        }

        _activeSpokenBubble?.SetSpeakingState(false);
        _activeSpokenBubble = bubble;
        bubble.SetSpeakingState(true);
        try
        {
            await _runtime.SpeakTextAloudAsync(markdownText, fullDetail: true);
        }
        catch (Exception ex)
        {
            ShowInlineNotice($"Voice playback couldn't play: {ex.Message}", isError: false, isWarning: true);
        }
        finally
        {
            bubble.SetSpeakingState(false);
            if (_activeSpokenBubble == bubble)
            {
                _activeSpokenBubble = null;
            }
        }
    }

    public void ShowInlineNotice(string message, bool isError, bool isWarning)
    {
        NoticeText.Text = message;
        if (isError)
        {
            NoticeBanner.Background = (System.Windows.Media.Brush)FindResource("DangerSoftBrush");
            NoticeBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("DangerBrush");
            NoticeIcon.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            NoticeIcon.Text = "\uE783";
        }
        else if (isWarning)
        {
            NoticeBanner.Background = (System.Windows.Media.Brush)FindResource("WarningSoftBrush");
            NoticeBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("WarningBrush");
            NoticeIcon.Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush");
            NoticeIcon.Text = "\uE7BA";
        }
        else
        {
            NoticeBanner.Background = (System.Windows.Media.Brush)FindResource("AccentSoftBrush");
            NoticeBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("AccentBrush");
            NoticeIcon.Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush");
            NoticeIcon.Text = "\uE946";
        }

        NoticeBanner.Visibility = Visibility.Visible;
        UpdateCompactOrExpandedState();
    }

    public void PromptForMissingKey(ManagedKeyProvider provider, string reason, string? retryPrompt = null)
    {
        _pendingKeyProvider = provider;
        _pendingRetryPrompt = retryPrompt;
        MissingKeyTitle.Text = provider switch
        {
            ManagedKeyProvider.Llm => "LLM API key needed",
            ManagedKeyProvider.Groq => "Groq API key needed for voice",
            ManagedKeyProvider.Cartesia => "Cartesia API key needed for speech",
            ManagedKeyProvider.Tavily => "Tavily search key recommended",
            ManagedKeyProvider.Brave => "Brave search key recommended",
            _ => "API key needed"
        };
        MissingKeySubtitle.Text = reason;
        QuickKeyInput.Clear();
        MissingKeyCard.Visibility = Visibility.Visible;
        UpdateCompactOrExpandedState();
        QuickKeyInput.Focus();
    }

    public void ShowApprovalPrompt(string detail, Func<Task>? onApproved = null)
    {
        _pendingApprovalRequest = null;
        _pendingApprovedAction = onApproved;
        ApprovalHeaderTitle.Text = "Approval needed before continuing";
        ApprovalRiskBadge.Visibility = Visibility.Collapsed;
        ApprovalSessionCheck.IsChecked = false;
        ApprovalSessionCheck.Visibility = Visibility.Collapsed;
        ApprovalScopePanel.Visibility = Visibility.Collapsed;
        ApprovalDetailText.Text = detail;
        ApprovalCard.Visibility = Visibility.Visible;
        _localVisualOverride = PresenceVisualMode.AwaitingApproval;
        _runtime.EnterAwaitingApprovalState(detail);
        _setPresenceOverride(PresenceVisualMode.AwaitingApproval);
        UpdateVisualState(AgentRuntimeState.AwaitingApproval);
        UpdateCompactOrExpandedState();
    }

    public void ShowAsyncApprovalRequest(ApprovalRequest request)
    {
        _pendingApprovedAction = null;
        _pendingApprovalRequest = request;
        ApprovalHeaderTitle.Text = $"{request.Title} ({request.ToolName})";
        ApprovalRiskText.Text = request.RiskLevel.ToString();
        ApprovalRiskBadge.Visibility = Visibility.Visible;
        ApprovalDetailText.Text = string.IsNullOrWhiteSpace(request.Reason)
            ? $"Target: {request.TargetScope}"
            : $"{request.TargetScope}\n{request.Reason}";
        ApprovalSessionCheck.IsChecked = false;
        ApprovalSessionCheck.Visibility = request.CanApproveForSession ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(request.SuggestedGrantProfile))
        {
            var preferWrite = string.Equals(request.SuggestedGrantProfile, "ReadWrite", StringComparison.OrdinalIgnoreCase);
            ApprovalScopeReadWriteRadio.IsChecked = preferWrite;
            ApprovalScopeReadOnlyRadio.IsChecked = !preferWrite;
            ApprovalScopePanel.Visibility = Visibility.Visible;
        }
        else
        {
            ApprovalScopePanel.Visibility = Visibility.Collapsed;
        }
        ApprovalCard.Visibility = Visibility.Visible;
        _localVisualOverride = PresenceVisualMode.AwaitingApproval;
        _setPresenceOverride(PresenceVisualMode.AwaitingApproval);
        UpdateVisualState(AgentRuntimeState.AwaitingApproval);
        UpdateCompactOrExpandedState();
    }

    public void ShowErrorVisualState(string friendlyMessage)
    {
        ApprovalCard.Visibility = Visibility.Collapsed;
        StagePill.Visibility = Visibility.Collapsed;
        _pendingApprovedAction = null;
        _localVisualOverride = PresenceVisualMode.Error;
        ShowInlineNotice(friendlyMessage, isError: true, isWarning: false);
        _setPresenceOverride(PresenceVisualMode.Error);
        MiniCharacter.ApplyVisualMode(PresenceVisualMode.Error);
        StateText.Text = "Needs attention";
        StateDot.Fill = (System.Windows.Media.Brush)FindResource("DangerBrush");
    }

    private void RefreshMicAndTtsAvailability()
    {
        MicButton.IsEnabled = true;
        if (_runtime.IsVoiceCapturing)
        {
            MicButton.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            MicButton.Background = (System.Windows.Media.Brush)FindResource("DangerSoftBrush");
            MicButton.ToolTip = "Listening — click to stop & send";
        }
        else
        {
            MicButton.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
            MicButton.Background = System.Windows.Media.Brushes.Transparent;
            MicButton.ToolTip = "Push-to-Talk Voice Input";
        }

        UpdateSpeakToggleUi();
    }

    public void UpdateSpeakToggleUi()
    {
        var speakOn = _uiState.SpeakEnabled && _runtime.TtsProvider.IsAvailable;
        if (speakOn)
        {
            SpeakToggleButton.Content = "\uE767";
            SpeakToggleButton.Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush");
            SpeakToggleButton.Background = (System.Windows.Media.Brush)FindResource("AccentSoftBrush");
            SpeakToggleButton.ToolTip = "Voice reply: On (click to mute)";
        }
        else
        {
            SpeakToggleButton.Content = "\uE74F";
            SpeakToggleButton.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
            SpeakToggleButton.Background = System.Windows.Media.Brushes.Transparent;
            SpeakToggleButton.ToolTip = "Voice reply: Off (click to enable)";
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        NativeMethods.ApplyDarkWindowChrome(this, enableSystemBackdrop: false, isDark: ThemeManager.CurrentTheme == AppThemeMode.Dark);
        RefreshMicAndTtsAvailability();
    }

    private void Surface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
            NativeMethods.SaveQuickPanelPlacement(this, _uiState, saveHeight: ChatMessagesPanel.Children.Count > 0, pinCustomHeight: false);
        }
    }

    private void RightResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var w = ActualWidth > 0 ? ActualWidth : Width;
        BeginAnimation(WidthProperty, null);
        Width = Math.Clamp(w + e.HorizontalChange, MinWidth, MaxWidth);
    }

    private void BottomResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var h = ActualHeight > 0 ? ActualHeight : Height;
        BeginAnimation(HeightProperty, null);
        Height = Math.Clamp(h + e.VerticalChange, MinHeight, MaxHeight);
        _resizedVertically = true;
    }

    private void CornerResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : Height;
        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        Width = Math.Clamp(w + e.HorizontalChange, MinWidth, MaxWidth);
        Height = Math.Clamp(h + e.VerticalChange, MinHeight, MaxHeight);
        _resizedVertically = true;
    }

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        NativeMethods.SaveQuickPanelPlacement(
            this,
            _uiState,
            saveHeight: _resizedVertically,
            pinCustomHeight: _resizedVertically);
        _resizedVertically = false;
    }

    private async void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            await DismissAsync();
        }
    }

    private void PromptInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        PromptPlaceholder.Visibility = string.IsNullOrEmpty(PromptInput.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void PromptInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            await SubmitPromptAsync();
        }
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e) => await SubmitPromptAsync();

    private async void CallButton_Click(object sender, RoutedEventArgs e)
    {
        await DismissAsync();
        _onStartLiveCall?.Invoke();
    }

    private async void NewSessionButton_Click(object sender, RoutedEventArgs e)
    {
        CartesiaTtsProvider.StopPlayback();
        _runtime.CancelActiveOperation();
        var fresh = await _runtime.BeginFreshSessionAsync();
        ChatMessagesPanel.Children.Clear();
        NoticeBanner.Visibility = Visibility.Collapsed;
        ApprovalCard.Visibility = Visibility.Collapsed;
        MissingKeyCard.Visibility = Visibility.Collapsed;
        StagePill.Visibility = Visibility.Collapsed;
        ResetLiveSteps();
        UpdateSessionChip(fresh);
        UpdateCompactOrExpandedState();
        PromptInput.Focus();
    }

    private async void MicButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_runtime.GroqSttKeyPool.HasAnyKey && !_runtime.IsVoiceCapturing)
        {
            PromptForMissingKey(ManagedKeyProvider.Groq, "Voice input uses Groq Whisper. Enter your Groq API key below (saved encrypted in DPAPI).");
            return;
        }

        if (!_runtime.IsVoiceCapturing)
        {
            try
            {
                _localVisualOverride = null;
                _setPresenceOverride(null);
                _runtime.IsFloatingInitiatedTurn = false;
                _runtime.StartPushToTalkCapture();
                StagePillText.Text = "Listening...";
                StagePill.Visibility = Visibility.Visible;
                UpdateCompactOrExpandedState();
                RefreshMicAndTtsAvailability();
            }
            catch (Exception ex)
            {
                ShowErrorVisualState($"Couldn't start microphone capture: {ex.Message}");
            }
            return;
        }

        MicButton.IsEnabled = false;
        _replyPastedForCurrentTurn = false;
        ResetLiveSteps();
        StagePillText.Text = "Transcribing voice...";
        StagePill.Visibility = Visibility.Visible;
        try
        {
            _runtime.IsFloatingInitiatedTurn = false;
            var reply = await _runtime.StopPushToTalkAndSubmitAsync(_uiState.SpeakEnabled && _runtime.TtsProvider.IsAvailable);
            if (reply is not null)
            {
                ApplyPostTurnUi(reply, null);
            }
        }
        catch (Exception ex)
        {
            ShowErrorVisualState($"Voice transcription couldn't finish: {ex.Message}");
        }
        finally
        {
            StagePill.Visibility = Visibility.Collapsed;
            RefreshMicAndTtsAvailability();
            UpdateCompactOrExpandedState();
        }
    }

    private void SpeakToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_uiState.SpeakEnabled && !_runtime.CartesiaTtsKeyPool.HasAnyKey)
        {
            PromptForMissingKey(ManagedKeyProvider.Cartesia, "Voice replies use Cartesia TTS. Enter your Cartesia API key below (and pick a voice in Providers).");
            return;
        }

        if (!_uiState.SpeakEnabled && string.IsNullOrWhiteSpace(_runtime.CurrentProviderConfig.TtsVoiceId))
        {
            ShowInlineNotice("Pick a Cartesia Voice ID in Providers & Search to enable spoken replies.", isError: false, isWarning: true);
            return;
        }

        _uiState.SpeakEnabled = !_uiState.SpeakEnabled;
        _uiState.Save();
        UpdateSpeakToggleUi();
        _onSpeakPreferenceChanged?.Invoke();
    }

    private async void SaveQuickKey_Click(object sender, RoutedEventArgs e)
    {
        var raw = QuickKeyInput.Password.Trim();
        if (string.IsNullOrEmpty(raw) || _pendingKeyProvider is null)
        {
            return;
        }

        var provider = _pendingKeyProvider.Value;
        await _runtime.ManagedKeyPools[provider].AddKeysAsync([raw]);
        QuickKeyInput.Clear();
        MissingKeyCard.Visibility = Visibility.Collapsed;
        if (provider == ManagedKeyProvider.Cartesia)
        {
            _uiState.SpeakEnabled = true;
            _uiState.Save();
            _onSpeakPreferenceChanged?.Invoke();
        }
        RefreshMicAndTtsAvailability();

        ShowInlineNotice($"{provider} key saved securely (encrypted with DPAPI).", isError: false, isWarning: false);

        if (!string.IsNullOrWhiteSpace(_pendingRetryPrompt) && provider == ManagedKeyProvider.Llm)
        {
            var retry = _pendingRetryPrompt;
            _pendingRetryPrompt = null;
            if (!string.IsNullOrWhiteSpace(_runtime.CurrentProviderConfig.LlmBaseUrl) &&
                !string.IsNullOrWhiteSpace(_runtime.CurrentProviderConfig.LlmModelId))
            {
                PromptInput.Text = retry;
                await SubmitPromptAsync();
            }
        }
    }

    private async void OpenKeysSection_Click(object sender, RoutedEventArgs e) => await _openCommandCentre("Keys");

    private void DismissNotice_Click(object sender, RoutedEventArgs e)
    {
        NoticeBanner.Visibility = Visibility.Collapsed;
        _localVisualOverride = null;
        _setPresenceOverride(null);
        UpdateVisualState(_runtime.StateMachine.CurrentState);
        UpdateCompactOrExpandedState();
    }

    private async void ApproveAction_Click(object sender, RoutedEventArgs e)
    {
        var asyncReq = _pendingApprovalRequest;
        var allowSession = ApprovalSessionCheck.IsChecked == true;
        string? chosenScope = ApprovalScopePanel.Visibility == Visibility.Visible
            ? (ApprovalScopeReadWriteRadio.IsChecked == true ? "ReadWrite" : "ReadOnly")
            : null;
        ApprovalCard.Visibility = Visibility.Collapsed;
        _pendingApprovalRequest = null;
        _localVisualOverride = null;
        _setPresenceOverride(null);

        if (asyncReq is not null)
        {
            await _runtime.ResolveApprovalAsync(
                asyncReq.ApprovalId,
                approved: true,
                allowForSession: allowSession,
                grantedScopeProfile: chosenScope);
            return;
        }

        _runtime.ResolveAwaitingApprovalState(approved: true);
        if (_pendingApprovedAction is not null)
        {
            var action = _pendingApprovedAction;
            _pendingApprovedAction = null;
            await action();
        }
        else
        {
            AddAssistantMessageBubble("Approved and completed.");
        }
    }

    private async void DenyApproval_Click(object sender, RoutedEventArgs e)
    {
        var asyncReq = _pendingApprovalRequest;
        ApprovalCard.Visibility = Visibility.Collapsed;
        _pendingApprovalRequest = null;
        _pendingApprovedAction = null;
        _localVisualOverride = null;
        _setPresenceOverride(null);

        if (asyncReq is not null)
        {
            await _runtime.ResolveApprovalAsync(asyncReq.ApprovalId, approved: false);
            ShowInlineNotice($"Denied '{asyncReq.ToolName}' — nothing was changed.", isError: false, isWarning: true);
            return;
        }

        _runtime.ResolveAwaitingApprovalState(approved: false);
        ShowInlineNotice("Action cancelled — nothing was changed.", isError: false, isWarning: true);
    }

    private async void CaptureScreenButton_Click(object sender, RoutedEventArgs e)
    {
        CaptureScreenButton.IsEnabled = false;
        try
        {
            _localVisualOverride = PresenceVisualMode.CapturingScreen;
            _setPresenceOverride(PresenceVisualMode.CapturingScreen);
            MiniCharacter.ApplyVisualMode(PresenceVisualMode.CapturingScreen);
            var preview = await _runtime.CaptureScreenshotOnDemandAsync("active_window");
            if (preview is not null)
            {
                AttachCapturePreview(preview);
            }
        }
        catch (Exception ex)
        {
            ShowInlineNotice($"Screen capture unavailable: {ex.Message}", isError: false, isWarning: true);
        }
        finally
        {
            _localVisualOverride = null;
            _setPresenceOverride(null);
            UpdateVisualState(_runtime.StateMachine.CurrentState);
            CaptureScreenButton.IsEnabled = true;
        }
    }

    private void ClearCaptureAttachment_Click(object sender, RoutedEventArgs e)
    {
        _attachedCapture = null;
        CapturePreviewImage.Source = null;
        CaptureAttachmentBanner.Visibility = Visibility.Collapsed;
        UpdateCompactOrExpandedState();
    }

    private async void AttachPathButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Attach a file for Kiro (grants workspace ReadOnly access to its parent folder)",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName))
        {
            return;
        }

        var parentDir = Path.GetDirectoryName(dlg.FileName);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            var ws = (await _runtime.Store.ListWorkspacesAsync()).FirstOrDefault();
            var wsId = ws?.Id;
            if (string.IsNullOrWhiteSpace(wsId))
            {
                wsId = Guid.NewGuid().ToString("N");
                var now = DateTimeOffset.UtcNow;
                await _runtime.Store.SaveWorkspaceAsync(new Workspace
                {
                    Id = wsId,
                    Name = "Personal",
                    Kind = WorkspaceKind.General,
                    Description = "Attached files & user folders",
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
            }

            var existingRoots = await _runtime.Store.GetWorkspaceRootsAsync(wsId);
            if (!existingRoots.Any(r => parentDir.StartsWith(r.CanonicalPath, StringComparison.OrdinalIgnoreCase)))
            {
                await _runtime.RegisterWorkspaceRootAsync(wsId, parentDir, "ReadOnly");
            }
        }

        var existing = PromptInput.Text.Trim();
        PromptInput.Text = string.IsNullOrEmpty(existing)
            ? $"[File: {dlg.FileName}] "
            : $"{existing}\n[File: {dlg.FileName}] ";
        PromptInput.CaretIndex = PromptInput.Text.Length;
        PromptInput.Focus();
        ShowInlineNotice($"Attached {Path.GetFileName(dlg.FileName)} (ReadOnly access granted; write actions will ask approval).", isError: false, isWarning: false);
    }

    private void AttachCapturePreview(CaptureAttachmentPreview preview)
    {
        _attachedCapture = preview;
        CapturePreviewTitle.Text = string.IsNullOrWhiteSpace(preview.WindowTitle)
            ? "Active screen capture"
            : preview.WindowTitle;

        try
        {
            using var ms = new MemoryStream(preview.ThumbnailPng);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            CapturePreviewImage.Source = bmp;
        }
        catch
        {
            CapturePreviewImage.Source = null;
        }

        CaptureAttachmentBanner.Visibility = Visibility.Visible;
        UpdateCompactOrExpandedState();
    }

    private async void DismissButton_Click(object sender, RoutedEventArgs e) => await DismissAsync();
    private void StopButton_Click(object sender, RoutedEventArgs e) => _runtime.CancelActiveOperation();
    private async void OpenCommandCentre_Click(object sender, RoutedEventArgs e) => await _openCommandCentre(null);

    private async Task SubmitPromptAsync()
    {
        var input = PromptInput.Text.Trim();
        if (string.IsNullOrEmpty(input))
        {
            return;
        }

        _localVisualOverride = null;
        _setPresenceOverride(null);
        MissingKeyCard.Visibility = Visibility.Collapsed;
        NoticeBanner.Visibility = Visibility.Collapsed;

        // 1. Immediately add Sent user bubble and expand smoothly from compact bar
        PromptInput.Clear();
        AddUserMessageBubble(input);

        _runtime.IsFloatingInitiatedTurn = false;
        _replyPastedForCurrentTurn = false;
        ResetLiveSteps();
        PromptInput.IsEnabled = false;
        SendButton.Visibility = Visibility.Collapsed;
        StopButton.Visibility = Visibility.Visible;
        StagePillText.Text = "Thinking...";
        StagePill.Visibility = Visibility.Visible;

        try
        {
            InteractionReply reply;
            if (_attachedCapture is not null)
            {
                ClearCaptureAttachment_Click(this, new RoutedEventArgs());
                reply = await _runtime.InspectCapturedScreenshotAsync(input, "active_window");
            }
            else
            {
                reply = await _runtime.SubmitTextInputAsync(input, _uiState.SpeakEnabled && _runtime.TtsProvider.IsAvailable);
            }
            ApplyPostTurnUi(reply, input);
        }
        catch (OperationCanceledException)
        {
            ShowInlineNotice("Stopped.", isError: false, isWarning: true);
        }
        catch (Exception ex)
        {
            ShowErrorVisualState($"Something went wrong: {ex.Message}");
        }
        finally
        {
            StagePill.Visibility = Visibility.Collapsed;
            PromptInput.IsEnabled = true;
            StopButton.Visibility = Visibility.Collapsed;
            SendButton.Visibility = Visibility.Visible;
            UpdateSessionChip(_runtime.ActiveSession);
            PromptInput.Focus();
        }
    }

    private void OnUserTranscriptCaptured(object? sender, string transcript)
    {
        Dispatcher.InvokeAsync(() =>
        {
            // Keep QuickPanel transcript synced even when initiated from the floating companion!
            _replyPastedForCurrentTurn = false;
            AddUserMessageBubble(transcript);
        });
    }

    private void OnVoiceNoticeRaised(object? sender, string notice)
    {
        Dispatcher.InvokeAsync(() => ShowInlineNotice(notice, isError: false, isWarning: true));
    }

    private void OnTaskProgressChanged(object? sender, TaskProgressUpdate update)
    {
        Dispatcher.InvokeAsync(() =>
        {
            var mappedStage = update.Phase switch
            {
                "Searching" => $"Searching: {update.TargetDetail ?? update.ShortLabel}",
                "ReadingPage" => $"Reading: {update.TargetDetail ?? update.ShortLabel}",
                "Capturing" => $"Capturing: {update.TargetDetail ?? update.ShortLabel}",
                _ => update.ShortLabel
            };
            _currentStageText = mappedStage;
            UpdateVisualState(_runtime.StateMachine.CurrentState);

            if (update.StepIndex == 1 && !update.IsCompleted && _currentTurnSteps.Count > 0 && _currentTurnSteps.All(s => s.Completed))
            {
                ResetLiveSteps();
            }

            var detail = !string.IsNullOrWhiteSpace(update.TargetDetail) &&
                         !update.ShortLabel.Contains(update.TargetDetail, StringComparison.OrdinalIgnoreCase)
                ? $" · {update.TargetDetail}"
                : string.Empty;
            var stepLabel = $"{update.ShortLabel}{detail}";
            var idx = _currentTurnSteps.FindIndex(s => string.Equals(s.OperationId, update.OperationId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _currentTurnSteps[idx] = (update.OperationId, stepLabel, update.IsCompleted, update.IsError);
            }
            else
            {
                _currentTurnSteps.Add((update.OperationId, stepLabel, update.IsCompleted, update.IsError));
            }
            RefreshLiveStepsUi(latestLabel: stepLabel);

            if (update.IsCompleted)
            {
                if (!update.IsError && _runtime.StateMachine.CurrentState == AgentRuntimeState.Idle)
                {
                    StagePill.Visibility = Visibility.Collapsed;
                }
                return;
            }

            var stepTag = update.TotalSteps > 1
                ? $"Step {update.StepIndex}/{update.TotalSteps} · "
                : (update.StepIndex > 0 ? $"Step {update.StepIndex} · " : string.Empty);
            StagePillText.Text = $"{stepTag}{stepLabel}";
            StagePill.Visibility = Visibility.Visible;
            UpdateCompactOrExpandedState();
            ChatScroll.ScrollToEnd();
        });
    }

    private void OnCapturePreviewCaptured(object? sender, CaptureAttachmentPreview preview)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (IsVisible)
            {
                AddCaptureHistoryIndicator(preview);
            }
        });
    }

    private void AddCaptureHistoryIndicator(CaptureAttachmentPreview preview)
    {
        var row = new System.Windows.Controls.Border
        {
            Background = (System.Windows.Media.Brush)FindResource("CardSurfaceBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 6, 10, 6),
            Margin = new Thickness(0, 4, 0, 6),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };

        var stack = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal
        };

        if (preview.ThumbnailPng is { Length: > 0 })
        {
            try
            {
                using var ms = new MemoryStream(preview.ThumbnailPng);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                var thumbBorder = new System.Windows.Controls.Border
                {
                    Width = 44,
                    Height = 28,
                    CornerRadius = new CornerRadius(5),
                    ClipToBounds = true,
                    Background = (System.Windows.Media.Brush)FindResource("InputSurfaceBrush"),
                    Margin = new Thickness(0, 0, 8, 0),
                    Child = new System.Windows.Controls.Image
                    {
                        Source = bmp,
                        Stretch = Stretch.UniformToFill
                    }
                };
                stack.Children.Add(thumbBorder);
            }
            catch
            {
                // Ignore malformed thumbnail bytes cleanly.
            }
        }
        else
        {
            stack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "\uE722",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("IconFontFamily"),
                FontSize = 13,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0)
            });
        }

        var title = string.IsNullOrWhiteSpace(preview.WindowTitle)
            ? "Captured active screen"
            : $"Captured: {preview.WindowTitle}";
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = title,
            FontFamily = (System.Windows.Media.FontFamily)FindResource("AppFontFamily"),
            FontSize = 11.5,
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 300
        });

        row.Child = stack;
        ChatMessagesPanel.Children.Add(row);
        UpdateCompactOrExpandedState();
        ChatScroll.ScrollToEnd();
    }

    private void ResetLiveSteps()
    {
        _currentTurnSteps.Clear();
        LiveStepsListPanel.Children.Clear();
        LiveStepsExpander.IsExpanded = false;
        LiveStepsExpander.Visibility = Visibility.Collapsed;
    }

    private void CommitLiveStepsToChatHistory()
    {
        if (_currentTurnSteps.Count == 0)
        {
            return;
        }

        var noun = _currentTurnSteps.Count == 1 ? "step" : "steps";
        var stepsPanel = new System.Windows.Controls.StackPanel();
        foreach (var step in _currentTurnSteps)
        {
            stepsPanel.Children.Add(BuildLiveStepRow(step.Label, step.Completed, step.Error));
        }

        var container = new System.Windows.Controls.Border
        {
            Background = (System.Windows.Media.Brush)FindResource("CardSurfaceBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("SubtleBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 4, 0, 0),
            Child = stepsPanel
        };

        var archivedExpander = new System.Windows.Controls.Expander
        {
            Header = $"{_currentTurnSteps.Count} {noun} completed",
            IsExpanded = false,
            Margin = new Thickness(0, 2, 0, 6),
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            FontFamily = (System.Windows.Media.FontFamily)FindResource("AppFontFamily"),
            FontSize = 11.5,
            Content = container
        };

        ChatMessagesPanel.Children.Add(archivedExpander);
        ResetLiveSteps();
    }

    private System.Windows.Controls.Grid BuildLiveStepRow(string label, bool completed, bool error)
    {
        var icon = completed ? (error ? "✗" : "✓") : "•";
        var iconBrushKey = completed ? (error ? "DangerBrush" : "SuccessBrush") : "AccentBrush";

        var row = new System.Windows.Controls.Grid
        {
            Margin = new Thickness(0, 2, 0, 2)
        };
        row.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconBlock = new System.Windows.Controls.TextBlock
        {
            Text = icon,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (System.Windows.Media.Brush)FindResource(iconBrushKey),
            Width = 16,
            VerticalAlignment = VerticalAlignment.Top
        };
        System.Windows.Controls.Grid.SetColumn(iconBlock, 0);

        var labelBlock = new System.Windows.Controls.TextBlock
        {
            Text = label,
            FontFamily = (System.Windows.Media.FontFamily)FindResource("AppFontFamily"),
            FontSize = 11.5,
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Top
        };
        System.Windows.Controls.Grid.SetColumn(labelBlock, 1);

        row.Children.Add(iconBlock);
        row.Children.Add(labelBlock);
        return row;
    }

    private void RefreshLiveStepsUi(string latestLabel)
    {
        if (_currentTurnSteps.Count == 0)
        {
            LiveStepsExpander.Visibility = Visibility.Collapsed;
            return;
        }

        var noun = _currentTurnSteps.Count == 1 ? "step" : "steps";
        LiveStepsHeaderText.Text = $"{_currentTurnSteps.Count} {noun} · {latestLabel}";
        LiveStepsListPanel.Children.Clear();

        foreach (var step in _currentTurnSteps)
        {
            LiveStepsListPanel.Children.Add(BuildLiveStepRow(step.Label, step.Completed, step.Error));
        }

        LiveStepsExpander.Visibility = Visibility.Visible;
    }

    private void OnStageStatusChanged(object? sender, string stageText)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _currentStageText = stageText;
            UpdateVisualState(_runtime.StateMachine.CurrentState);

            if (stageText == "Ready")
            {
                StagePill.Visibility = Visibility.Collapsed;
                UpdateCompactOrExpandedState();
                return;
            }

            StagePillText.Text = stageText;
            StagePill.Visibility = stageText == "Speaking" ? Visibility.Collapsed : Visibility.Visible;
            UpdateCompactOrExpandedState();
            if (StagePill.Visibility == Visibility.Visible)
            {
                ChatScroll.ScrollToEnd();
            }
        });
    }

    private void OnReplyReadyForDisplay(object? sender, InteractionReply reply)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (!_replyPastedForCurrentTurn)
            {
                _replyPastedForCurrentTurn = true;
                StagePill.Visibility = Visibility.Collapsed;
                CommitLiveStepsToChatHistory();
                AddAssistantMessageBubble(reply.ResponseText);
            }
            UpdateSessionChip(_runtime.ActiveSession);
        });
    }

    private void OnAudioInputFrame(object? sender, float[] bands)
    {
        Dispatcher.InvokeAsync(() => MiniCharacter.UpdateListeningAudioBands(bands));
    }

    private void OnAudioPlaybackFrame(object? sender, (float[] Bands, float Progress) frame)
    {
        Dispatcher.InvokeAsync(() => MiniCharacter.UpdateAudioReactiveBands(frame.Bands));
    }

    private void OnActiveSessionChanged(object? sender, InteractionSession? session)
    {
        Dispatcher.InvokeAsync(() => UpdateSessionChip(session));
    }

    private void UpdateSessionChip(InteractionSession? session)
    {
        if (session is null || _runtime.ActiveSessionTurnCount <= 0)
        {
            SessionChipText.Text = "· New";
            return;
        }

        var turns = _runtime.ActiveSessionTurnCount;
        SessionChipText.Text = turns == 1 ? "· 1 msg" : $"· {turns} msgs";
    }

    private void ApplyPostTurnUi(InteractionReply reply, string? originalPrompt)
    {
        if (!_replyPastedForCurrentTurn)
        {
            _replyPastedForCurrentTurn = true;
            CommitLiveStepsToChatHistory();
            AddAssistantMessageBubble(reply.ResponseText);
        }

        if (!string.IsNullOrWhiteSpace(reply.InlineNotice))
        {
            ShowInlineNotice(reply.InlineNotice, isError: false, isWarning: true);
        }

        if (reply.MissingKeyProvider is not null)
        {
            var msg = reply.MissingKeyProvider switch
            {
                ManagedKeyProvider.Llm => "Paste your LLM API key below (and set Base URL + Model ID in Providers if not set yet).",
                ManagedKeyProvider.Tavily => "Add a Tavily API key below for fast, reliable search without rate limits.",
                _ => "Paste the required API key below to save it encrypted."
            };
            PromptForMissingKey(reply.MissingKeyProvider.Value, msg, originalPrompt);
        }
    }

    private void OnRuntimeStateChanged(object? sender, RuntimeStateTransition transition)
    {
        Dispatcher.InvokeAsync(() => UpdateVisualState(transition.CurrentState));
    }

    private void UpdateVisualState(AgentRuntimeState state)
    {
        if (_localVisualOverride.HasValue && state == AgentRuntimeState.Idle)
        {
            MiniCharacter.ApplyVisualMode(_localVisualOverride.Value);
            return;
        }

        if (state != AgentRuntimeState.Idle)
        {
            _localVisualOverride = null;
        }

        if (state == AgentRuntimeState.Idle)
        {
            _currentStageText = null;
        }

        MiniCharacter.ApplyVisualMode(PresenceVisualModeHelper.FromRuntimeAndStage(state, _currentStageText));
        StateText.Text = state switch
        {
            AgentRuntimeState.Idle => "Ready",
            AgentRuntimeState.Listening => "Listening",
            AgentRuntimeState.Transcribing => "Transcribing",
            AgentRuntimeState.Interpreting => "Thinking",
            AgentRuntimeState.Planning => "Thinking",
            AgentRuntimeState.AwaitingApproval => "Awaiting approval",
            AgentRuntimeState.Executing => "Working",
            AgentRuntimeState.Verifying => "Verifying",
            AgentRuntimeState.Speaking => "Speaking",
            AgentRuntimeState.Offline => "Offline",
            AgentRuntimeState.Error => "Error",
            AgentRuntimeState.Cancelled => "Stopped",
            _ => state.ToString()
        };

        var isBusy = state is AgentRuntimeState.Listening or AgentRuntimeState.Transcribing
            or AgentRuntimeState.Interpreting or AgentRuntimeState.Planning
            or AgentRuntimeState.Executing or AgentRuntimeState.Verifying or AgentRuntimeState.Speaking;
        StopButton.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        SendButton.Visibility = isBusy ? Visibility.Collapsed : Visibility.Visible;

        StateDot.Fill = new SolidColorBrush(state switch
        {
            AgentRuntimeState.Idle => Color.FromRgb(0x4F, 0xA3, 0x9A),
            AgentRuntimeState.Listening or AgentRuntimeState.Transcribing or AgentRuntimeState.Interpreting
                or AgentRuntimeState.Planning or AgentRuntimeState.Executing
                or AgentRuntimeState.Verifying or AgentRuntimeState.Speaking => Color.FromRgb(0x66, 0xBE, 0xB4),
            AgentRuntimeState.AwaitingApproval => Color.FromRgb(0xD9, 0x9B, 0x4E),
            AgentRuntimeState.Offline or AgentRuntimeState.Error => Color.FromRgb(0xD4, 0x6A, 0x6A),
            _ => Color.FromRgb(0x8B, 0x95, 0xA0)
        });
    }
}
