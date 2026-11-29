using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PersonaLiveTranslator.Models;

namespace PersonaLiveTranslator.Services;

/// <summary>
/// Streams a JPEG dialogue-box crop to the Gemini API and relays the Vietnamese
/// translation back token-by-token as it is generated (Server-Sent Events), so the
/// UI can render it live instead of waiting for the full response.
/// </summary>
public class GeminiTranslationService
{
    private readonly HttpClient _http;

    private const string SystemPromptTemplate = """
        You are a professional localizer translating in-game dialogue/narration text
        from any video game into natural, idiomatic Vietnamese. The input image is a
        crop of a single dialogue box or subtitle line, captured either from a screen
        share or from a camera pointed at a physical screen/handheld/console display.

        Rules:
        - Translate ONLY the readable in-game dialogue/narration/subtitle text in the
          image. Ignore HUD elements, menus, glare, reflections, or camera framing that
          are not part of the actual dialogue text.
        - Preserve character tone, personality, and the correct Vietnamese pronouns
          (ngôi xưng hô) implied by context (e.g. tôi/tao/mày/anh/em/ngươi), matching the
          genre and register of whatever game this is (action, RPG, visual novel, etc.).
        - Return ONLY the Vietnamese translation text. No markdown, no quotes, no notes,
          no romaji/original text, no explanations.
        - If the image contains no readable dialogue text, return an empty string.
        {glossary}
        """;

    public GeminiTranslationService(HttpClient http)
    {
        _http = http;
    }

    public async Task<string> TranslateStreamAsync(
        byte[] jpegBytes,
        AppSettings settings,
        Func<string, Task> onChunk,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Gemini API key is not configured.");
        }

        var model = string.IsNullOrWhiteSpace(settings.Model) ? "gemini-3.5-flash-lite" : settings.Model;

        var glossarySection = string.IsNullOrWhiteSpace(settings.CustomGlossary)
            ? string.Empty
            : $"\nCustom glossary / character context (apply strictly, overrides defaults where relevant):\n{settings.CustomGlossary}\n";

        var systemPrompt = SystemPromptTemplate.Replace("{glossary}", glossarySection);
        var base64Image = Convert.ToBase64String(jpegBytes);

        // Try with thinkingBudget=0 first (eliminates reasoning latency on models that
        // support it, e.g. gemini-3.8-flash). Some lite-tier models (confirmed with
        // gemini-3.5-flash-lite) reject thinkingBudget=0 with 400 INVALID_ARGUMENT
        // because they enforce a non-zero minimum thinking budget, so on that specific
        // failure we transparently retry once without thinkingConfig at all.
        using var response = await SendRequestAsync(model, systemPrompt, base64Image, settings.ApiKey, includeThinkingConfig: true, ct);

        if (response.IsSuccessStatusCode)
        {
            return await ConsumeSseStreamAsync(response, onChunk, ct);
        }

        if (response.StatusCode == System.Net.HttpStatusCode.BadRequest)
        {
            using var retryResponse = await SendRequestAsync(model, systemPrompt, base64Image, settings.ApiKey, includeThinkingConfig: false, ct);
            if (retryResponse.IsSuccessStatusCode)
            {
                return await ConsumeSseStreamAsync(retryResponse, onChunk, ct);
            }

            var retryError = await retryResponse.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Gemini API error {(int)retryResponse.StatusCode}: {retryError}");
        }

        var errorBody = await response.Content.ReadAsStringAsync(ct);
        throw new HttpRequestException($"Gemini API error {(int)response.StatusCode}: {errorBody}");
    }

    private async Task<HttpResponseMessage> SendRequestAsync(
        string model,
        string systemPrompt,
        string base64Image,
        string apiKey,
        bool includeThinkingConfig,
        CancellationToken ct)
    {
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:streamGenerateContent?alt=sse&key={apiKey}";

        object generationConfig = includeThinkingConfig
            ? new { temperature = 0.2, thinkingConfig = new { thinkingBudget = 0 } }
            : new { temperature = 0.2 };

        var payload = new
        {
            systemInstruction = new
            {
                parts = new[] { new { text = systemPrompt } }
            },
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new object[]
                    {
                        new { text = "Translate the dialogue in this screenshot to Vietnamese." },
                        new
                        {
                            inlineData = new
                            {
                                mimeType = "image/jpeg",
                                data = base64Image
                            }
                        }
                    }
                }
            },
            generationConfig
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task<string> ConsumeSseStreamAsync(
        HttpResponseMessage response,
        Func<string, Task> onChunk,
        CancellationToken ct)
    {
        var fullText = new StringBuilder();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                break; // stream ended
            }
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:"))
            {
                continue;
            }

            var jsonPart = line["data:".Length..].Trim();
            if (jsonPart is "[DONE]" or "")
            {
                continue;
            }

            string? chunkText = null;
            try
            {
                using var doc = JsonDocument.Parse(jsonPart);
                chunkText = doc.RootElement
                    .GetProperty("candidates")[0]
                    .GetProperty("content")
                    .GetProperty("parts")[0]
                    .GetProperty("text")
                    .GetString();
            }
            catch
            {
                // Non-text chunks (e.g. finishReason-only events) are ignored.
            }

            if (!string.IsNullOrEmpty(chunkText))
            {
                fullText.Append(chunkText);
                await onChunk(chunkText);
            }
        }

        return fullText.ToString();
    }
}
