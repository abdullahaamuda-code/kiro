using System.Net.Http.Headers;
using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;

namespace PersonalPcAgent.Providers;

/// <summary>
/// Speech-to-text provider backed by Groq Whisper (https://api.groq.com/openai/v1/audio/transcriptions)
/// with DPAPI multi-key failover.
/// </summary>
public sealed class GroqWhisperSttProvider : ISpeechToTextProvider
{
    public const string DefaultEndpoint = "https://api.groq.com/openai/v1/audio/transcriptions";

    private readonly HttpClient _http;
    private readonly ApiKeyPool _keyPool;
    private readonly Func<ProviderConfig> _configAccessor;
    private readonly string _endpoint;

    public string ProviderId => "groq-whisper";

    public bool IsAvailable =>
        WindowsAudioRecorder.HasCaptureDevice() && _keyPool.HasAnyKey;

    public GroqWhisperSttProvider(
        HttpClient httpClient,
        ApiKeyPool keyPool,
        Func<ProviderConfig> configAccessor,
        string endpoint = DefaultEndpoint)
    {
        _http = httpClient;
        _keyPool = keyPool;
        _configAccessor = configAccessor;
        _endpoint = endpoint;
    }

    public Task<string> TranscribeAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("Use TranscribeAudioBytesAsync(wavBytes, ct) with push-to-talk audio capture.");

    public async Task<string> TranscribeAudioBytesAsync(byte[] wavBytes, CancellationToken cancellationToken)
    {
        if (wavBytes is null || wavBytes.Length <= 44)
        {
            return string.Empty;
        }

        var cfg = _configAccessor();
        var model = string.IsNullOrWhiteSpace(cfg.SttModelId) ? "whisper-large-v3-turbo" : cfg.SttModelId;
        var language = string.IsNullOrWhiteSpace(cfg.SttLanguage) ? "en" : cfg.SttLanguage;

        return await _keyPool.ExecuteWithFailoverAsync(async (apiKey, ct) =>
        {
            using var form = new MultipartFormDataContent();
            var audioContent = new ByteArrayContent(wavBytes);
            audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");

            form.Add(audioContent, "file", "ptt.wav");
            form.Add(new StringContent(model), "model");
            form.Add(new StringContent("json"), "response_format");
            form.Add(new StringContent(language), "language");

            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = form
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderHttpException(
                    response.StatusCode,
                    $"Groq STT returned {(int)response.StatusCode} ({response.ReasonPhrase}).");
            }

            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("text", out var textProp)
                ? (textProp.GetString() ?? string.Empty).Trim()
                : string.Empty;
        }, cancellationToken);
    }
}
