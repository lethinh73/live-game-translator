# LiveGameTranslator

A live in-game dialogue translator. It watches one small region of a video
feed — a screen share, or a camera pointed at any physical screen — waits for
the text in that region to stop changing (so it doesn't fire mid-"typewriter"
animation), crops just that region, sends it to Gemini, and streams the
Vietnamese translation back into a reader UI within ~1-2 seconds. No hotkeys,
no manual screenshots — you just keep playing.

It works with **any game**, because it never reads game memory or needs a
per-title integration: it's purely "watch this rectangle of pixels, translate
whatever text shows up in it." The glossary box lets you pin character
names/pronouns/terminology per game, but that's optional.

This doc is written for someone who has never touched this repo before.
Read top to bottom once and you'll have the whole picture.

---

## 1. What problem this solves, and why it's built this way

The original idea was a Windows WPF desktop app that hooks into the OS-level
screen capture API, runs on the gaming PC, and overlays a translation. That
needs native Win32 APIs and doesn't run on this host (a Raspberry Pi running
Debian/Linux) or in a container.

The fix: move all the "see the game" work into the **browser**, since every
modern browser already exposes capture APIs
(`getDisplayMedia`/`getUserMedia`) that work cross-platform. The server side
(this repo) just needs to be a web app serving UI and doing the actual
translation API call. So:

- **The browser tab is the "desktop app."** You open it on whatever device
  can see the game (the gaming PC itself for screen share, or literally any
  phone for camera mode), and all capture/cropping/motion-detection logic
  runs client-side in JavaScript.
- **The server (this .NET app) is stateless with respect to capture.** It
  never touches a video stream. It only receives a single cropped JPEG per
  translation request and calls Gemini.

If you're wondering "why isn't this a React/Node app since Astryx (the design
system used for styling) is React" — see §5. Short answer: the *server* is
ASP.NET Core Blazor because that's the team's stack; Astryx's CSS is
framework-agnostic and reused without its React components.

## 2. The full data flow, step by step

1. **Page load** (`Components/Pages/Home.razor` + `.razor.cs`): loads saved
   settings (API key, model, sensitivity, region, capture source) from the
   server via `SettingsService`, renders the UI.
2. **Pick a capture source**: Screen Share or Camera (dropdown in the top
   bar). This choice plus an optional camera device id gets persisted.
3. **"Select Dialogue Region"** (`wwwroot/js/capture.js`,
   `startCapture(mode, deviceId)`):
   - Screen mode: `navigator.mediaDevices.getDisplayMedia(...)` — browser's
     native picker for monitor/window/tab.
   - Camera mode: `navigator.mediaDevices.getUserMedia(...)` — defaults to
     `facingMode: "environment"` (a phone's rear camera).
   - Either way you get a `MediaStream`, attached to a hidden `<video>`
     element. A full-screen overlay then shows that live video with a
     draggable selection box; the chosen rectangle is normalized to 0-1
     fractions of the video's *intrinsic* resolution (so it survives
     resolution changes) and sent back to C# via JS interop, then persisted.
4. **Click "Start"** (`ToggleStartStop` in `Home.razor.cs`): calls
   `personaCapture.startLoop(dotNetRef, region, settings)`, which starts a
   `setInterval` tick (default every 200ms, `PollIntervalMs`).
