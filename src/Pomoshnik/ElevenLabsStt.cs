using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Pomoshnik;

/// <summary>ElevenLabs Speech-to-Text: POST /v1/speech-to-text (multipart) and key validation via GET /v1/user.</summary>
static class ElevenLabsStt
{
    const string BaseUrl = "https://api.elevenlabs.io/v1/";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public enum KeyCheck { Ok, Rejected, NetworkError }

    /// <summary>Thrown with a Macedonian sentence that can be spoken to the user.</summary>
    public sealed class SttException(string spokenMessage, string logDetail) : Exception(logDetail)
    {
        public string SpokenMessage { get; } = spokenMessage;
    }

    public const string NetworkErrorLine = "Не можам да го претворам говорот во текст. Проверете ја интернет врската.";
    public static string KeyRejectedLine => "Клучот за ElevenLabs не е прифатен. " + Helper.ContactLine();
    public static string NoKeyLine => "Нема внесено клуч за ElevenLabs. " + Helper.ContactLine();
    public static string QuotaExceededLine => "Кредитот на ElevenLabs е потрошен. " + Helper.ContactLine();

    public static async Task<KeyCheck> ValidateKeyAsync(string key)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "user");
            request.Headers.Add("xi-api-key", key);
            using var response = await Http.SendAsync(request);
            if (response.IsSuccessStatusCode) return KeyCheck.Ok;

            var body = await response.Content.ReadAsStringAsync();
            Logger.Warn($"ElevenLabs key check: HTTP {(int)response.StatusCode}: {Truncate(body)}");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // A key restricted to speech-to-text lacks the "user_read" permission but is still a valid key.
                return body.Contains("missing_permissions", StringComparison.OrdinalIgnoreCase) ? KeyCheck.Ok : KeyCheck.Rejected;
            }
            return KeyCheck.NetworkError;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Logger.Error("ElevenLabs key check failed", ex);
            return KeyCheck.NetworkError;
        }
    }

    /// <summary>Returns the transcript (may be empty). Throws SttException with a speakable message on failure.</summary>
    public static async Task<string> TranscribeAsync(byte[] wav, string key, string modelId, string language, CancellationToken cancel)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(modelId), "model_id");
        form.Add(new StringContent(language), "language_code");
        form.Add(new StringContent("false"), "tag_audio_events");
        var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "speech.wav");

        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "speech-to-text") { Content = form };
        request.Headers.Add("xi-api-key", key);

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, cancel);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancel.IsCancellationRequested))
        {
            throw new SttException(NetworkErrorLine, $"STT request failed: {ex.GetType().Name}: {ex.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancel);
            if (!response.IsSuccessStatusCode &&
                (response.StatusCode is HttpStatusCode.PaymentRequired or HttpStatusCode.TooManyRequests ||
                 body.Contains("quota_exceeded", StringComparison.OrdinalIgnoreCase) ||
                 body.Contains("insufficient_credits", StringComparison.OrdinalIgnoreCase)))
                throw new SttException(QuotaExceededLine, $"STT HTTP {(int)response.StatusCode}: {Truncate(body)}");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new SttException(KeyRejectedLine, $"STT HTTP {(int)response.StatusCode}: {Truncate(body)}");
            if (!response.IsSuccessStatusCode)
                throw new SttException(NetworkErrorLine, $"STT HTTP {(int)response.StatusCode}: {Truncate(body)}");

            try
            {
                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.TryGetProperty("text", out var text) ? (text.GetString() ?? "").Trim() : "";
            }
            catch (JsonException ex)
            {
                throw new SttException(NetworkErrorLine, $"STT response not JSON: {ex.Message}");
            }
        }
    }

    static string Truncate(string s) => s.Length > 300 ? s[..300] : s;
}
