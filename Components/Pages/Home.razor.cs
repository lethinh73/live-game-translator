using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PersonaLiveTranslator.Models;
using PersonaLiveTranslator.Services;

namespace PersonaLiveTranslator.Components.Pages;

public partial class Home : IAsyncDisposable
{
    // The image-level frame diff (JS side) is only a coarse first filter —
    // screen-share re-encoding noise/compression shimmer can make a visually
    // unchanged dialogue box hash as "different", and Gemini's temperature
    // isn't 0, so the exact same crop can come back worded slightly
    // differently each time. Catch that here by comparing the *translated
    // text* against the most recent history entries and dropping near-
    // duplicates instead of stacking the same line over and over.
    private const int DuplicateCheckWindow = 3;
    private const double DuplicateWordOverlapThreshold = 0.7;

    private AppSettings Settings = new();
    private bool isRunning;
    private bool isTranslating;
    private bool isError;
    private string? statusMessage;
    private string currentTranslation = string.Empty;
    private readonly List<HistoryEntry> history = new();
    private readonly List<CameraOption> cameras = new();
    private DotNetObjectReference<Home>? selfRef;

    protected override void OnInitialized()
    {
        // Work on a copy so edits only persist when explicitly saved.
        var saved = SettingsService.Current;
        Settings = new AppSettings
        {
            ApiKey = saved.ApiKey,
            Model = saved.Model,
            DebounceMs = saved.DebounceMs,
            SensitivityThreshold = saved.SensitivityThreshold,
            CustomGlossary = saved.CustomGlossary,
            Region = saved.Region,
            PollIntervalMs = saved.PollIntervalMs,
            CaptureSource = saved.CaptureSource,
            CameraDeviceId = saved.CameraDeviceId
        };
    }

    private async Task PersistSettings()
    {
        await SettingsService.SaveAsync(Settings);
    }

    private async Task OnCaptureSourceChanged()
    {
        await PersistSettings();
        if (Settings.CaptureSource == "camera")
        {
            await RefreshCameraListAsync();
        }
    }

    private async Task RefreshCameraListAsync()
    {
        var found = await JS.InvokeAsync<List<CameraOption>>("personaCapture.listCameras");
        cameras.Clear();
        cameras.AddRange(found);
        StateHasChanged();
    }

    private async Task SelectRegion()
    {
        statusMessage = null;
        var sharing = await JS.InvokeAsync<bool>("personaCapture.isSharing");
        if (!sharing)
        {
            var result = await JS.InvokeAsync<ShareResult>("personaCapture.startCapture", Settings.CaptureSource, Settings.CameraDeviceId);
            if (!result.Ok)
            {
                isError = true;
                statusMessage = $"Không thể bắt đầu capture: {result.Error}";
                StateHasChanged();
                return;
            }
            if (Settings.CaptureSource == "camera")
            {
                await RefreshCameraListAsync();
            }
        }

        var region = await JS.InvokeAsync<CaptureRegion?>("personaCapture.openRegionSelector");
        if (region is not null)
        {
            Settings.Region = region;
            await PersistSettings();
            isError = false;
            statusMessage = "Đã chọn vùng chụp.";
        }
        else
        {
            statusMessage = "Đã hủy chọn vùng.";
        }

        StateHasChanged();
    }

    private async Task ToggleStartStop()
    {
        if (isRunning)
        {
            await JS.InvokeVoidAsync("personaCapture.stopLoop");
            isRunning = false;
            return;
        }

        if (Settings.Region is null)
        {
            isError = true;
            statusMessage = "Hãy chọn vùng hội thoại trước khi Start.";
            StateHasChanged();
            return;
        }

        if (string.IsNullOrWhiteSpace(Settings.ApiKey))
        {
            isError = true;
            statusMessage = "Hãy nhập Gemini API Key trước khi Start.";
            StateHasChanged();
            return;
        }

        var sharing = await JS.InvokeAsync<bool>("personaCapture.isSharing");
        if (!sharing)
        {
            var result = await JS.InvokeAsync<ShareResult>("personaCapture.startCapture", Settings.CaptureSource, Settings.CameraDeviceId);
            if (!result.Ok)
            {
                isError = true;
                statusMessage = $"Không thể bắt đầu capture: {result.Error}";
                StateHasChanged();
                return;
            }
        }

        selfRef ??= DotNetObjectReference.Create(this);

        var loopSettings = new
        {
            sensitivityThreshold = Settings.SensitivityThreshold,
            debounceMs = Settings.DebounceMs,
            pollIntervalMs = Settings.PollIntervalMs
        };

        await JS.InvokeVoidAsync("personaCapture.startLoop", selfRef, Settings.Region, loopSettings);
        isError = false;
        statusMessage = "Đang chạy — không cần hotkey, cứ chơi game.";
        isRunning = true;
    }

    [JSInvokable]
    public Task OnTranslationStart()
    {
        isTranslating = true;
        // Deliberately do NOT clear currentTranslation here: per user feedback,
        // flashing the reader blank on every capture (even ones that turn out
        // to be duplicates of what's already on screen) felt unstable. The
        // visible text only changes once OnTranslationDone confirms this is
        // genuinely new dialogue, via a single atomic swap.
        return InvokeAsync(StateHasChanged);
    }

    [JSInvokable]
    public Task OnTranslationChunk(string chunk)
    {
        // Intentionally not shown live anymore — see OnTranslationStart. Kept
        // as a no-op JS-invokable target because the server streams chunks as
        // they arrive from Gemini and the client still needs somewhere to
        // send them; the final text comes through OnTranslationDone instead.
        return Task.CompletedTask;
    }

    [JSInvokable]
    public async Task OnTranslationDone(string fullText)
    {
        var trimmed = fullText.Trim();
        if (!string.IsNullOrWhiteSpace(trimmed) && !IsDuplicateOfRecentHistory(trimmed))
        {
            history.Insert(0, new HistoryEntry { Text = trimmed });
            if (history.Count > 200)
            {
                history.RemoveAt(history.Count - 1);
            }
            // Only now does the reader's displayed text actually change —
            // one clean swap instead of streaming in a result that might get
            // thrown away a moment later as a duplicate.
            currentTranslation = trimmed;
        }
        isTranslating = false;
        isError = false;
        statusMessage = null;
        await InvokeAsync(StateHasChanged);
    }

    [JSInvokable]
    public async Task OnTranslationError(string message)
    {
        isTranslating = false;
        isError = true;
        statusMessage = $"Lỗi dịch: {message}";
        await InvokeAsync(StateHasChanged);
    }

    [JSInvokable]
    public async Task OnShareEnded()
    {
        isRunning = false;
        statusMessage = "Nguồn capture đã dừng.";
        await InvokeAsync(StateHasChanged);
    }

    public async ValueTask DisposeAsync()
    {
        if (selfRef is not null)
        {
            try { await JS.InvokeVoidAsync("personaCapture.stopLoop"); }
            catch { /* circuit may already be gone */ }
            selfRef.Dispose();
        }
    }

    private bool IsDuplicateOfRecentHistory(string text)
    {
        for (var i = 0; i < Math.Min(DuplicateCheckWindow, history.Count); i++)
        {
            if (TextSimilarity.WordOverlapRatio(text, history[i].Text) >= DuplicateWordOverlapThreshold)
            {
                return true;
            }
        }
        return false;
    }

    private sealed class ShareResult
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
    }

    private sealed class CameraOption
    {
        public string DeviceId { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
    }
}
