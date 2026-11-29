// Live Translator capture pipeline — runs entirely in the browser because
// capture must happen on the machine/device that can actually see the game
// (a PC's screen via screen share, or a phone/webcam camera pointed at any
// screen — handheld console, TV, another PC, etc.), not on the server that
// hosts the Blazor app.
(function () {
    "use strict";

    const state = {
        stream: null,
        video: null,
        dotNetRef: null,
        loopHandle: null,
        settings: null,
        region: null, // {x,y,w,h} normalized 0-1 against video intrinsic size
        anchorThumb: null, // binarized 64x16 thumbnail of the last "scene" we anchored to
        stableSinceMs: null,
        anchorAlreadySent: false,
        thumbCanvas: null,
        thumbCtx: null,
        cropCanvas: null,
        cropCtx: null,
        // Translation request queue: distinct stable frames are pushed here and
        // drained one at a time over plain HTTP (never over the Blazor circuit —
        // see Program.cs's /api/translate for why). A frame that is still
        // identical to one already queued/in-flight is never enqueued (the
        // anchor check in tick() handles that), but a *new* frame is always
        // queued even if a previous translation hasn't finished yet, so a fast
        // typewriter sequence never silently drops a line of dialogue.
        queue: [],
        processing: false
    };

    function ensureVideo() {
        if (!state.video) {
            const v = document.createElement("video");
            v.autoplay = true;
            v.muted = true;
            v.style.display = "none";
            document.body.appendChild(v);
            state.video = v;
        }
        return state.video;
    }

    // mode: "screen" (getDisplayMedia — share a monitor/window, for games that
    // run in the same browser's OS) or "camera" (getUserMedia — point a
    // webcam/phone camera at any physical screen: handheld consoles, TVs, a
    // second PC that can't screen-share into this browser, etc.). Both paths
    // converge on the same state.stream/state.video, so everything downstream
    // (region selector, crop loop, diffing) is already source-agnostic.
    async function startCapture(mode, deviceId) {
        try {
            const stream = mode === "camera"
                ? await navigator.mediaDevices.getUserMedia({
                    video: deviceId
                        ? { deviceId: { exact: deviceId }, frameRate: 15 }
                        : { facingMode: { ideal: "environment" }, frameRate: 15 },
                    audio: false
                })
                : await navigator.mediaDevices.getDisplayMedia({
                    video: { frameRate: 10 },
                    audio: false
                });

            state.stream = stream;
            const video = ensureVideo();
            video.srcObject = stream;
            await video.play();

            // Stop everything cleanly if the source ends on its own — the
            // browser's "Stop sharing" bar for screen share, or the camera
            // device being unplugged/revoked for camera mode.
            stream.getVideoTracks()[0].addEventListener("ended", () => {
                stopLoop();
                state.stream = null;
                if (state.dotNetRef) {
                    state.dotNetRef.invokeMethodAsync("OnShareEnded");
                }
            });

            return { ok: true, width: video.videoWidth, height: video.videoHeight };
        } catch (err) {
            return { ok: false, error: err && err.message ? err.message : String(err) };
        }
    }

    function stopShare() {
        stopLoop();
        if (state.stream) {
            state.stream.getTracks().forEach(t => t.stop());
            state.stream = null;
        }
    }

    function isSharing() {
        return !!state.stream;
    }

    // Lists camera-type input devices so the UI can offer a picker when a
    // machine has more than one (e.g. a phone's front + back camera, or a
    // laptop with both a built-in webcam and a USB capture card). Device
    // labels are only populated after a getUserMedia permission prompt has
    // been granted at least once in this session; before that they come back
    // as generic "camera 1/2" placeholders, which is a browser privacy limit,
    // not a bug here.
    async function listCameras() {
        try {
            const devices = await navigator.mediaDevices.enumerateDevices();
            return devices
                .filter(d => d.kind === "videoinput")
                .map((d, i) => ({ deviceId: d.deviceId, label: d.label || `Camera ${i + 1}` }));
        } catch {
            return [];
        }
    }

    // ---- Region selector overlay --------------------------------------------

    function openRegionSelector() {
        return new Promise((resolve) => {
            if (!state.stream || !state.video) {
                resolve(null);
                return;
            }

            const video = state.video;
            const vw = video.videoWidth, vh = video.videoHeight;

            const overlay = document.createElement("div");
            overlay.style.cssText = "position:fixed;inset:0;z-index:99999;background:rgba(0,0,0,0.6);cursor:crosshair;";

            const preview = document.createElement("video");
            preview.autoplay = true;
            preview.muted = true;
            preview.srcObject = state.stream;
            preview.style.cssText = "position:absolute;inset:0;width:100%;height:100%;object-fit:contain;pointer-events:none;";

            const canvas = document.createElement("canvas");
            canvas.style.cssText = "position:absolute;inset:0;width:100%;height:100%;";

            const hint = document.createElement("div");
            hint.textContent = "Kéo chuột để chọn vùng hội thoại — nhấn Esc để hủy";
            hint.style.cssText = "position:absolute;top:16px;left:50%;transform:translateX(-50%);color:#fff;font:14px sans-serif;background:rgba(0,0,0,0.5);padding:6px 14px;border-radius:6px;";

            overlay.appendChild(preview);
            overlay.appendChild(canvas);
            overlay.appendChild(hint);
            document.body.appendChild(overlay);

            function sizeCanvas() {
                canvas.width = overlay.clientWidth;
                canvas.height = overlay.clientHeight;
            }
            sizeCanvas();
            window.addEventListener("resize", sizeCanvas);

            const ctx = canvas.getContext("2d");
            let dragStart = null, dragCurrent = null;

            function draw() {
                ctx.clearRect(0, 0, canvas.width, canvas.height);
                if (dragStart && dragCurrent) {
                    const x = Math.min(dragStart.x, dragCurrent.x);
                    const y = Math.min(dragStart.y, dragCurrent.y);
                    const w = Math.abs(dragCurrent.x - dragStart.x);
                    const h = Math.abs(dragCurrent.y - dragStart.y);
                    ctx.strokeStyle = "#22d3ee";
                    ctx.lineWidth = 2;
                    ctx.strokeRect(x, y, w, h);
                    ctx.fillStyle = "rgba(34,211,238,0.15)";
                    ctx.fillRect(x, y, w, h);
                }
            }

            function cleanup() {
                window.removeEventListener("resize", sizeCanvas);
                overlay.remove();
            }

            // object-fit: contain means the video is letterboxed inside the overlay;
            // compute that letterbox rect so we can map overlay coords -> video pixel coords.
            function getVideoRectInOverlay() {
                const ow = overlay.clientWidth, oh = overlay.clientHeight;
                const videoAspect = vw / vh, overlayAspect = ow / oh;
                let rw, rh, rx, ry;
                if (videoAspect > overlayAspect) {
                    rw = ow; rh = ow / videoAspect; rx = 0; ry = (oh - rh) / 2;
                } else {
                    rh = oh; rw = oh * videoAspect; ry = 0; rx = (ow - rw) / 2;
                }
                return { rx, ry, rw, rh };
            }

            function overlayToNormalized(x, y) {
                const r = getVideoRectInOverlay();
                const nx = (x - r.rx) / r.rw;
                const ny = (y - r.ry) / r.rh;
                return { nx: Math.min(Math.max(nx, 0), 1), ny: Math.min(Math.max(ny, 0), 1) };
            }

            function onDown(e) {
                dragStart = { x: e.clientX - overlay.getBoundingClientRect().left, y: e.clientY - overlay.getBoundingClientRect().top };
                dragCurrent = dragStart;
                draw();
            }
            function onMove(e) {
                if (!dragStart) return;
                dragCurrent = { x: e.clientX - overlay.getBoundingClientRect().left, y: e.clientY - overlay.getBoundingClientRect().top };
                draw();
            }
            function onUp() {
                if (!dragStart || !dragCurrent) { finish(null); return; }
                const a = overlayToNormalized(dragStart.x, dragStart.y);
                const b = overlayToNormalized(dragCurrent.x, dragCurrent.y);
                const x = Math.min(a.nx, b.nx), y = Math.min(a.ny, b.ny);
                const w = Math.abs(b.nx - a.nx), h = Math.abs(b.ny - a.ny);
                if (w < 0.01 || h < 0.01) { finish(null); return; }
                finish({ x, y, width: w, height: h });
            }
            function onKey(e) {
                if (e.key === "Escape") { finish(null); }
            }

            function finish(result) {
                overlay.removeEventListener("mousedown", onDown);
                overlay.removeEventListener("mousemove", onMove);
                overlay.removeEventListener("mouseup", onUp);
                document.removeEventListener("keydown", onKey);
                cleanup();
                resolve(result);
            }

            overlay.addEventListener("mousedown", onDown);
            overlay.addEventListener("mousemove", onMove);
            overlay.addEventListener("mouseup", onUp);
            document.addEventListener("keydown", onKey);
        });
    }

    // ---- Capture / diff / debounce loop --------------------------------------

    function grayscaleThumbHash(ctx, w, h) {
        const data = ctx.getImageData(0, 0, w, h).data;
        // Return the raw luma array for diffing (cheaper than hashing every frame).
        const out = new Uint8ClampedArray(w * h);
        for (let i = 0, p = 0; i < data.length; i += 4, p++) {
            out[p] = (data[i] * 0.299 + data[i + 1] * 0.587 + data[i + 2] * 0.114) | 0;
        }
        return out;
    }

    // Binarize the grayscale thumbnail against its own mean brightness. Game
    // dialogue boxes are near-universally high-contrast (light text on a dark
    // box or vice versa), so thresholding to black/white collapses away most
    // of the per-pixel noise introduced by screen-share video re-encoding —
    // noise that otherwise made a visually static frame compare as "changed"
    // often enough to cause duplicate translations.
    function binarize(thumb) {
        let sum = 0;
        for (let i = 0; i < thumb.length; i++) sum += thumb[i];
        const mean = sum / thumb.length;
        const out = new Uint8Array(thumb.length);
        for (let i = 0; i < thumb.length; i++) out[i] = thumb[i] > mean ? 1 : 0;
        return out;
    }

    // Percentage of pixels that flipped between two binarized thumbnails.
    // More robust than averaging raw luma differences: a handful of noisy
    // pixels barely move this number, while genuine new/changed text (which
    // flips a sizeable contiguous block of pixels) moves it a lot.
    function percentPixelsChanged(a, b) {
        if (!a || !b || a.length !== b.length) return 100;
        let diff = 0;
        for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) diff++;
        return (diff / a.length) * 100;
    }

    function cropRectPx() {
        const video = state.video;
        const r = state.region;
        return {
            x: Math.round(r.x * video.videoWidth),
            y: Math.round(r.y * video.videoHeight),
            w: Math.round(r.width * video.videoWidth),
            h: Math.round(r.height * video.videoHeight)
        };
    }

    // ---- Translation request queue (plain HTTP, never the Blazor circuit) ---

    function enqueueFrame(blob) {
        state.queue.push(blob);
        // Cap the backlog: if the server falls badly behind, keep only the
        // most recent frames rather than translating an ever-growing backlog
        // of stale dialogue out of order.
        if (state.queue.length > 5) {
            state.queue.shift();
        }
        processQueueIfIdle();
    }

    async function processQueueIfIdle() {
        if (state.processing) {
            return;
        }
        const blob = state.queue.shift();
        if (!blob) {
            return;
        }
        state.processing = true;
        try {
            await sendFrameForTranslation(blob);
        } finally {
            state.processing = false;
            processQueueIfIdle();
        }
    }

    async function sendFrameForTranslation(blob) {
        const ref = state.dotNetRef;
        if (ref) {
            await ref.invokeMethodAsync("OnTranslationStart");
        }

        try {
            const res = await fetch("/api/translate", {
                method: "POST",
                headers: { "Content-Type": "image/jpeg" },
                body: blob
            });

            if (!res.ok || !res.body) {
                const text = await res.text().catch(() => "");
                if (ref) {
                    await ref.invokeMethodAsync("OnTranslationError", text || ("HTTP " + res.status));
                }
                return;
            }

            const reader = res.body.getReader();
            const decoder = new TextDecoder();
            let buffer = "";

            while (true) {
                const { done, value } = await reader.read();
                if (done) break;
                buffer += decoder.decode(value, { stream: true });

                let sepIndex;
                while ((sepIndex = buffer.indexOf("\n\n")) >= 0) {
                    const rawEvent = buffer.slice(0, sepIndex);
                    buffer = buffer.slice(sepIndex + 2);

                    let eventType = "message";
                    let dataLine = null;
                    for (const line of rawEvent.split("\n")) {
                        if (line.startsWith("event:")) {
                            eventType = line.slice(6).trim();
                        } else if (line.startsWith("data:")) {
                            dataLine = line.slice(5).trim();
                        }
                    }
                    if (dataLine === null) continue;

                    let payload;
                    try { payload = JSON.parse(dataLine); } catch { payload = dataLine; }

                    if (!ref) continue;
                    if (eventType === "done") {
                        await ref.invokeMethodAsync("OnTranslationDone", payload);
                    } else if (eventType === "error") {
                        await ref.invokeMethodAsync("OnTranslationError", payload);
                    } else {
                        await ref.invokeMethodAsync("OnTranslationChunk", payload);
                    }
                }
            }
        } catch (err) {
            if (ref) {
                await ref.invokeMethodAsync("OnTranslationError", err && err.message ? err.message : String(err));
            }
        }
    }

    function tick() {
        const video = state.video;
        if (!video || video.readyState < 2 || !state.region) return;

        const rect = cropRectPx();
        if (rect.w < 2 || rect.h < 2) return;

        if (!state.thumbCanvas) {
            state.thumbCanvas = document.createElement("canvas");
            state.thumbCanvas.width = 64;
            state.thumbCanvas.height = 16;
            state.thumbCtx = state.thumbCanvas.getContext("2d", { willReadFrequently: true });
        }
        if (!state.cropCanvas) {
            state.cropCanvas = document.createElement("canvas");
            state.cropCtx = state.cropCanvas.getContext("2d");
        }

        // Fast 64x16 grayscale -> binarized thumbnail for cheap, noise-resistant diffing.
        state.thumbCtx.drawImage(video, rect.x, rect.y, rect.w, rect.h, 0, 0, 64, 16);
        const thumb = binarize(grayscaleThumbHash(state.thumbCtx, 64, 16));

        const threshold = state.settings.sensitivityThreshold; // % of pixels that must flip to count as "changed"
        const now = performance.now();

        if (!state.anchorThumb) {
            // First frame ever: adopt it as the anchor and start the stability clock.
            state.anchorThumb = thumb;
            state.stableSinceMs = now;
            return;
        }

        const percentChanged = percentPixelsChanged(state.anchorThumb, thumb);

        if (percentChanged > threshold) {
            // Diverged from the anchor: either the typewriter is still animating
            // or the scene changed outright. Re-anchor to *this* frame and reset
            // the stability clock — comparing against a fixed anchor (instead of
            // the previous tick, as before) means slow incremental drift from
            // the typewriter effect can't accidentally look "stable" partway
            // through, and isolated single-frame video noise can't either.
            state.anchorThumb = thumb;
            state.stableSinceMs = now;
            return;
        }

        const stableFor = now - state.stableSinceMs;
        if (stableFor < state.settings.debounceMs) {
            return; // not stable long enough yet
        }

        if (state.anchorAlreadySent) {
            return; // this exact stable scene was already queued for translation
        }
        state.anchorAlreadySent = true;

        // Stable + not yet sent for this anchor: crop the full-resolution region
        // and queue it for translation. Using a Blob (binary) instead of a
        // base64 data URL roughly cuts payload size by a third, and this now
        // travels over plain HTTP, never the Blazor circuit (see Program.cs's
        // /api/translate — the circuit has a small default message-size limit
        // that a full-res JPEG easily blows past).
        state.cropCanvas.width = rect.w;
        state.cropCanvas.height = rect.h;
        state.cropCtx.drawImage(video, rect.x, rect.y, rect.w, rect.h, 0, 0, rect.w, rect.h);
        state.cropCanvas.toBlob((blob) => {
            if (blob) {
                enqueueFrame(blob);
            }
        }, "image/jpeg", 0.85);
    }

    function startLoop(dotNetRef, region, settings) {
        state.dotNetRef = dotNetRef;
        state.region = region;
        state.settings = settings;
        state.anchorThumb = null;
        state.stableSinceMs = null;
        state.anchorAlreadySent = false;
        state.queue = [];
        state.processing = false;
        stopLoop();
        state.loopHandle = setInterval(tick, settings.pollIntervalMs || 200);
    }

    function stopLoop() {
        if (state.loopHandle) {
            clearInterval(state.loopHandle);
            state.loopHandle = null;
        }
        state.queue = [];
    }

    window.personaCapture = {
        startCapture,
        stopShare,
        isSharing,
        listCameras,
        openRegionSelector,
        startLoop,
        stopLoop
    };
})();
