# PersonaLiveTranslator

Live-translates in-game dialogue from any video game into Vietnamese in ~1-2
seconds, with no hotkeys during gameplay.

**Platform note:** this was originally specced as a Windows WPF desktop app, but it
runs here on Debian/Linux. There is no WPF or Win32 screen-capture API on Linux, so
this is reimplemented as an **ASP.NET Core Blazor Server web app (.NET 10)**. You
open it in a browser and pick one of two capture sources:
- **Screen Share**, via the browser's own
  [Screen Capture API](https://developer.mozilla.org/en-US/docs/Web/API/Screen_Capture_API)
  — open it in a browser **on the machine that is actually playing the game**
  (Windows, macOS or Linux — anywhere Chrome/Edge runs) and pick exactly which
  monitor/window to share.
- **Camera**, via `getUserMedia` — point a phone or webcam's camera at *any*
  physical screen instead: a handheld console, a TV, another PC that can't
  screen-share into this browser, etc. This is the only option for consoles/
  handhelds, and works for literally any game on any device.

## Architecture

- **Server (C#):** ASP.NET Core Blazor Server, `net10.0`.
  - `Services/GeminiTranslationService.cs` — streams a cropped JPEG to the Gemini
    `streamGenerateContent` SSE endpoint, trying `thinkingConfig.thinkingBudget = 0`
    first for minimum latency and transparently retrying without it on a 400
    (some lite-tier models, confirmed with `gemini-3.5-flash-lite`, reject a zero
    thinking budget), relaying text chunks back to the UI as they arrive.
  - `Services/SettingsService.cs` — persists API key, model, debounce, sensitivity,
    glossary and capture region to `/data/settings.json` (survives container
    restarts when `/data` is a mounted volume).
- **Client (JS, `wwwroot/js/capture.js`):** capture must happen client-side in
  the browser on the device that can see the game, not on the server:
  - `getDisplayMedia` (Screen Share) or `getUserMedia` (Camera) to obtain the
    video stream — everything downstream (region selector, diffing, cropping)
    is source-agnostic once a stream exists.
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

### HTTPS is required

`navigator.mediaDevices` (and therefore `getDisplayMedia`) is only exposed by
browsers on a "secure context" — HTTPS or `localhost`. Opening this app over
plain `http://<lan-ip>:8080` loads fine, but `mediaDevices` will be `undefined`
and the "Select Dialogue Region" button fails with
`Cannot read properties of undefined (reading 'getDisplayMedia')`.

Generate a self-signed cert once (replace the SANs with your own host/IP):

```bash
mkdir -p certs
openssl req -x509 -newkey rsa:2048 -nodes -keyout certs/key.pem -out certs/cert.pem \
  -days 825 -subj "/CN=your-host" \
  -addext "subjectAltName=DNS:your-host,DNS:localhost,IP:your.lan.ip,IP:127.0.0.1"
CERT_PW=$(openssl rand -base64 24 | tr -d '=+/')
openssl pkcs12 -export -out certs/plt.pfx -inkey certs/key.pem -in certs/cert.pem -passout pass:"$CERT_PW"
rm certs/key.pem certs/cert.pem
echo "$CERT_PW" > certs/.certpw   # keep this, you need it below
```

```bash
docker build -t personalivetranslator .

CERT_PW=$(cat certs/.certpw)
docker run -d --name plt --restart unless-stopped \
  -p 8080:8080 -p 8443:8443 \
  -v plt-data:/data \
  -v "$(pwd)/certs/plt.pfx:/https/plt.pfx:ro" \
  -e ASPNETCORE_URLS="http://+:8080;https://+:8443" \
  -e ASPNETCORE_Kestrel__Certificates__Default__Path=/https/plt.pfx \
  -e ASPNETCORE_Kestrel__Certificates__Default__Password="$CERT_PW" \
  personalivetranslator
```

Then open `https://<host>:8443` **in a browser on the machine playing the
game** (screen sharing must originate from that machine's browser) and click
through the self-signed certificate warning once ("Advanced" → "Proceed").

### Local dev (still via Docker, no host SDK install)

```bash
docker run --rm -it -v "$(pwd)":/src -w /src -p 8080:8080 \
  mcr.microsoft.com/dotnet/sdk:10.0 dotnet run --urls http://+:8080
```
(No `getDisplayMedia` over plain HTTP here either — fine for UI/layout
iteration, but use the HTTPS Docker setup above to actually test capture.)

## Usage

1. Enter your Gemini API key.
2. Pick a capture source (**Screen Share** or **Camera**, e.g. a phone pointed at
   a console/TV).
3. Click **Select Dialogue Region**, grant the corresponding permission, then
   drag a box over the dialogue area.
4. Click **Start**. Keep playing — no hotkeys needed. Translations stream into
   the reader area as Gemini generates them, with prior lines kept in the
   history below.
5. Optionally expand **Custom Glossary / Character Context** to pin character
   names/pronouns/terminology specific to whatever game you're translating.

## Notes

- Models: `gemini-3.5-flash-lite` (default, fastest, ~1.3s end-to-end in
  testing) or `gemini-3.8-flash` (slower, ~3.6s, but keeps speaker-name
  formatting more consistently).
- The browser's "Stop sharing" control also stops the translate loop
  automatically.
- `/data/settings.json` holds your API key in plaintext locally — mount `/data`
  as a private volume, don't commit it.
- `certs/` (the self-signed key/cert/password) is gitignored — regenerate it
  per deployment, never commit it.
- **Known pitfall for anyone touching the Dockerfile:** don't split the build
  into `COPY csproj; dotnet restore; COPY .; dotnet publish --no-restore`. That
  classic caching trick silently drops `_framework/blazor.web.js` from the
  published output on this SDK (build still reports success, but the page's
  SignalR circuit never loads and every button becomes a dead click). Always
  `dotnet publish` with the full source already present.