5. **Each tick** (`tick()` in `capture.js`):
   - Crops the selected region out of the current video frame, downsamples
     it to a tiny 64×16 grayscale thumbnail, and **binarizes** it (each pixel
     becomes black/white relative to the thumbnail's own mean brightness).
     This binarization is the key trick that makes the diff robust to video
     re-encoding noise — see §4.
   - Compares that thumbnail to an "anchor" thumbnail (the last point the
     scene was considered stable) via percentage-of-flipped-pixels. If it's
     over the sensitivity threshold, the scene is still changing (text is
     mid-animation, or the scene genuinely changed) — re-anchor and reset a
     stability timer.
   - Once the thumbnail has stayed within threshold of the anchor for
     `DebounceMs` milliseconds, the scene is "stable": crop the
     *full-resolution* region, JPEG-encode it, and queue it for translation
     (but only once per stable anchor — `anchorAlreadySent` guards against
     re-queuing the same unchanged frame every tick).
6. **Translation request** (`enqueueFrame` → `sendFrameForTranslation` in
   `capture.js`): POSTs the JPEG blob to `/api/translate` as plain binary —
   **not** over the Blazor SignalR circuit. See §4 for why that distinction
   matters.
7. **Server side** (`Program.cs`'s `/api/translate` endpoint →
   `Services/GeminiTranslationService.cs`): builds a system prompt (generic
   "translate any game's dialogue" instructions + the user's custom glossary
   if set), calls Gemini's `streamGenerateContent` SSE endpoint, and re-emits
   each text chunk back to the browser as its own SSE event over the HTTP
   response (so the *server→Gemini* call and the *browser→server* call are
   both streaming, chained end to end).
8. **Browser receives the stream** (`sendFrameForTranslation`'s manual SSE
   parser — plain `fetch` + `ReadableStream`, not `EventSource`, because this
   is a POST): on `done`, calls back into Blazor via
   `OnTranslationDone(fullText)`.
9. **`Home.razor.cs`'s `OnTranslationDone`**: runs the result through a
   **duplicate check** against the last 3 history entries (word-overlap
   ratio ≥ 70%, see `Services/TextSimilarity.cs`) before accepting it as a
   genuinely new line — this catches cases where the image-level diff in
   step 5 still fired (screen-share compression noise) but Gemini's
   non-zero temperature produced near-identical wording for text that's
   actually unchanged on screen. If it passes, it's prepended to history and
   becomes the big "current translation" text; if not, it's silently
   dropped.

## 3. Project layout

```
Program.cs                          Minimal API startup + the /api/translate SSE endpoint
LiveGameTranslator.csproj           Project file (also defines the C# namespace/assembly name)
Dockerfile                          Multi-stage build; see §4 for a sharp edge here

Components/
  App.razor                        <html> shell: wires up Astryx CSS (fonts/reset/theme) + our own css/plt.css
  Routes.razor, _Imports.razor     Blazor routing/global usings boilerplate
  Layout/MainLayout.razor(.css)    Just a <main> wrapper — no sidebar/nav, this is a single-page app
  Layout/ReconnectModal.razor(.css/.js)   Default Blazor Server "reconnecting..." UI
  Pages/Home.razor                 THE page: markup only (topbar controls, reader, history)
  Pages/Home.razor.cs              Code-behind: all the state/event-handler logic for Home.razor
  Pages/Error.razor, NotFound.razor   Default error pages

Models/
  AppSettings.cs                   Everything persisted to settings.json (API key, model, region, capture source...)
  HistoryEntry.cs                  One translated line + timestamp

Services/
  GeminiTranslationService.cs      Builds the prompt, calls Gemini, streams the response
  SettingsService.cs               Loads/saves AppSettings as JSON on a mounted volume
  TextSimilarity.cs                Word-overlap duplicate detector (used by Home.razor.cs)

wwwroot/
  js/capture.js                   ALL client-side capture/diff/debounce/upload logic (see §2) — no build step, plain JS
  css/plt.css                     Our own styles, written entirely in Astryx design tokens (var(--color-*) etc.)
  lib/astryx/                     Vendored (unmodified) Astryx CSS/fonts — see NOTICE.md in that folder for what/why
```

## 4. Non-obvious decisions and gotchas (read this before changing things)

- **`/api/translate` is a plain Minimal API endpoint, not a Blazor method
  call.** The Blazor Server SignalR circuit has a small default message-size
  limit; a full-resolution JPEG blows past it instantly and silently kills
  the circuit (symptom: the browser auto-reconnects a brand-new circuit
  roughly every poll interval, forever). JS talks to this endpoint with a
  plain `fetch`, never `JS.InvokeAsync` for the image itself — only small
  JSON (settings, regions, translated *text*) goes over the circuit.
- **Dockerfile: never split `COPY csproj → dotnet restore → COPY . → dotnet
  publish --no-restore`.** That classic caching optimization silently drops
  the Blazor static web assets pipeline on this SDK version — the published
  `wwwroot` is missing `_framework/blazor.web.js`, the build still reports
  success, and every button becomes a dead click because the SignalR script
  never loads. Keep it as a single `dotnet publish` with full source present.
- **`DataProtection` keys are persisted to `/data/keys`** (same volume as
  settings.json). Without this, every container redeploy generates a new key
  ring, so any antiforgery cookie a browser tab already holds fails to
  decrypt on the next request — every Blazor circuit then crashes
  immediately and the page gets stuck in an infinite reconnect loop until
  the stale cookie is manually cleared. If you ever see that symptom after a
  redeploy, this is almost certainly why — check the volume mount first.
- **HTTPS is mandatory, even on a LAN.** `navigator.mediaDevices` (and so
  both `getDisplayMedia` and `getUserMedia`) is only exposed in a browser
  "secure context" (HTTPS or `localhost`). Plain `http://<lan-ip>:8080`
  loads the page fine but capture fails with `Cannot read properties of
  undefined (reading 'getDisplayMedia')` — see §6 for the self-signed cert
  setup this repo expects.
- **Binarized-thumbnail diffing, not raw pixel/hash diffing.** Game dialogue
  is near-universally high-contrast (light text on a dark box or vice
  versa). Thresholding a 64×16 grayscale crop to pure black/white against
  its own mean brightness collapses away most video-codec noise, so a
  visually static dialogue box doesn't intermittently register as
  "changed." Comparing against a fixed *anchor* frame (not just the
  previous tick) also means slow typewriter-effect drift can't accidentally
  look stable partway through a sentence.
- **Gemini `thinkingBudget: 0` retry dance** in
  `GeminiTranslationService.cs`: requested first for minimum latency (works
  on `gemini-3.8-flash`), but some lite-tier models (confirmed with
  `gemini-3.5-flash-lite`) reject a zero thinking budget with 400
  `INVALID_ARGUMENT` because they enforce a non-zero minimum — on exactly
  that failure, the request is transparently retried once without
  `thinkingConfig` at all.
- **Capture source is already abstracted away from almost everything.**
  `capture.js`'s region selector, diff loop, and crop/upload logic only ever
  touch `state.stream`/`state.video` — they don't know or care whether that
  stream came from `getDisplayMedia` or `getUserMedia`. If you add a third
  capture source later (e.g. an uploaded video file, or a network IP
  camera), you only need to populate `state.stream` correctly; nothing
  downstream needs to change.

## 5. Styling: Astryx design tokens (not a component library here)

[Astryx](https://github.com/meta/astryx) is Meta's open-source design
system — but it's a **React component library** ("no raw `<div>`s", ~174
components). This app has no React. What's actually used here is just the
framework-agnostic part: vendored, unmodified CSS from
`@astryxdesign/core` (`reset.css`) and the `theme-gothic` package
(`theme.css` + `fonts.css` + font files), all under `wwwroot/lib/astryx/`.
See `wwwroot/lib/astryx/NOTICE.md` for exactly what's vendored and why.

`wwwroot/css/plt.css` (our own styles) is written entirely against Astryx's
CSS custom properties (`var(--color-background-surface)`,
`var(--radius-container)`, `var(--font-family-heading)`, etc.) rather than
hardcoded hex colors. Every bundled Astryx theme exposes the *same* token
names with different values, so switching the whole app's look is just:

1. `npm install @astryxdesign/theme-<slug>` (in a throwaway Docker/node
   environment — no need to touch this host's global npm state).
2. Copy that package's `theme.css`/`fonts.css`/`fonts/*` over the files in
   `wwwroot/lib/astryx/`.
3. Change `data-astryx-theme="..."` in `Components/App.razor` to match.

`plt.css` itself needs zero changes for a theme swap — that's the entire
point of using tokens instead of hardcoded values.

## 6. Running it

Everything builds and runs inside Docker — no .NET SDK needs to be installed
on the host.

### One-time: generate a self-signed HTTPS cert

Required because of the secure-context requirement in §4. Replace the SANs
with your own host/IP:

```bash
mkdir -p certs
openssl req -x509 -newkey rsa:2048 -nodes -keyout certs/key.pem -out certs/cert.pem \
  -days 825 -subj "/CN=your-host" \
  -addext "subjectAltName=DNS:your-host,DNS:localhost,IP:your.lan.ip,IP:127.0.0.1"
CERT_PW=$(openssl rand -base64 24 | tr -d '=+/')
openssl pkcs12 -export -out certs/plt.pfx -inkey certs/key.pem -in certs/cert.pem -passout pass:"$CERT_PW"
rm certs/key.pem certs/cert.pem
echo "$CERT_PW" > certs/.certpw   # keep this, referenced below
```

`certs/` is gitignored — regenerate it per deployment, never commit it.

### Build and run

```bash
docker build -t livegametranslator .

CERT_PW=$(cat certs/.certpw)
docker run -d --name livegametranslator --restart unless-stopped \
  -p 8080:8080 -p 8443:8443 \
  -v lgt-data:/data \
  -v "$(pwd)/certs/plt.pfx:/https/plt.pfx:ro" \
  -e ASPNETCORE_URLS="http://+:8080;https://+:8443" \
  -e ASPNETCORE_Kestrel__Certificates__Default__Path=/https/plt.pfx \
  -e ASPNETCORE_Kestrel__Certificates__Default__Password="$CERT_PW" \
  livegametranslator
```

Open `https://<host>:8443` and click through the self-signed certificate
warning once ("Advanced" → "Proceed"). For screen-share capture, open it in
a browser **on the machine that's actually playing the game**; for camera
capture, open it on whatever phone/device has the camera (e.g. scan a QR
code to the HTTPS URL).

### Local dev loop (still via Docker, no host SDK install)

```bash
docker run --rm -it -v "$(pwd)":/src -w /src -p 8080:8080 \
  mcr.microsoft.com/dotnet/sdk:10.0 dotnet run --urls http://+:8080
```

Fine for UI/layout iteration, but capture APIs are unavailable over plain
HTTP (see §4) — use the HTTPS Docker setup above to actually test capture.

## 7. Using the app

1. Enter your Gemini API key (get one from Google AI Studio).
2. Pick a capture source — **Screen Share** or **Camera**.
3. Click **Select Dialogue Region**, grant the corresponding browser
   permission, then drag a box over the dialogue area in the preview.
4. Click **Start**. Keep playing — no hotkeys needed. Translations stream
   into the reader area as Gemini generates them, with prior lines kept in
   the scrollable history below.
5. Optionally expand **Custom Glossary / Character Context** to pin
   character names/pronouns/terminology specific to whatever game you're
   translating — this gets appended to the system prompt verbatim and
   overrides the model's defaults where relevant.

## 8. Configuration reference (`Models/AppSettings.cs`)

Persisted to `/data/settings.json` on the mounted volume (not the git repo).

| Field | Meaning |
|---|---|
| `ApiKey` | Gemini API key, stored in plaintext locally — don't commit `/data`, mount it as a private volume |
| `Model` | `gemini-3.5-flash-lite` (default, fastest, ~1.3s end-to-end) or `gemini-3.8-flash` (slower, ~3.6s, more consistent speaker-name formatting) |
| `DebounceMs` | How long a frame must stay stable before it's sent for translation |
| `SensitivityThreshold` | % of the 64×16 binarized thumbnail's pixels that must flip to count as "changed"; lower = more sensitive |
| `CustomGlossary` | Free text appended to the Gemini system prompt |
| `Region` | Last selected capture rectangle, normalized 0-1 against the video's intrinsic resolution |
| `PollIntervalMs` | Capture-loop tick interval (default 200ms) |
| `CaptureSource` | `"screen"` or `"camera"` |
| `CameraDeviceId` | Optional specific camera device id (empty = browser default, which prefers the rear/environment camera) |

## 9. Known limitations / ideas for later

- Single-user, single API key, single settings file — there's no concept of
  multiple users/sessions; this is meant to be self-hosted for one person.
- No persistent translation history across restarts (history is in-memory
  per circuit).
- Only translates *to* Vietnamese; the target language is hardcoded in the
  Gemini system prompt (`Services/GeminiTranslationService.cs`) if you want
  to add a language picker.
- Duplicate detection (§2 step 9) is a simple word-overlap heuristic — fine
  in practice, but not a proper diff/edit-distance algorithm.
