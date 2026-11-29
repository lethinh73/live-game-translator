namespace PersonaLiveTranslator.Models;

/// <summary>
/// Persistent user configuration, saved to /data/settings.json so it survives
/// container restarts when mounted as a volume.
/// </summary>
public class AppSettings
{
    public string ApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = "gemini-3.5-flash-lite";

    public int DebounceMs { get; set; } = 300;

    /// <summary>
    /// Sensitivity threshold (0-100) for the grayscale thumbnail frame-diff.
    /// Lower = more sensitive (triggers "animating" state on smaller changes).
    /// </summary>
    public double SensitivityThreshold { get; set; } = 6.0;

    public string CustomGlossary { get; set; } = string.Empty;

    /// <summary>
    /// Last selected capture region, normalized to the shared video track's
    /// intrinsic resolution (0-1 fractions), so it survives resolution changes.
    /// </summary>
    public CaptureRegion? Region { get; set; }

    public int PollIntervalMs { get; set; } = 200;
}

public class CaptureRegion
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}
