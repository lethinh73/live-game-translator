namespace PersonaLiveTranslator.Models;

public class HistoryEntry
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Text { get; set; } = string.Empty;
}
