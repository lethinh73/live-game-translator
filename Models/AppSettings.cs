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
    /// Sensitivity threshold: percentage (0-100) of the 64x16 binarized
    /// thumbnail's pixels that must flip relative to the current stability
    /// anchor before a frame counts as a genuine scene/text change. Lower =
    /// more sensitive. Percent-of-flipped-pixels on a binarized (black/white)
    /// image is deliberately used instead of a raw grayscale difference
    /// average: it is far more resistant to screen-share video re-encoding
    /// noise, which otherwise made visually static dialogue boxes
    /// intermittently register as "changed" and get re-translated/duplicated.
    /// </summary>
    public double SensitivityThreshold { get; set; } = 10.0;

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
