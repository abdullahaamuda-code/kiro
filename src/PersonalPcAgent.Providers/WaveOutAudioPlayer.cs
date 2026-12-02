using System.Runtime.InteropServices;
using System.Text;

namespace PersonalPcAgent.Providers;

/// <summary>
/// Plays PCM WAV audio directly through Windows winmm waveOut APIs, handling streaming RIFF headers
/// cleanly and supporting instant cancellation (barge-in).
/// </summary>
public static class WaveOutAudioPlayer
{
    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint WhdrDone = 0x00000001;
    private static readonly object PlaybackSync = new();
    private static nint _activeWaveOut;

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public nint lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public nint dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public nint lpNext;
        public nint reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out nint phwo, uint uDeviceID, ref WaveFormatEx pwfx, nint dwCallback, nint dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(nint hwo, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(nint hwo, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(nint hwo, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(nint hwo);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(nint hwo);

    public static void StopPlayback()
    {
        lock (PlaybackSync)
        {
            if (_activeWaveOut != nint.Zero)
            {
                _ = waveOutReset(_activeWaveOut);
            }
        }
    }

    public static Task PlayWavAsync(byte[] wavBytes, CancellationToken cancellationToken) =>
        PlayWavAsync(wavBytes, onAudioFrame: null, cancellationToken);

    public static async Task PlayWavAsync(
        byte[] wavBytes,
        Action<float[], float>? onAudioFrame,
        CancellationToken cancellationToken)
    {
        if (waveOutGetNumDevs() == 0)
        {
            throw new InvalidOperationException("No Windows audio output device is available.");
        }

        if (!TryParseWav(wavBytes, out var format, out var pcmData))
        {
            throw new InvalidDataException("Audio payload is not a valid PCM WAV stream.");
        }

        if (pcmData.Length == 0)
        {
            return;
        }

        StopPlayback();

        var dataHandle = GCHandle.Alloc(pcmData, GCHandleType.Pinned);
        var hdrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHdr>());
        nint hWaveOut = nint.Zero;

        try
        {
            var openRes = waveOutOpen(out hWaveOut, WaveMapper, ref format, nint.Zero, nint.Zero, 0);
            if (openRes != 0 || hWaveOut == nint.Zero)
            {
                throw new InvalidOperationException($"Could not open Windows audio output device (winmm error {openRes}).");
            }

            lock (PlaybackSync)
            {
                _activeWaveOut = hWaveOut;
            }

            var hdr = new WaveHdr
            {
                lpData = dataHandle.AddrOfPinnedObject(),
                dwBufferLength = (uint)pcmData.Length
            };
            Marshal.StructureToPtr(hdr, hdrPtr, false);

            var prepRes = waveOutPrepareHeader(hWaveOut, hdrPtr, (uint)Marshal.SizeOf<WaveHdr>());
            if (prepRes != 0)
            {
                throw new InvalidOperationException($"waveOutPrepareHeader failed (winmm error {prepRes}).");
            }

            var writeRes = waveOutWrite(hWaveOut, hdrPtr, (uint)Marshal.SizeOf<WaveHdr>());
            if (writeRes != 0)
            {
                throw new InvalidOperationException($"waveOutWrite failed (winmm error {writeRes}).");
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var bytesPerSec = format.nAvgBytesPerSec > 0 ? (double)format.nAvgBytesPerSec : 88200.0;
            var blockAlign = Math.Max(2, (int)format.nBlockAlign);
            var bands = new float[5];

            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    _ = waveOutReset(hWaveOut);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var currentHdr = Marshal.PtrToStructure<WaveHdr>(hdrPtr);
                if ((currentHdr.dwFlags & WhdrDone) != 0)
                {
                    break;
                }

                if (onAudioFrame is not null && format.wBitsPerSample == 16 && pcmData.Length >= blockAlign * 16)
                {
                    var bytePos = (int)(sw.Elapsed.TotalSeconds * bytesPerSec);
                    bytePos = Math.Clamp(bytePos - (bytePos % blockAlign), 0, Math.Max(0, pcmData.Length - blockAlign));
                    var progress = pcmData.Length > 0 ? Math.Clamp((float)bytePos / pcmData.Length, 0f, 1f) : 0f;
                    ComputeAudioBands16Bit(pcmData, bytePos, blockAlign, bands);
                    onAudioFrame(bands, progress);
                }

                await Task.Delay(28, cancellationToken).ConfigureAwait(false);
            }

            if (onAudioFrame is not null)
            {
                Array.Clear(bands);
                onAudioFrame(bands, 1f);
            }
        }
        catch (OperationCanceledException)
        {
            if (hWaveOut != nint.Zero)
            {
                _ = waveOutReset(hWaveOut);
            }
            throw;
        }
        finally
        {
            lock (PlaybackSync)
            {
                if (_activeWaveOut == hWaveOut)
                {
                    _activeWaveOut = nint.Zero;
                }
            }

            if (hWaveOut != nint.Zero)
            {
                _ = waveOutReset(hWaveOut);
                _ = waveOutUnprepareHeader(hWaveOut, hdrPtr, (uint)Marshal.SizeOf<WaveHdr>());
                _ = waveOutClose(hWaveOut);
            }

            Marshal.FreeHGlobal(hdrPtr);
            if (dataHandle.IsAllocated)
            {
                dataHandle.Free();
            }
        }
    }

    public static void ComputeAudioBands16Bit(byte[] pcm, int bytePos, int blockAlign, float[] bands)
    {
        // Analyze ~32ms window across 5 overlapping sub-windows with vowel/consonant weighting
        const int totalSamples = 640;
        var windowBytes = Math.Min(totalSamples * blockAlign, pcm.Length - bytePos);
        if (windowBytes < blockAlign * 10)
        {
            Array.Clear(bands);
            return;
        }

        var samples = windowBytes / blockAlign;
        var segLen = Math.Max(1, samples / 5);
        short prev = 0;

        for (var b = 0; b < 5; b++)
        {
            var startSample = b * segLen;
            var endSample = Math.Min(samples, startSample + segLen);
            double sumSq = 0;
            double diffSq = 0;
            var count = 0;

            for (var s = startSample; s < endSample; s++)
            {
                var idx = bytePos + s * blockAlign;
                if (idx + 1 >= pcm.Length) break;
                var sample = (short)(pcm[idx] | (pcm[idx + 1] << 8));
                var norm = sample / 32768.0;
                sumSq += norm * norm;
                var diff = (sample - prev) / 32768.0;
                diffSq += diff * diff;
                prev = sample;
                count++;
            }

            if (count == 0)
            {
                bands[b] = 0f;
                continue;
            }

            var rms = Math.Sqrt(sumSq / count);
            var flux = Math.Sqrt(diffSq / count);
            // Weight center bands slightly higher for natural mouth silhouette while responding to speech transients
            var centerWeight = b switch { 2 => 1.25, 1 or 3 => 1.12, _ => 0.92 };
            var level = (rms * 3.8 + flux * 1.4) * centerWeight;
            bands[b] = (float)Math.Clamp(level, 0.0, 1.0);
        }
    }

    public static bool TryExtractPcmPayload(
        byte[] wavBytes,
        out int sampleRate,
        out short channels,
        out short bitsPerSample,
        out byte[] pcmData)
    {
        if (TryParseWav(wavBytes, out var fmt, out pcmData))
        {
            sampleRate = (int)fmt.nSamplesPerSec;
            channels = (short)fmt.nChannels;
            bitsPerSample = (short)fmt.wBitsPerSample;
            return true;
        }

        sampleRate = 0;
        channels = 0;
        bitsPerSample = 0;
        return false;
    }

    private static bool TryParseWav(byte[] wavBytes, out WaveFormatEx format, out byte[] pcmData)
    {
        format = default;
        pcmData = [];

        if (wavBytes.Length < 44 ||
            Encoding.ASCII.GetString(wavBytes, 0, 4) != "RIFF" ||
            Encoding.ASCII.GetString(wavBytes, 8, 4) != "WAVE")
        {
            return false;
        }

        var hasFmt = false;
        var offset = 12;
        while (offset + 8 <= wavBytes.Length)
        {
            var chunkId = Encoding.ASCII.GetString(wavBytes, offset, 4);
            var rawSize = BitConverter.ToUInt32(wavBytes, offset + 4);
            var dataStart = offset + 8;

            if (chunkId == "fmt " && dataStart + 16 <= wavBytes.Length)
            {
                format = new WaveFormatEx
                {
                    wFormatTag = BitConverter.ToUInt16(wavBytes, dataStart),
                    nChannels = BitConverter.ToUInt16(wavBytes, dataStart + 2),
                    nSamplesPerSec = BitConverter.ToUInt32(wavBytes, dataStart + 4),
                    nAvgBytesPerSec = BitConverter.ToUInt32(wavBytes, dataStart + 8),
                    nBlockAlign = BitConverter.ToUInt16(wavBytes, dataStart + 12),
                    wBitsPerSample = BitConverter.ToUInt16(wavBytes, dataStart + 14),
                    cbSize = 0
                };
                hasFmt = true;
            }
            else if (chunkId == "data")
            {
                var available = wavBytes.Length - dataStart;
                // Streaming TTS endpoints often set data chunk size to 0xFFFFFFFF or 0; clamp safely to actual payload length.
                var len = (rawSize == 0 || rawSize == 0xFFFFFFFF || rawSize > (uint)available)
                    ? available
                    : (int)rawSize;

                pcmData = new byte[len];
                Buffer.BlockCopy(wavBytes, dataStart, pcmData, 0, len);
                return hasFmt;
            }

            if (rawSize == 0xFFFFFFFF || dataStart + (long)rawSize > wavBytes.Length)
            {
                break;
            }

            offset = dataStart + (int)rawSize;
            if ((rawSize & 1) == 1 && offset < wavBytes.Length)
            {
                offset++;
            }
        }

        return false;
    }
}
