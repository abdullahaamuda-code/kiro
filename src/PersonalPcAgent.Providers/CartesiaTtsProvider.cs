using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;

namespace PersonalPcAgent.Providers;

public sealed record CartesiaVoiceInfo(string Id, string Name, string Language, string Description);

/// <summary>
/// Text-to-speech provider backed by Cartesia Sonic (POST /tts/bytes) with DPAPI key-pool rotation,
/// selectable voices (GET /voices) and immediate barge-in cancellation.
/// </summary>
public sealed class CartesiaTtsProvider : ITextToSpeechProvider
{
    public const string DefaultBaseUrl = "https://api.cartesia.ai";

    private readonly HttpClient _http;
    private readonly ApiKeyPool _keyPool;
    private readonly Func<ProviderConfig> _configAccessor;
    private readonly string _baseUrl;

    public string ProviderId => "cartesia-tts";

    public bool IsAvailable
    {
        get
        {
            var cfg = _configAccessor();
            return !string.IsNullOrWhiteSpace(cfg.TtsVoiceId) && _keyPool.HasAnyKey;
        }
    }

    public CartesiaTtsProvider(
        HttpClient httpClient,
        ApiKeyPool keyPool,
        Func<ProviderConfig> configAccessor,
        string baseUrl = DefaultBaseUrl)
    {
        _http = httpClient;
        _keyPool = keyPool;
        _configAccessor = configAccessor;
        _baseUrl = baseUrl.TrimEnd('/');
    }

