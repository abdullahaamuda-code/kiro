using System.IO;
using System.Windows;
using System.Windows.Interop;
using Kiro.Controls;
using Kiro.Interop;
using Kiro.Motion;
using PersonalPcAgent.Core.States;
using PersonalPcAgent.Providers;
using PersonalPcAgent.Runtime;

namespace PersonalPcAgent.Desktop.Services;

/// <summary>
/// Coordinates click-through ScreenBorderOverlay, LiveCallCapsule, TargetPickerWindow,
/// silent background visual sampling, and hands-free VAD + barge-in voice turns during an active Live Call.
/// </summary>
public sealed class ScreenWatchService : IDisposable
{
    private const float SpeechStartRms = 0.022f;
    private const float SilenceRms = 0.014f;
    private const float BargeInRms = 0.085f;
    private static readonly TimeSpan SilenceCommitDelay = TimeSpan.FromMilliseconds(1250);
    private static readonly TimeSpan SilentSamplingInterval = TimeSpan.FromMilliseconds(3500);
    private const int PreRollMaxChunks = 6;
    private const int MaxUtterancePcmBytes = 16000 * 2 * 45;
    private const int MinUtterancePcmBytes = 16000 * 2 * 35 / 100;

    private readonly Window _presenceWindow;
    private readonly AgentRuntime _runtime;
    private readonly object _vadSync = new();
    private readonly Queue<byte[]> _preRoll = new();
    private readonly MemoryStream _speechPcm = new();

    private WindowsAudioRecorder? _vadRecorder;
    private CancellationTokenSource? _callCts;
    private DateTime _lastSpeechUtc;
    private DateTime _echoCooldownUntilUtc;
    private float _noiseFloorRms = 0.008f;
    private int _speechOnsetChunks;
    private int _bargeInChunks;
    private bool _inSpeech;
    private volatile bool _isProcessingUtterance;
    private volatile bool _isMuted;
    private volatile bool _greetingInProgress;

    private byte[]? _lastSampledLuma;
    private int _previewGeneration;
    private ScreenTarget? _target;
    private bool _disposed;

    public ScreenBorderOverlay Overlay { get; }
    public LiveCallCapsule Capsule { get; }
    public bool IsWatching { get; private set; }

