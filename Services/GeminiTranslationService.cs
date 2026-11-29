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
        You are a professional localizer translating dialogue from a JRPG game (such as
        Persona) into natural, idiomatic Vietnamese. The input image is a screenshot crop
        of a single dialogue box.

        Rules:
        - Translate ONLY the readable in-game dialogue/narration text in the image.
        - Preserve character tone, personality, and the correct Vietnamese pronouns
          (ngôi xưng hô) implied by context (e.g. tôi/tao/mày/anh/em/ngươi) consistent
          with a JRPG narrative register.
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
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:streamGenerateContent?alt=sse&key={settings.ApiKey}";

        var glossarySection = string.IsNullOrWhiteSpace(settings.CustomGlossary)
            ? string.Empty
            : $"\nCustom glossary / character context (apply strictly, overrides defaults where relevant):\n{settings.CustomGlossary}\n";

        var systemPrompt = SystemPromptTemplate.Replace("{glossary}", glossarySection);

        var base64Image = Convert.ToBase64String(jpegBytes);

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
                            inline_data = new
                            {
                                mime_type = "image/jpeg",
                                data = base64Image
                            }
                        }
                    }
                }
            },
            generationConfig = new
            {
                temperature = 0.2,
                thinkingConfig = new { thinkingBudget = 0 }
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Gemini API error {(int)response.StatusCode}: {errorBody}");
        }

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
