// PersonaLiveTranslator capture pipeline — runs entirely in the browser because
// screen capture must happen on the machine actually playing the game (the
// Windows gaming PC opens this page in Chrome/Edge), not on the server that
// hosts the Blazor app. The browser's Screen Capture API lets the user pick
// *which* monitor/window to share, which is the web equivalent of the
// original WPF app's "virtual screen across all monitors" picker.
(function () {
    "use strict";

    const state = {
        stream: null,
        video: null,
        dotNetRef: null,
        loopHandle: null,
        settings: null,
        region: null, // {x,y,w,h} normalized 0-1 against video intrinsic size
        prevThumb: null,
        stableSinceMs: null,
        lastSentHash: null,
        thumbCanvas: null,
        thumbCtx: null,
        cropCanvas: null,
        cropCtx: null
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

    async function startShare() {
        try {
            const stream = await navigator.mediaDevices.getDisplayMedia({
                video: { frameRate: 10 },
                audio: false
            });
            state.stream = stream;
            const video = ensureVideo();
            video.srcObject = stream;
            await video.play();

            // Stop everything cleanly if the user ends sharing from the browser's
            // own "Stop sharing" bar instead of our Stop button.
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

    function meanAbsDiff(a, b) {
        if (!a || !b || a.length !== b.length) return 999;
        let sum = 0;
        for (let i = 0; i < a.length; i++) sum += Math.abs(a[i] - b[i]);
        return sum / a.length;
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

        // Fast 64x16 grayscale thumbnail for cheap frame-to-frame diffing.
        state.thumbCtx.drawImage(video, rect.x, rect.y, rect.w, rect.h, 0, 0, 64, 16);
        const thumb = grayscaleThumbHash(state.thumbCtx, 64, 16);
        const delta = meanAbsDiff(state.prevThumb, thumb);
        state.prevThumb = thumb;

        const threshold = state.settings.sensitivityThreshold;
        const now = performance.now();

        if (delta > threshold) {
            // Text is still animating (typewriter effect) or the scene just changed.
            state.stableSinceMs = now;
            return;
        }

        if (state.stableSinceMs === null) {
            state.stableSinceMs = now;
        }

        const stableFor = now - state.stableSinceMs;
        if (stableFor < state.settings.debounceMs) {
            return; // not stable long enough yet
        }

        const hash = thumb.join(",");
        if (hash === state.lastSentHash) {
            return; // identical to the last frame we already translated
        }
        state.lastSentHash = hash;

        // Stable + different: crop the full-resolution region and send it off.
        state.cropCanvas.width = rect.w;
        state.cropCanvas.height = rect.h;
        state.cropCtx.drawImage(video, rect.x, rect.y, rect.w, rect.h, 0, 0, rect.w, rect.h);
        const dataUrl = state.cropCanvas.toDataURL("image/jpeg", 0.85);
        const base64 = dataUrl.substring(dataUrl.indexOf(",") + 1);

        if (state.dotNetRef) {
            state.dotNetRef.invokeMethodAsync("OnFrameCaptured", base64);
        }
    }

    function startLoop(dotNetRef, region, settings) {
        state.dotNetRef = dotNetRef;
        state.region = region;
        state.settings = settings;
        state.prevThumb = null;
        state.stableSinceMs = null;
        state.lastSentHash = null;
        stopLoop();
        state.loopHandle = setInterval(tick, settings.pollIntervalMs || 200);
    }

    function stopLoop() {
        if (state.loopHandle) {
            clearInterval(state.loopHandle);
            state.loopHandle = null;
        }
    }

    window.personaCapture = {
        startShare,
        stopShare,
        isSharing,
        openRegionSelector,
        startLoop,
        stopLoop
    };
})();
