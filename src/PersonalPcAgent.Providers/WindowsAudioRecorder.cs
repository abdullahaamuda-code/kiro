using System.Runtime.InteropServices;
using System.Text;

namespace PersonalPcAgent.Providers;

/// <summary>
/// Captures push-to-talk microphone audio in-memory as 16kHz 16-bit mono PCM WAV via winmm.dll.
/// Never persists raw audio to disk (docs/06).
/// </summary>
public sealed class WindowsAudioRecorder : IDisposable
{
    private const int SampleRate = 16000;
    private const short Channels = 1;
    private const short BitsPerSample = 16;
    private const int BufferMs = 100;
    private const int BufferCount = 4;
    public const int MaxCaptureSeconds = 600;

    private const int MmWimData = 0x3C0;
    private const uint CallbackFunction = 0x00030000;

    private delegate void WaveInProc(nint hwi, uint uMsg, nint dwInstance, nint dwParam1, nint dwParam2);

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
    private static extern int waveInGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern int waveInOpen(out nint phwi, uint uDeviceID, ref WaveFormatEx pwfx, WaveInProc dwCallback, nint dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveInPrepareHeader(nint hwi, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInUnprepareHeader(nint hwi, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInAddBuffer(nint hwi, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInStart(nint hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInStop(nint hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInReset(nint hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInClose(nint hwi);

    private readonly object _sync = new();
    private readonly MemoryStream _pcmBuffer = new();
    private readonly List<(nint HeaderPtr, GCHandle HeaderHandle, GCHandle DataHandle)> _buffers = [];
    private nint _hWaveIn;
    private WaveInProc? _callbackDelegate;
    private volatile bool _isRecording;
    private volatile bool _bufferInternally = true;
    private bool _disposed;

    public event EventHandler<float[]>? AudioInputLevelFrame;
    public event EventHandler<(byte[] PcmChunk, float Rms)>? AudioPcmChunkCaptured;

    public static bool HasCaptureDevice() => waveInGetNumDevs() > 0;
    public bool IsRecording => _isRecording;

    public void Start(bool bufferInternally = true)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isRecording)
            {
                return;
            }

            if (!HasCaptureDevice())
            {
                throw new InvalidOperationException("No Windows audio input device detected.");
            }

            _bufferInternally = bufferInternally;
            _pcmBuffer.SetLength(0);

            var format = new WaveFormatEx
            {
                wFormatTag = 1, // PCM
                nChannels = (ushort)Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = (ushort)BitsPerSample,
                nBlockAlign = (ushort)(Channels * (BitsPerSample / 8)),
                nAvgBytesPerSec = (uint)(SampleRate * Channels * (BitsPerSample / 8)),
                cbSize = 0
            };

            _callbackDelegate = OnWaveInMessage;
            var res = waveInOpen(out _hWaveIn, 0xFFFFFFFF /* WAVE_MAPPER */, ref format, _callbackDelegate, nint.Zero, CallbackFunction);
            if (res != 0 || _hWaveIn == nint.Zero)
            {
                throw new InvalidOperationException($"Failed to open microphone capture device (winmm error {res}).");
            }

            var bytesPerBuffer = SampleRate * Channels * (BitsPerSample / 8) * BufferMs / 1000;
            for (var i = 0; i < BufferCount; i++)
            {
                var data = new byte[bytesPerBuffer];
                var dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
                var hdr = new WaveHdr
                {
                    lpData = dataHandle.AddrOfPinnedObject(),
                    dwBufferLength = (uint)bytesPerBuffer
                };

                var hdrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHdr>());
                Marshal.StructureToPtr(hdr, hdrPtr, false);
                _ = waveInPrepareHeader(_hWaveIn, hdrPtr, (uint)Marshal.SizeOf<WaveHdr>());
                _ = waveInAddBuffer(_hWaveIn, hdrPtr, (uint)Marshal.SizeOf<WaveHdr>());
                _buffers.Add((hdrPtr, default, dataHandle));
            }

            _isRecording = true;
            _ = waveInStart(_hWaveIn);
        }
    }

    public byte[] StopAndGetWavBytes()
    {
        lock (_sync)
        {
            if (!_isRecording)
            {
                return [];
            }

            _isRecording = false;
            if (_hWaveIn != nint.Zero)
            {
                _ = waveInStop(_hWaveIn);
                _ = waveInReset(_hWaveIn);
                foreach (var (hdrPtr, _, dataHandle) in _buffers)
                {
                    _ = waveInUnprepareHeader(_hWaveIn, hdrPtr, (uint)Marshal.SizeOf<WaveHdr>());
                    Marshal.FreeHGlobal(hdrPtr);
                    if (dataHandle.IsAllocated)
                    {
                        dataHandle.Free();
                    }
                }

                _buffers.Clear();
                _ = waveInClose(_hWaveIn);
                _hWaveIn = nint.Zero;
            }

            var pcm = _pcmBuffer.ToArray();
            _pcmBuffer.SetLength(0);
            return pcm.Length == 0 ? [] : WrapPcmAsWav(pcm);
        }
    }

    public void DiscardCapture()
    {
        _ = StopAndGetWavBytes();
    }

    private void OnWaveInMessage(nint hwi, uint uMsg, nint dwInstance, nint dwParam1, nint dwParam2)
    {
        if (uMsg != MmWimData || !_isRecording || dwParam1 == nint.Zero)
        {
            return;
        }

        var hdr = Marshal.PtrToStructure<WaveHdr>(dwParam1);
        if (hdr.dwBytesRecorded > 0 && hdr.lpData != nint.Zero)
        {
            var chunk = new byte[hdr.dwBytesRecorded];
            Marshal.Copy(hdr.lpData, chunk, 0, chunk.Length);

            if (_bufferInternally)
            {
                lock (_sync)
                {
                    var maxBytes = SampleRate * Channels * (BitsPerSample / 8) * MaxCaptureSeconds;
                    if (_pcmBuffer.Length + chunk.Length <= maxBytes)
                    {
                        _pcmBuffer.Write(chunk, 0, chunk.Length);
                    }
                }
            }

            if (AudioPcmChunkCaptured is not null)
            {
                var rms = ComputeRms16Bit(chunk);
                AudioPcmChunkCaptured.Invoke(this, (chunk, rms));
            }

            if (AudioInputLevelFrame is not null && chunk.Length >= 64)
            {
                var bands = new float[5];
                WaveOutAudioPlayer.ComputeAudioBands16Bit(chunk, 0, Channels * (BitsPerSample / 8), bands);
                AudioInputLevelFrame.Invoke(this, bands);
            }
        }

        if (_isRecording && _hWaveIn != nint.Zero)
        {
            _ = waveInAddBuffer(_hWaveIn, dwParam1, (uint)Marshal.SizeOf<WaveHdr>());
        }
    }

    public static float ComputeRms16Bit(byte[] pcmBytes)
    {
        if (pcmBytes is null || pcmBytes.Length < 2)
        {
            return 0f;
        }

        double sumSq = 0;
        var samples = pcmBytes.Length / 2;
        for (var i = 0; i < samples; i++)
        {
            var s = (short)(pcmBytes[i * 2] | (pcmBytes[i * 2 + 1] << 8));
            var norm = s / 32768.0;
            sumSq += norm * norm;
        }
        return samples > 0 ? (float)Math.Sqrt(sumSq / samples) : 0f;
    }

    public static byte[] WrapPcmAsWav(byte[] pcmBytes)
    {
        using var ms = new MemoryStream(44 + pcmBytes.Length);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        var byteRate = SampleRate * Channels * (BitsPerSample / 8);
        var blockAlign = (short)(Channels * (BitsPerSample / 8));

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + pcmBytes.Length);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(Channels);
        bw.Write(SampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(BitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(pcmBytes.Length);
        bw.Write(pcmBytes);
        bw.Flush();

        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _ = StopAndGetWavBytes();
        _pcmBuffer.Dispose();
        _disposed = true;
    }
}