    public async Task<IReadOnlyList<CartesiaVoiceInfo>> ListVoicesAsync(CancellationToken cancellationToken = default)
    {
        var cfg = _configAccessor();
        var version = string.IsNullOrWhiteSpace(cfg.CartesiaVersion) ? "2026-08-14" : cfg.CartesiaVersion;

        return await _keyPool.ExecuteWithFailoverAsync(async (apiKey, ct) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/voices");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Headers.Add("Cartesia-Version", version);

            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderHttpException(response.StatusCode, $"Cartesia GET /voices returned {(int)response.StatusCode}.");
            }

            using var doc = JsonDocument.Parse(body);
            var arrayEl = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement
                : (doc.RootElement.TryGetProperty("data", out var dataEl) ? dataEl : default);

            var voices = new List<CartesiaVoiceInfo>();
            if (arrayEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arrayEl.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    var name = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                    var lang = item.TryGetProperty("language", out var langEl) ? langEl.GetString() ?? "" : "";
                    var desc = item.TryGetProperty("description", out var descEl) ? descEl.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(id))
                    {
                        voices.Add(new CartesiaVoiceInfo(id, name, lang, desc));
                    }
                }
            }

            return (IReadOnlyList<CartesiaVoiceInfo>)voices;
        }, cancellationToken);
    }

    public async Task<byte[]> SynthesizeWavAsync(string text, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var cfg = _configAccessor();
        if (string.IsNullOrWhiteSpace(cfg.TtsVoiceId))
        {
            throw new InvalidOperationException("Cartesia Voice ID is not configured.");
        }

        var chunks = SplitIntoSpeechChunks(text, maxChunkChars: 1200);
        if (chunks.Count <= 1)
        {
            return await SynthesizeSingleChunkWavAsync(text.Trim(), cfg, cancellationToken);
        }

        using var pcmStream = new MemoryStream();
        foreach (var chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var wav = await SynthesizeSingleChunkWavAsync(chunk, cfg, cancellationToken);
            var (offset, count) = FindWavDataRange(wav);
            if (count > 0)
            {
                pcmStream.Write(wav, offset, count);
            }
        }

        var combinedPcm = pcmStream.ToArray();
        return combinedPcm.Length == 0 ? [] : WrapWavPcm44100Mono16(combinedPcm);
    }

    private async Task<byte[]> SynthesizeSingleChunkWavAsync(string text, ProviderConfig cfg, CancellationToken cancellationToken)
    {
        var modelId = string.IsNullOrWhiteSpace(cfg.TtsModelId) ? "sonic-3.6" : cfg.TtsModelId;
        var version = string.IsNullOrWhiteSpace(cfg.CartesiaVersion) ? "2026-08-14" : cfg.CartesiaVersion;

        return await _keyPool.ExecuteWithFailoverAsync(async (apiKey, ct) =>
        {
            var payload = new
            {
                model_id = modelId,
                transcript = text,
                voice = new
                {
                    mode = "id",
                    id = cfg.TtsVoiceId
                },
                output_format = new
                {
                    container = "wav",
                    encoding = "pcm_s16le",
                    sample_rate = 44100
                }
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/tts/bytes")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Headers.Add("Cartesia-Version", version);

            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderHttpException(response.StatusCode, $"Cartesia TTS returned {(int)response.StatusCode}.");
            }

            return await response.Content.ReadAsByteArrayAsync(ct);
        }, cancellationToken);
    }

    internal static IReadOnlyList<string> SplitIntoSpeechChunks(string text, int maxChunkChars = 1200)
    {
        var normalized = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            return [];
        }

        if (normalized.Length <= maxChunkChars)
        {
            return [normalized];
        }

        var sentences = System.Text.RegularExpressions.Regex.Split(normalized, @"(?<=[.!?])\s+")
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrEmpty(s));

        var chunks = new List<string>();
        var current = new StringBuilder();

        foreach (var sentence in sentences)
        {
            if (sentence.Length > maxChunkChars)
            {
                if (current.Length > 0)
                {
                    chunks.Add(current.ToString());
                    current.Clear();
                }

                var words = sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (var word in words)
                {
                    if (current.Length > 0 && current.Length + 1 + word.Length > maxChunkChars)
                    {
                        chunks.Add(current.ToString());
                        current.Clear();
                    }

                    if (current.Length > 0) current.Append(' ');
                    current.Append(word);
                }
                continue;
            }

            if (current.Length > 0 && current.Length + 1 + sentence.Length > maxChunkChars)
            {
                chunks.Add(current.ToString());
                current.Clear();
            }

            if (current.Length > 0) current.Append(' ');
            current.Append(sentence);
        }

        if (current.Length > 0)
        {
            chunks.Add(current.ToString());
        }

        return chunks;
    }

    private static (int Offset, int Count) FindWavDataRange(byte[] wav)
    {
        if (wav.Length <= 44)
        {
            return (0, 0);
        }

        var pos = 12;
        while (pos + 8 <= wav.Length)
        {
            var chunkId = Encoding.ASCII.GetString(wav, pos, 4);
            var chunkSize = BitConverter.ToInt32(wav, pos + 4);
            var dataStart = pos + 8;
            if (chunkId == "data" && chunkSize > 0)
            {
                return (dataStart, Math.Min(chunkSize, wav.Length - dataStart));
            }

            if (chunkSize < 0)
            {
                break;
            }

            pos = dataStart + chunkSize + (chunkSize % 2);
        }

        return (44, wav.Length - 44);
    }

    private static byte[] WrapWavPcm44100Mono16(byte[] pcmBytes)
    {
        const int sampleRate = 44100;
        const short channels = 1;
        const short bitsPerSample = 16;
        using var ms = new MemoryStream(44 + pcmBytes.Length);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + pcmBytes.Length);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(pcmBytes.Length);
        bw.Write(pcmBytes);
        bw.Flush();
        return ms.ToArray();
    }

    public async Task SpeakAsync(string text, CancellationToken cancellationToken)
    {
        var wavBytes = await SynthesizeWavAsync(text, cancellationToken);
        if (wavBytes.Length <= 44)
        {
            return;
        }

        await PlayWavInMemoryAsync(wavBytes, cancellationToken);
    }

    public static void StopPlayback() => WaveOutAudioPlayer.StopPlayback();

    public static Task PlayWavInMemoryAsync(
        byte[] wavBytes,
        CancellationToken cancellationToken,
        Action<float[], float>? onAudioFrame = null) =>
        WaveOutAudioPlayer.PlayWavAsync(wavBytes, onAudioFrame, cancellationToken);
}
