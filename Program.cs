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

app.Run();