    public ScreenWatchService(Window presenceWindow, AgentRuntime runtime, string? initialPresetName)
    {
        _presenceWindow = presenceWindow ?? throw new ArgumentNullException(nameof(presenceWindow));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));

        Overlay = new ScreenBorderOverlay { Preset = ParsePreset(initialPresetName) };
        Capsule = new LiveCallCapsule();

        Overlay.TargetLost += (_, _) => _presenceWindow.Dispatcher.BeginInvoke(OnTargetLost);
        Capsule.TargetPicked += (_, target) => SwitchTarget(target);
        Capsule.MuteChanged += (_, muted) => OnCapsuleMuteChanged(muted);
        Capsule.EndRequested += (_, _) => EndWatch();

        _runtime.LiveCallFrameGrabber = CaptureWatchedTargetPngAsync;
        _runtime.StateMachine.StateChanged += OnRuntimeStateChanged;
        _runtime.StageStatusChanged += OnRuntimeStageStatusChanged;
    }

    public static GlowPreset ParsePreset(string? presetName) =>
        presetName?.Trim().ToLowerInvariant() switch
        {
            "glacier" => GlowPreset.Glacier,
            "lantern" => GlowPreset.Lantern,
            "sagefog" => GlowPreset.SageFog,
            _ => GlowPreset.MistTeal
        };

    public void SetPreset(string? presetName, bool flashPreview = false)
    {
        if (_disposed)
        {
            return;
        }

        Overlay.Preset = ParsePreset(presetName);
        if (flashPreview && !IsWatching)
        {
            _ = FlashPreviewAsync();
        }
    }

    public async Task FlashScreenshotAsync(IntPtr? capturedHwnd = null)
    {
        if (_disposed)
        {
            return;
        }

        // Never play the shutter flash during an active Live Call; frame grabs are silent.
        if (IsWatching || _runtime.IsLiveCallActive)
        {
            return;
        }

        var gen = Interlocked.Increment(ref _previewGeneration);
        var target = ResolveTargetOrCurrentMonitor(capturedHwnd);

        WatchTarget(target);
        Overlay.Begin(breathe: false);
        ReassertTopmost(_presenceWindow);

        await Task.Delay(60);
        if (_disposed || gen != Volatile.Read(ref _previewGeneration))
        {
            return;
        }

        Overlay.PlayShutterSweep();
        await Task.Delay(1050);

        if (!_disposed && !IsWatching && gen == Volatile.Read(ref _previewGeneration))
        {
            Overlay.End();
        }
    }

    public void StartWatch(ScreenTarget? target = null)
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Increment(ref _previewGeneration);
        var resolved = target ?? ResolveTargetOrCurrentMonitor(null);
        if (IsWatching)
        {
            SwitchTarget(resolved);
            return;
        }

        IsWatching = true;
        _isMuted = false;
        _target = resolved;
        _lastSampledLuma = null;
        _noiseFloorRms = 0.008f;

        _callCts?.Cancel();
        _callCts?.Dispose();
        _callCts = new CancellationTokenSource();
        var callToken = _callCts.Token;

        BreathClock.Restart();
        WatchTarget(resolved);
        Overlay.Begin(breathe: true);

        Capsule.Show();
        Capsule.SetCurrentTarget(resolved);
        Capsule.PositionTopCenter(MonitorBoundsOf(resolved));
        Capsule.StartCall();
        Capsule.SetMuted(false, raiseEvent: false);
        Capsule.SetCallStatus("Watching");

        ReassertTopmost(_presenceWindow);
        ReassertTopmost(Capsule);

        StartVadLoop();
        _ = RunSilentVisualSamplingLoopAsync(callToken);
        _ = StartLiveCallRuntimeAsync(resolved, callToken);
    }

    public void SwitchTarget(ScreenTarget target)
    {
        if (_disposed)
        {
            return;
        }

        if (!IsWatching)
        {
            StartWatch(target);
            return;
        }

        _target = target;
        _lastSampledLuma = null;
        WatchTarget(target);
        Capsule.SetCurrentTarget(target);
        Capsule.PositionTopCenter(MonitorBoundsOf(target));
        ReassertTopmost(_presenceWindow);
        ReassertTopmost(Capsule);
        _runtime.UpdateLiveCallTarget(target.Label);
    }

    public void EndWatch()
    {
        if (_disposed || !IsWatching)
        {
            return;
        }

        IsWatching = false;
        _isMuted = false;
        _greetingInProgress = false;
        _target = null;
        _lastSampledLuma = null;
        StopVadLoop();
        try { _callCts?.Cancel(); } catch { }
        try { _callCts?.Dispose(); } catch { }
        _callCts = null;

        _runtime.EndLiveCall();
        Overlay.End();
        Capsule.StopCall();
        Capsule.Hide();
    }

    public void ToggleCallMute()
    {
        if (!_disposed && IsWatching)
        {
            Capsule.ToggleMute();
        }
    }

    public void HandleOrbClickDuringCall()
    {
        if (_disposed || !IsWatching)
        {
            return;
        }

        if (_runtime.StateMachine.CurrentState == AgentRuntimeState.Speaking || _greetingInProgress)
        {
            _greetingInProgress = false;
            _echoCooldownUntilUtc = DateTime.MinValue;
            _runtime.InterruptLiveCallSpeech();

            if (_isMuted)
            {
                Capsule.SetMuted(false, raiseEvent: true);
            }

            Capsule.SetCallStatus("Listening");
            _runtime.NotifyLiveCallListeningState(true);
            return;
        }

        ToggleCallMute();
    }

    public void ToggleWatch()
    {
        if (IsWatching)
        {
            EndWatch();
        }
        else
        {
            StartWatch();
        }
    }

    public void FeedAudioBands(float[] bands)
    {
        if (_disposed || !IsWatching || bands is null || bands.Length == 0)
        {
            return;
        }

        double sum = 0;
        for (var i = 0; i < bands.Length; i++)
        {
            sum += bands[i];
        }

        var level = Math.Clamp(sum / bands.Length, 0.0, 1.0);
        Capsule.SetMicLevel(level);
    }

    private void OnRuntimeStateChanged(object? sender, RuntimeStateTransition transition)
    {
        if (_disposed || !IsWatching)
        {
            return;
        }

        _presenceWindow.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !IsWatching)
            {
                return;
            }

            var status = transition.CurrentState switch
            {
                AgentRuntimeState.Listening => "Listening",
                AgentRuntimeState.Transcribing => "Transcribing...",
                AgentRuntimeState.Interpreting or AgentRuntimeState.Planning or AgentRuntimeState.Executing or AgentRuntimeState.Verifying => "Thinking",
                AgentRuntimeState.Speaking => "Speaking",
                _ => _isMuted ? "Muted" : "Watching"
            };
            Capsule.SetCallStatus(status);
        });
    }

    private void OnRuntimeStageStatusChanged(object? sender, string stageText)
    {
        if (_disposed || !IsWatching)
        {
            return;
        }

        _presenceWindow.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !IsWatching)
            {
                return;
            }

            if (stageText is "On call" or "Ready")
            {
                Capsule.SetCallStatus(_isMuted ? "Muted" : "Watching");
            }
            else if (stageText is "Listening" or "Speaking" or "Transcribing..." or "Preparing voice...")
            {
                Capsule.SetCallStatus(stageText);
            }
            else if (stageText.StartsWith("Thinking", StringComparison.OrdinalIgnoreCase) ||
                     stageText.StartsWith("Reading", StringComparison.OrdinalIgnoreCase) ||
                     stageText.StartsWith("Searching", StringComparison.OrdinalIgnoreCase))
            {
                Capsule.SetCallStatus("Thinking");
            }
        });
    }

    private async Task RunSilentVisualSamplingLoopAsync(CancellationToken ct)
    {
        try
        {
            // Give the initial greeting a brief head-start before first silent frame check.
            await Task.Delay(1200, ct);

            while (!ct.IsCancellationRequested && !_disposed && IsWatching)
            {
                if (!_isProcessingUtterance && !_greetingInProgress)
                {
                    await SampleWatchedScreenOnceAsync(ct);
                }

                await Task.Delay(SilentSamplingInterval, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal call termination.
        }
        catch (Exception ex)
        {
            _runtime.Logger.Warn("LiveCall", $"Silent visual sampling loop stopped: {ex.Message}");
        }
    }

    private async Task SampleWatchedScreenOnceAsync(CancellationToken ct)
    {
        var bounds = await GetWatchedBoundsAsync();
        if (bounds.Width <= 10 || bounds.Height <= 10)
        {
            return;
        }

        if (_runtime.ScreenAdapter is ScreenContextAdapter sca)
        {
            var (bgra, width, height) = await sca.CaptureRegionBgraAsync(
                bounds.Left, bounds.Top, bounds.Width, bounds.Height, ct);
            var currentLuma = LiveFrameChangeDetector.ComputeLumaFingerprintFromBgra(bgra, width, height);
            if (!LiveFrameChangeDetector.HasMeaningfulChange(_lastSampledLuma, currentLuma))
            {
                return;
            }

            var pngBytes = ScreenContextAdapter.EncodeBgraToPng(bgra, width, height);
            if (await _runtime.RefreshLiveCallScreenContextAsync(pngBytes, userUtteranceHint: null, ct))
            {
                _lastSampledLuma = currentLuma;
            }
        }
        else
        {
            var capture = await _runtime.ScreenAdapter.CaptureAsync("active_monitor", ct);
            if (capture.FullPng is { Length: > 0 })
            {
                await _runtime.RefreshLiveCallScreenContextAsync(capture.FullPng, userUtteranceHint: null, ct);
            }
        }
    }

    private async Task FlashPreviewAsync()
    {
        var gen = Interlocked.Increment(ref _previewGeneration);
        var target = ResolveTargetOrCurrentMonitor(null);
        WatchTarget(target);
        Overlay.Begin(breathe: false);
        ReassertTopmost(_presenceWindow);

        await Task.Delay(1200);
        if (!_disposed && !IsWatching && gen == Volatile.Read(ref _previewGeneration))
        {
            Overlay.End();
        }
    }

    private ScreenTarget ResolveTargetOrCurrentMonitor(IntPtr? hwnd)
    {
        if (hwnd is { } h && h != IntPtr.Zero)
        {
            return ScreenTargets.MonitorUnder(h);
        }

        var presenceHwnd = new WindowInteropHelper(_presenceWindow).Handle;
        return presenceHwnd != IntPtr.Zero
            ? ScreenTargets.MonitorUnder(presenceHwnd)
            : ScreenTargets.PrimaryMonitor();
    }

    private void WatchTarget(ScreenTarget target)
    {
        if (target.Kind == ScreenTargetKind.Monitor)
        {
            Overlay.WatchMonitor(target.Bounds);
        }
        else
        {
            Overlay.WatchWindow(target.Handle);
        }
    }

    private static System.Drawing.Rectangle MonitorBoundsOf(ScreenTarget target) =>
        target.Kind == ScreenTargetKind.Monitor
            ? target.Bounds
            : ScreenTargets.MonitorContaining(target.Bounds).Bounds;

    private void OnTargetLost()
    {
        if (!IsWatching)
        {
            return;
        }

        var fallback = ScreenTargets.MonitorContaining(Overlay.TargetBoundsPx);
        SwitchTarget(fallback);
    }

    private static void ReassertTopmost(Window window)
    {
        window.Topmost = false;
        window.Topmost = true;
    }

    private async Task StartLiveCallRuntimeAsync(ScreenTarget target, CancellationToken ct)
    {
        _greetingInProgress = true;
        try
        {
            await _runtime.StartLiveCallAsync(target.Label, ct);
        }
        catch (OperationCanceledException)
        {
            // Call ended or barged in before greeting completed.
        }
        catch (Exception ex)
        {
            _runtime.Logger.Warn("LiveCall", $"Live call start error: {ex.Message}");
        }
        finally
        {
            _greetingInProgress = false;
            _echoCooldownUntilUtc = DateTime.UtcNow.AddMilliseconds(320);
        }
    }

    private void OnCapsuleMuteChanged(bool muted)
    {
        _isMuted = muted;
        if (_disposed || !IsWatching)
        {
            return;
        }

        if (muted)
        {
            StopVadLoop();
            _runtime.NotifyLiveCallListeningState(false);
            Capsule.SetCallStatus("Muted");
        }
        else
        {
            StartVadLoop();
            Capsule.SetCallStatus("Watching");
        }
    }

    private void StartVadLoop()
    {
        if (_disposed || !IsWatching)
        {
            return;
        }

        try
        {
            if (_vadRecorder is null)
            {
                _vadRecorder = new WindowsAudioRecorder();
                _vadRecorder.AudioPcmChunkCaptured += OnVadPcmChunk;
            }

            if (_vadRecorder.IsRecording)
            {
                return;
            }

            ResetVadState();
            _vadRecorder.Start(bufferInternally: false);
        }
        catch (Exception ex)
        {
            _isMuted = true;
            _runtime.Logger.Warn("LiveCall", $"Could not start hands-free mic monitor: {ex.Message}");
            _presenceWindow.Dispatcher.BeginInvoke(() =>
            {
                Capsule.SetMuted(true, raiseEvent: false);
            });
        }
    }

    private void StopVadLoop()
    {
        if (_vadRecorder is not null && _vadRecorder.IsRecording)
        {
            try { _vadRecorder.DiscardCapture(); } catch { }
        }
        ResetVadState();
    }

    private void ResetVadState()
    {
        lock (_vadSync)
        {
            _preRoll.Clear();
            _speechPcm.SetLength(0);
            _inSpeech = false;
            _speechOnsetChunks = 0;
            _bargeInChunks = 0;
            _lastSpeechUtc = DateTime.MinValue;
        }
    }

    private void OnVadPcmChunk(object? sender, (byte[] PcmChunk, float Rms) frame)
    {
        if (_disposed || !IsWatching || _isMuted)
        {
            return;
        }

        var chunk = frame.PcmChunk;
        var rms = frame.Rms;
        var runtimeState = _runtime.StateMachine.CurrentState;

        // Voice barge-in: speaking loudly over Kiro's TTS interrupts speech mid-sentence and starts listening.
        if (runtimeState == AgentRuntimeState.Speaking || _greetingInProgress)
        {
            var triggeredBargeIn = false;
            lock (_vadSync)
            {
                _preRoll.Enqueue(chunk);
                while (_preRoll.Count > PreRollMaxChunks)
                {
                    _preRoll.Dequeue();
                }

                if (rms >= BargeInRms)
                {
                    _bargeInChunks++;
                    if (_bargeInChunks >= 2)
                    {
                        triggeredBargeIn = true;
                        _bargeInChunks = 0;
                        _inSpeech = true;
                        _speechOnsetChunks = 0;
                        _lastSpeechUtc = DateTime.UtcNow;
                        _speechPcm.SetLength(0);
                        while (_preRoll.Count > 0)
                        {
                            var pre = _preRoll.Dequeue();
                            _speechPcm.Write(pre, 0, pre.Length);
                        }
                    }
                }
                else
                {
                    _bargeInChunks = 0;
                }
            }

            if (triggeredBargeIn)
            {
                _greetingInProgress = false;
                _echoCooldownUntilUtc = DateTime.MinValue;
                _runtime.InterruptLiveCallSpeech();
                _presenceWindow.Dispatcher.BeginInvoke(() => _runtime.NotifyLiveCallListeningState(true));
            }
            else
            {
                _echoCooldownUntilUtc = DateTime.UtcNow.AddMilliseconds(320);
            }
            return;
        }

        var isRuntimeBusyOther = runtimeState is not (AgentRuntimeState.Idle or AgentRuntimeState.Listening)
                                 || _runtime.IsVoiceCapturing;
        if (_isProcessingUtterance || isRuntimeBusyOther)
        {
            ResetVadState();
            return;
        }

        if (DateTime.UtcNow < _echoCooldownUntilUtc)
        {
            return;
        }

        var bands = new float[5];
        WaveOutAudioPlayer.ComputeAudioBands16Bit(chunk, 0, 2, bands);

        double level = 0;
        for (var i = 0; i < bands.Length; i++)
        {
            level += bands[i];
        }
        level = Math.Clamp(level / bands.Length, 0.0, 1.0);

        _presenceWindow.Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed && IsWatching && !_isMuted)
            {
                Capsule.SetMicLevel(level);
            }
        });
        _runtime.PublishAudioInputBands(bands);

        byte[]? commitPcm = null;
        var startedSpeechNow = false;
        var endedShortNoise = false;
        var now = DateTime.UtcNow;

        lock (_vadSync)
        {
            if (!_inSpeech)
            {
                // Adapt ambient noise floor slowly while idle so quiet vs noisy rooms stay robust.
                if (rms < SpeechStartRms * 1.3f)
                {
                    _noiseFloorRms = Math.Clamp(_noiseFloorRms * 0.94f + rms * 0.06f, 0.004f, 0.022f);
                }

                var effectiveStartRms = Math.Max(SpeechStartRms, _noiseFloorRms * 2.4f);

                _preRoll.Enqueue(chunk);
                while (_preRoll.Count > PreRollMaxChunks)
                {
                    _preRoll.Dequeue();
                }

                if (rms >= effectiveStartRms)
                {
                    _speechOnsetChunks++;
                    if (_speechOnsetChunks >= 2)
                    {
                        _inSpeech = true;
                        _speechOnsetChunks = 0;
                        _lastSpeechUtc = now;
                        startedSpeechNow = true;
                        _speechPcm.SetLength(0);
                        while (_preRoll.Count > 0)
                        {
                            var pre = _preRoll.Dequeue();
                            _speechPcm.Write(pre, 0, pre.Length);
                        }
                    }
                }
                else
                {
                    _speechOnsetChunks = 0;
                }
            }
            else
            {
                var effectiveSilenceRms = Math.Max(SilenceRms, _noiseFloorRms * 1.5f);

                if (_speechPcm.Length + chunk.Length <= MaxUtterancePcmBytes)
                {
                    _speechPcm.Write(chunk, 0, chunk.Length);
                }

                if (rms >= effectiveSilenceRms)
                {
                    _lastSpeechUtc = now;
                }
                else if (now - _lastSpeechUtc >= SilenceCommitDelay || _speechPcm.Length >= MaxUtterancePcmBytes)
                {
                    if (_speechPcm.Length >= MinUtterancePcmBytes)
                    {
                        commitPcm = _speechPcm.ToArray();
                    }
                    else
                    {
                        endedShortNoise = true;
                    }
                    _speechPcm.SetLength(0);
                    _preRoll.Clear();
                    _inSpeech = false;
                    _speechOnsetChunks = 0;
                    _lastSpeechUtc = DateTime.MinValue;
                }
            }
        }

        if (startedSpeechNow)
        {
            _presenceWindow.Dispatcher.BeginInvoke(() => _runtime.NotifyLiveCallListeningState(true));
        }

        if (endedShortNoise)
        {
            _presenceWindow.Dispatcher.BeginInvoke(() => _runtime.NotifyLiveCallListeningState(false));
        }

        if (commitPcm is not null)
        {
            _isProcessingUtterance = true;
            var callToken = _callCts?.Token ?? CancellationToken.None;
            _ = Task.Run(() => ProcessLiveUtteranceAsync(commitPcm, callToken), callToken);
        }
    }

    private async Task ProcessLiveUtteranceAsync(byte[] pcmBytes, CancellationToken ct)
    {
        try
        {
            var wavBytes = WindowsAudioRecorder.WrapPcmAsWav(pcmBytes);
            await _runtime.SubmitLiveCallVoiceUtteranceAsync(wavBytes, ct);
        }
        catch (OperationCanceledException)
        {
            // Cancelled when call ended or interrupted.
        }
        catch (Exception ex)
        {
            _runtime.Logger.Warn("LiveCall", $"Live call voice turn failed: {ex.Message}");
        }
        finally
        {
            _echoCooldownUntilUtc = DateTime.UtcNow.AddMilliseconds(320);
            _isProcessingUtterance = false;
            ResetVadState();
            _ = _presenceWindow.Dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    Capsule.SetMicLevel(0);
                }
            });
        }
    }

    private async Task<System.Drawing.Rectangle> GetWatchedBoundsAsync()
    {
        if (_disposed || !IsWatching)
        {
            return System.Drawing.Rectangle.Empty;
        }

        return await _presenceWindow.Dispatcher.InvokeAsync(() =>
        {
            if (!IsWatching)
            {
                return System.Drawing.Rectangle.Empty;
            }
            var targetBounds = Overlay.TargetBoundsPx;
            if (targetBounds.Width > 10 && targetBounds.Height > 10)
            {
                return targetBounds;
            }
            return _target?.Bounds ?? System.Drawing.Rectangle.Empty;
        });
    }

    private async Task<byte[]?> CaptureWatchedTargetPngAsync(CancellationToken ct)
    {
        var bounds = await GetWatchedBoundsAsync();
        if (bounds.Width <= 10 || bounds.Height <= 10)
        {
            return null;
        }

        var label = _target?.Label ?? "Watched Screen";
        var capture = _runtime.ScreenAdapter is ScreenContextAdapter sca
            ? await sca.CaptureRegionAsync(bounds.Left, bounds.Top, bounds.Width, bounds.Height, label, ct)
            : await _runtime.ScreenAdapter.CaptureAsync("active_monitor", ct);
        return capture.FullPng;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        IsWatching = false;
        _isMuted = false;
        _greetingInProgress = false;
        _target = null;
        _lastSampledLuma = null;
        _runtime.StateMachine.StateChanged -= OnRuntimeStateChanged;
        _runtime.StageStatusChanged -= OnRuntimeStageStatusChanged;
        StopVadLoop();
        if (_vadRecorder is not null)
        {
            _vadRecorder.AudioPcmChunkCaptured -= OnVadPcmChunk;
            _vadRecorder.Dispose();
            _vadRecorder = null;
        }
        try { _callCts?.Cancel(); } catch { }
        try { _callCts?.Dispose(); } catch { }
        _runtime.EndLiveCall();
        try { Overlay.End(); } catch { }
        try { Overlay.Close(); } catch { }
        try { Capsule.StopCall(); } catch { }
        try { Capsule.Close(); } catch { }
    }
}
