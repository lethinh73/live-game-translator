# PersonaLiveTranslator

Live-translates JRPG dialogue (e.g. Persona) from your game screen into Vietnamese
in ~1-2 seconds, with no hotkeys during gameplay.

**Platform note:** this was originally specced as a Windows WPF desktop app, but it
runs here on Debian/Linux. There is no WPF or Win32 screen-capture API on Linux, so
this is reimplemented as an **ASP.NET Core Blazor Server web app (.NET 10)**. You
open it in a browser **on the machine that is actually playing the game** (Windows,
macOS or Linux — anywhere Chrome/Edge runs), and the browser's own
[Screen Capture API](https://developer.mozilla.org/en-US/docs/Web/API/Screen_Capture_API)
lets you pick exactly which monitor/window to share — the web equivalent of the
original app's multi-monitor region selector.

## Architecture

- **Server (C#):** ASP.NET Core Blazor Server, `net10.0`.
  - `Services/GeminiTranslationService.cs` — streams a cropped JPEG to the Gemini
    `streamGenerateContent` SSE endpoint with `thinkingConfig.thinkingBudget = 0`
    and `temperature = 0.2` for minimum latency, relaying text chunks back to the
    UI as they arrive.
  - `Services/SettingsService.cs` — persists API key, model, debounce, sensitivity,
    glossary and capture region to `/data/settings.json` (survives container
    restarts when `/data` is a mounted volume).
- **Client (JS, `wwwroot/js/capture.js`):** screen capture must happen in the
  browser on the gaming PC, not on the server, so this runs entirely client-side:
  - `getDisplayMedia` to share a monitor/window.
  - A full-screen overlay + canvas for dragging a selection rectangle over the
    live shared feed (Esc to cancel), normalized to the video's intrinsic
    resolution so it's resolution/DPI independent.
  - A ~200ms polling loop that downsamples the selected region to a 64×16
    grayscale thumbnail and diffs it frame-to-frame to detect the JRPG
    "typewriter" text animation, debounces until the frame is stable for the
    configured duration, then sends a full-resolution JPEG crop to the server via
    Blazor JS interop.
- **UI:** single dark-mode (`#18181B`) page — Start/Stop toggle, region selector,
  API key, model picker, debounce/sensitivity inputs, collapsible glossary box,
  large current-translation reader, and scrollable history.

## Running

Everything builds and runs inside Docker — no .NET SDK needs to be installed on
the host.

```bash
docker build -t personalivetranslator .
docker run -d --name plt -p 8080:8080 -v plt-data:/data personalivetranslator
```

Then open `http://<host>:8080` **in a browser on the machine playing the game**
(screen sharing must originate from that machine's browser).

### Local dev (still via Docker, no host SDK install)

```bash
docker run --rm -it -v "$(pwd)":/src -w /src -p 8080:8080 \
  mcr.microsoft.com/dotnet/sdk:10.0 dotnet run --urls http://+:8080
```

## Usage

1. Enter your Gemini API key.
2. Click **Select Dialogue Region**, grant screen-share permission, choose the
   monitor/window showing the game, then drag a box over the dialogue area.
3. Click **Start**. Keep playing — no hotkeys needed. Translations stream into
   the reader area as Gemini generates them, with prior lines kept in the
   history below.
4. Optionally expand **Custom Glossary / Character Context** to pin character
   names/pronouns for consistent translation.

## Notes

- Models: `gemini-3.5-flash-lite` (default, fastest) or `gemini-3.8-flash`.
- The browser's "Stop sharing" control also stops the translate loop
  automatically.
- `/data/settings.json` holds your API key in plaintext locally — mount `/data`
  as a private volume, don't commit it.
