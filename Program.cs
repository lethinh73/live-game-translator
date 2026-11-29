using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using PersonaLiveTranslator.Components;
using PersonaLiveTranslator.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddSingleton<SettingsService>();
builder.Services.AddHttpClient<GeminiTranslationService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
});

// Persist DataProtection keys to the same mounted volume as settings.json.
// Without this, every `docker run` (image rebuild/redeploy) generates a new
// key ring, so any antiforgery cookie the browser already holds from a
// previous container instance fails to decrypt — every new Blazor Server
// circuit then crashes immediately with AntiforgeryValidationException and
// the page gets stuck in an infinite reconnect loop until the stale cookie
// is cleared. Keeping the keys on the volume makes redeploys transparent.
var keysDir = builder.Configuration["SettingsDirectory"] ?? "/data";
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(keysDir, "keys")));

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Dedicated plain-HTTP endpoint for uploading a captured dialogue-box JPEG and
// streaming back the Gemini translation as Server-Sent Events. Deliberately
// NOT routed through the Blazor Server SignalR circuit: that channel is meant
// for small UI-update messages and has a ~32KB default message size limit.
// A full-resolution JPEG crop of a large dialogue region easily exceeds that,
// which silently kills the circuit the instant it's sent (confirmed: the
// browser then auto-reconnects a brand new circuit every ~200ms forever,
// matching the capture poll interval exactly).
app.MapPost("/api/translate", async (
    HttpRequest request,
    HttpResponse response,
    SettingsService settingsService,
    GeminiTranslationService gemini,
    CancellationToken ct) =>
{
    var settings = settingsService.Current;
    if (string.IsNullOrWhiteSpace(settings.ApiKey))
    {
        response.StatusCode = StatusCodes.Status400BadRequest;
        await response.WriteAsync("Gemini API key is not configured.", ct);
        return;
    }

    using var ms = new MemoryStream();
    await request.Body.CopyToAsync(ms, ct);
    var jpegBytes = ms.ToArray();

    response.ContentType = "text/event-stream";
    response.Headers.CacheControl = "no-cache";

    async Task WriteEventAsync(string eventName, string data)
    {
        if (eventName != "message")
        {
            await response.WriteAsync($"event: {eventName}\n", ct);
        }
        await response.WriteAsync($"data: {JsonSerializer.Serialize(data)}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

    try
    {
        var full = await gemini.TranslateStreamAsync(
            jpegBytes,
            settings,
            chunk => WriteEventAsync("message", chunk),
            ct);

        await WriteEventAsync("done", full);
    }
    catch (Exception ex)
    {
        await WriteEventAsync("error", ex.Message);
    }
}).DisableAntiforgery();

app.Run();
