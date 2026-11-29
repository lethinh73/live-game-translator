using System.Text.Json;
using PersonaLiveTranslator.Models;

namespace PersonaLiveTranslator.Services;

/// <summary>
/// Loads/saves <see cref="AppSettings"/> as local JSON. A single-user desktop-style
/// app, so this is a process-wide singleton rather than per-session storage.
/// </summary>
public class SettingsService
{
    private readonly string _path;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private AppSettings _current;

    public SettingsService(IConfiguration configuration)
    {
        // /data is the conventional mount point inside the container (see Dockerfile);
        // falls back to the working directory for local `dotnet run` outside Docker.
        var dataDir = configuration["SettingsDirectory"] ?? "/data";
        if (!Directory.Exists(dataDir))
        {
            try { Directory.CreateDirectory(dataDir); }
            catch { dataDir = AppContext.BaseDirectory; }
        }

        _path = Path.Combine(dataDir, "settings.json");
        _current = LoadFromDisk();
    }

    public AppSettings Current => _current;

    private AppSettings LoadFromDisk()
    {
        try
        {
            if (File.Exists(_path))
            {
                var json = File.ReadAllText(_path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // Corrupt or unreadable settings file: fall back to defaults rather than crash.
        }

        return new AppSettings();
    }

    public async Task SaveAsync(AppSettings settings)
    {
        await _lock.WaitAsync();
        try
        {
            _current = settings;
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_path, json);
        }
        finally
        {
            _lock.Release();
        }
    }
}
