(function () {
    'use strict';

    if (window.__JellyfinClipperInitialized) {
        return;
    }
    window.__JellyfinClipperInitialized = true;

    const SCISSORS_SVG =
        '<svg width="22" height="22" viewBox="0 0 24 24" aria-hidden="true">' +
        '<circle cx="6" cy="6" r="3"></circle>' +
        '<circle cx="6" cy="18" r="3"></circle>' +
        '<line x1="20" y1="4" x2="8.12" y2="15.88"></line>' +
        '<line x1="14.47" y1="14.48" x2="20" y2="20"></line>' +
        '<line x1="8.12" y1="8.12" x2="12" y2="12"></line>' +
        '</svg>';

    const CLOSE_SVG =
        '<svg width="16" height="16" viewBox="0 0 24 24" aria-hidden="true">' +
        '<line x1="18" y1="6" x2="6" y2="18"></line>' +
        '<line x1="6" y1="6" x2="18" y2="18"></line>' +
        '</svg>';

    // -------------------------------------------------------------------------
    // Asset base URL discovery & stylesheet injection
    // -------------------------------------------------------------------------
    function detectScriptInfo() {
        const scripts = document.querySelectorAll('script[src*="Clipper/assets/clipper.js"]');
        const script = scripts.length ? scripts[scripts.length - 1] : null;
        if (script && script.src) {
            try {
                const url = new URL(script.src, window.location.href);
                const idx = url.pathname.indexOf('/Clipper/assets/clipper.js');
                const basePrefix = idx > 0 ? url.pathname.slice(0, idx) : '';
                const version = url.searchParams.get('v') || '';
                return { basePrefix, version };
            } catch (_) {
                // Fall back below.
            }
        }
        return { basePrefix: '', version: '' };
    }

    const scriptInfo = detectScriptInfo();

    function ensureStylesheet() {
        if (document.getElementById('cs-styles')) {
            return;
        }
        const link = document.createElement('link');
        link.id = 'cs-styles';
        link.rel = 'stylesheet';
        const suffix = scriptInfo.version ? '?v=' + encodeURIComponent(scriptInfo.version) : '';
        link.href = scriptInfo.basePrefix + '/Clipper/assets/clipper.css' + suffix;
        document.head.appendChild(link);
    }

    ensureStylesheet();
    if (window.console && typeof window.console.info === 'function') {
        window.console.info('[Jellyfin.Clipper] Loaded', scriptInfo.version || 'dev');
    }

    // -------------------------------------------------------------------------
    // Jellyfin ApiClient helpers (100% Jellyfin-native authenticated requests)
    // -------------------------------------------------------------------------
    function getApiClient() {
        if (window.ApiClient) {
            return window.ApiClient;
        }
        if (window.ConnectionManager && typeof window.ConnectionManager.currentApiClient === 'function') {
            return window.ConnectionManager.currentApiClient();
        }
        return null;
    }

    function buildApiUrl(relativePath) {
        const client = getApiClient();
        if (client && typeof client.getUrl === 'function') {
            return client.getUrl(relativePath);
        }
        const cleaned = relativePath.replace(/^\/+/, '');
        return scriptInfo.basePrefix + '/' + cleaned;
    }

    function escapeHeaderParam(value) {
        return String(value || '').replace(/["\\\r\n]/g, '');
    }

    function getAuthHeaders(extraHeaders) {
        const headers = Object.assign({}, extraHeaders || {});
        const client = getApiClient();
        if (client) {
            const token = typeof client.accessToken === 'function' ? client.accessToken() : null;
            if (token) {
                const parts = [];
                if (typeof client.appName === 'function' && client.appName()) {
                    parts.push('Client="' + escapeHeaderParam(client.appName()) + '"');
                }
                if (typeof client.deviceName === 'function' && client.deviceName()) {
                    parts.push('Device="' + escapeHeaderParam(client.deviceName()) + '"');
                }
                if (typeof client.deviceId === 'function' && client.deviceId()) {
                    parts.push('DeviceId="' + escapeHeaderParam(client.deviceId()) + '"');
                }
                if (typeof client.appVersion === 'function' && client.appVersion()) {
                    parts.push('Version="' + escapeHeaderParam(client.appVersion()) + '"');
                }
                parts.push('Token="' + escapeHeaderParam(token) + '"');
                headers['Authorization'] = 'MediaBrowser ' + parts.join(', ');
            }
        }
        return headers;
    }

    async function apiFetchJson(relativePath, options) {
        const opts = Object.assign({}, options || {});
        opts.headers = getAuthHeaders(
            Object.assign(
                { Accept: 'application/json' },
                opts.body ? { 'Content-Type': 'application/json' } : {},
                opts.headers || {}
            )
        );
        opts.credentials = 'same-origin';

        const response = await fetch(buildApiUrl(relativePath), opts);
        if (response.status === 204) {
            return null;
        }

        let payload = null;
        const contentType = response.headers.get('content-type') || '';
        if (contentType.includes('application/json')) {
            payload = await response.json().catch(function () { return null; });
        }

        if (!response.ok) {
            const message =
                (payload && (payload.error || payload.title || payload.Message)) ||
                'Request failed (HTTP ' + response.status + ')';
            const err = new Error(message);
            err.status = response.status;
            throw err;
        }

        return payload;
    }

    async function apiFetchBlob(relativePath) {
        const response = await fetch(buildApiUrl(relativePath), {
            method: 'GET',
            headers: getAuthHeaders(),
            credentials: 'same-origin'
        });

        if (!response.ok) {
            let message = 'Download failed (HTTP ' + response.status + ')';
            try {
                const errJson = await response.json();
                if (errJson && errJson.error) {
                    message = errJson.error;
                }
            } catch (_) {
                // Ignore non-JSON error.
            }
            throw new Error(message);
        }

        return await response.blob();
    }

    // -------------------------------------------------------------------------
    // Passive Playback Sync Observer (/Sessions/Playing/Progress + <video> + .osdPositionText)
    // -------------------------------------------------------------------------
    const playbackState = {
        itemId: null,
        mediaSourceId: null,
        audioStreamIndex: null,
        subtitleStreamIndex: null,
        playMethod: null,
        transcodeOffset: 0,
        lastAnchorAtMs: 0,
        lastVideoSrc: null
    };

    function getActiveVideo() {
        const videos = Array.from(document.querySelectorAll('video')).filter(function (v) {
            if (v.classList.contains('cs-preview-video') || v.closest('#cs-drawer')) {
                return false;
            }
            return Boolean(v.src || v.currentSrc || v.readyState > 0);
        });
        if (!videos.length) {
            return null;
        }
        // Prefer visible / largest video element
        videos.sort(function (a, b) {
            const rectA = a.getBoundingClientRect();
            const rectB = b.getBoundingClientRect();
            return rectB.width * rectB.height - rectA.width * rectA.height;
        });
        return videos[0];
    }

    function normalizeItemId(id) {
        return typeof id === 'string' ? id.replace(/-/g, '').toLowerCase() : '';
    }

    function extractItemIdFromUrl(url) {
        if (!url || typeof url !== 'string') {
            return null;
        }
        const match = url.match(
            /\/(?:videos|items)\/([0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})(?:\/|\?|#|$)/i
        );
        return match ? match[1] : null;
    }

    function extractItemIdFromVideo(video) {
        if (!video) {
            return null;
        }
        const candidates = [video.currentSrc, video.src];
        const sources = video.querySelectorAll ? video.querySelectorAll('source[src]') : [];
        for (let i = 0; i < sources.length; i++) {
            candidates.push(sources[i].src);
        }
        for (let i = 0; i < candidates.length; i++) {
            const parsed = extractItemIdFromUrl(candidates[i]);
            if (parsed) {
                return parsed;
            }
        }
        return null;
    }

    function parseClockText(text) {
        if (!text || typeof text !== 'string') {
            return null;
        }
        const cleaned = text.trim().replace(/^-/, '');
        const match = cleaned.match(/^(\d+):(\d{2})(?::(\d{2}))?(?:\.(\d+))?$/);
        if (!match) {
            return null;
        }
        let sec = 0;
        if (match[3] !== undefined) {
            sec = parseInt(match[1], 10) * 3600 + parseInt(match[2], 10) * 60 + parseInt(match[3], 10);
        } else {
            sec = parseInt(match[1], 10) * 60 + parseInt(match[2], 10);
        }
        if (match[4] !== undefined) {
            sec += parseFloat('0.' + match[4]);
        }
        return Number.isFinite(sec) ? sec : null;
    }

    function readOsdPositionSeconds() {
        const selectors = [
            '.osdPositionText',
            '.videoOsdPositionText',
            '.osdTimeText',
            '.videoOsdBottom .osdTimeText'
        ];
        for (let i = 0; i < selectors.length; i++) {
            const el = document.querySelector(selectors[i]);
            if (el && el.textContent) {
                const text = el.textContent.split('/')[0].trim();
                const parsed = parseClockText(text);
                if (parsed !== null) {
                    return parsed;
                }
            }
        }
        return null;
    }

    function observeSessionPayload(url, bodyText) {
        try {
            if (!url || typeof url !== 'string') {
                return;
            }

            // Capture itemId from PlaybackInfo or Videos stream endpoints as early zero-permission fallback
            const playbackInfoMatch = url.match(/\/Items\/([0-9a-fA-F-]{32,36})\/PlaybackInfo/i);
            if (playbackInfoMatch) {
                playbackState.itemId = playbackInfoMatch[1];
                return;
            }

            const videoStreamMatch = url.match(
                /\/videos\/([0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\//i
            );
            if (videoStreamMatch) {
                if (normalizeItemId(playbackState.itemId) !== normalizeItemId(videoStreamMatch[1])) {
                    playbackState.itemId = videoStreamMatch[1];
                    playbackState.mediaSourceId = null;
                    playbackState.audioStreamIndex = null;
                    playbackState.subtitleStreamIndex = null;
                }
                const msMatch = url.match(/[?&]MediaSourceId=([^&#]+)/i);
                if (msMatch && msMatch[1]) {
                    try {
                        playbackState.mediaSourceId = decodeURIComponent(msMatch[1]);
                    } catch (_) {
                        playbackState.mediaSourceId = msMatch[1];
                    }
                }
                return;
            }

            if (url.indexOf('/Sessions/Playing/Stopped') !== -1) {
                playbackState.transcodeOffset = 0;
                return;
            }

            if (url.indexOf('/Sessions/Playing') === -1 || !bodyText || typeof bodyText !== 'string') {
                return;
            }

            const data = JSON.parse(bodyText);
            if (!data || typeof data !== 'object') {
                return;
            }

            if (data.ItemId) {
                playbackState.itemId = String(data.ItemId);
            }
            if (data.MediaSourceId) {
                playbackState.mediaSourceId = String(data.MediaSourceId);
            }
            if (data.AudioStreamIndex !== undefined && data.AudioStreamIndex !== null) {
                playbackState.audioStreamIndex = Number(data.AudioStreamIndex);
            }
            if (data.SubtitleStreamIndex !== undefined) {
                playbackState.subtitleStreamIndex =
                    data.SubtitleStreamIndex === null ? -1 : Number(data.SubtitleStreamIndex);
            }
            if (data.PlayMethod) {
                playbackState.playMethod = String(data.PlayMethod);
            }

            if (typeof data.PositionTicks === 'number' && Number.isFinite(data.PositionTicks)) {
                const reportedSec = data.PositionTicks / 10000000;
                const video = getActiveVideo();
                if (video && Number.isFinite(video.currentTime)) {
                    const offset = reportedSec - video.currentTime;
                    if (playbackState.playMethod === 'DirectPlay' && Math.abs(offset) < 1.5) {
                        playbackState.transcodeOffset = 0;
                    } else {
                        playbackState.transcodeOffset = Math.abs(offset) < 0.4 ? 0 : offset;
                    }
                    playbackState.lastAnchorAtMs = performance.now();
                    playbackState.lastVideoSrc = video.currentSrc || video.src || null;
                }
            }
        } catch (_) {
            // Strictly passive observer — never disrupt Jellyfin requests.
        }
    }

    function installPassiveNetworkObserver() {
        // Tap fetch()
        if (typeof window.fetch === 'function' && !window.fetch.__csWrapped) {
            const originalFetch = window.fetch;
            const wrappedFetch = function (input, init) {
                try {
                    const url = typeof input === 'string' ? input : (input && input.url) || '';
                    if (init && typeof init.body === 'string') {
                        observeSessionPayload(url, init.body);
                    } else if (url.indexOf('/PlaybackInfo') !== -1 || /\/videos\//i.test(url)) {
                        observeSessionPayload(url, null);
                    }
                } catch (_) {
                    // Never interfere.
                }
                return originalFetch.apply(window, arguments);
            };
            wrappedFetch.__csWrapped = true;
            window.fetch = wrappedFetch;
        }

        // Tap XMLHttpRequest
        if (window.XMLHttpRequest && !window.XMLHttpRequest.prototype.__csWrapped) {
            const origOpen = XMLHttpRequest.prototype.open;
            const origSend = XMLHttpRequest.prototype.send;

            XMLHttpRequest.prototype.open = function (method, url) {
                this.__csUrl = typeof url === 'string' ? url : '';
                return origOpen.apply(this, arguments);
            };

            XMLHttpRequest.prototype.send = function (body) {
                try {
                    if (this.__csUrl) {
                        observeSessionPayload(this.__csUrl, typeof body === 'string' ? body : null);
                    }
                } catch (_) {
                    // Never interfere.
                }
                return origSend.apply(this, arguments);
            };

            XMLHttpRequest.prototype.__csWrapped = true;
        }
    }

    installPassiveNetworkObserver();

    function getCurrentMovieTime(knownDuration) {
        const video = getActiveVideo();
        const osdSec = readOsdPositionSeconds();

        if (!video || !Number.isFinite(video.currentTime)) {
            return osdSec !== null ? osdSec : 0;
        }

        const currentSrc = video.currentSrc || video.src || null;
        const srcChanged = currentSrc && playbackState.lastVideoSrc && currentSrc !== playbackState.lastVideoSrc;

        let estimated = video.currentTime + playbackState.transcodeOffset;

        // Recalibrate from OSD position text if stream reloaded or drifted noticeably (e.g. HLS seek)
        if (osdSec !== null && (srcChanged || Math.abs(osdSec - estimated) > 2.5)) {
            playbackState.transcodeOffset = Math.abs(osdSec - video.currentTime) < 0.5
                ? 0
                : osdSec - video.currentTime;
            playbackState.lastVideoSrc = currentSrc;
            estimated = video.currentTime + playbackState.transcodeOffset;
        }

        if (knownDuration && knownDuration > 0) {
            estimated = Math.max(0, Math.min(knownDuration, estimated));
        } else {
            estimated = Math.max(0, estimated);
        }

        return estimated;
    }

    function clampMovieTime(targetMovieSec, totalDuration) {
        return totalDuration > 0
            ? Math.max(0, Math.min(totalDuration - 0.05, targetMovieSec))
            : Math.max(0, targetMovieSec);
    }

    function isWithinSeekable(video, targetVideoTime) {
        if (!video || !video.seekable || video.seekable.length === 0) {
            return false;
        }
        for (let i = 0; i < video.seekable.length; i++) {
            if (targetVideoTime >= video.seekable.start(i) - 0.1 &&
                targetVideoTime <= video.seekable.end(i) + 0.1) {
                return true;
            }
        }
        return false;
    }

    function isDirectPlayStream(video, targetVideoTime) {
        if (playbackState.playMethod === 'DirectPlay') {
            return true;
        }
        if (!playbackState.playMethod && video) {
            const src = (video.currentSrc || video.src || '').toLowerCase();
            const looksLikeHls =
                src.indexOf('.m3u8') !== -1 ||
                src.indexOf('/hls') !== -1 ||
                src.indexOf('blob:') === 0;
            if (!looksLikeHls &&
                Math.abs(playbackState.transcodeOffset) < 0.5 &&
                Number.isFinite(video.duration) &&
                targetVideoTime >= 0 &&
                targetVideoTime <= video.duration) {
                return true;
            }
        }
        return false;
    }

    function canLiveSeekDuringDrag(targetMovieSec, totalDuration) {
        const video = getActiveVideo();
        if (!video) {
            return false;
        }
        const clamped = clampMovieTime(targetMovieSec, totalDuration);
        const targetVideoTime = clamped - playbackState.transcodeOffset;
        if (targetVideoTime < 0) {
            return false;
        }
        return isDirectPlayStream(video, targetVideoTime) || isWithinSeekable(video, targetVideoTime);
    }

    function seekViaOsdSlider(clampedMovieSec, totalDuration) {
        if (!(totalDuration > 0)) {
            return false;
        }
        const slider = document.querySelector(
            '.videoOsdBottom input.osdPositionSlider, input.osdPositionSlider, .videoOsdBottom .osdPositionSlider'
        );
        if (!slider) {
            return false;
        }
        const parsedMin = parseFloat(slider.min);
        const parsedMax = parseFloat(slider.max);
        const minVal = Number.isFinite(parsedMin) ? parsedMin : 0;
        const maxVal = Number.isFinite(parsedMax) && parsedMax > minVal ? parsedMax : 100;
        const nextVal = minVal + (clampedMovieSec / totalDuration) * (maxVal - minVal);
        const strVal = String(nextVal);

        // Update both custom emby-slider property and native HTMLInputElement value setter if needed.
        try {
            const nativeSetter =
                window.HTMLInputElement &&
                Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value');
            if (slider instanceof window.HTMLInputElement && nativeSetter && typeof nativeSetter.set === 'function') {
                nativeSetter.set.call(slider, strVal);
            }
        } catch (_) {
            // Fall back to direct assignment below.
        }
        slider.value = strVal;
        slider.dispatchEvent(new Event('change', { bubbles: true }));
        return true;
    }

    function seekMainPlayer(targetMovieSec, totalDuration, allowExternalSeek) {
        const video = getActiveVideo();
        if (!video) {
            return false;
        }

        const clamped = clampMovieTime(targetMovieSec, totalDuration);
        const targetVideoTime = clamped - playbackState.transcodeOffset;

        const withinSeekable = isWithinSeekable(video, targetVideoTime);
        const isDirect = isDirectPlayStream(video, targetVideoTime);

        if ((isDirect || withinSeekable) && targetVideoTime >= 0) {
            try {
                video.currentTime = Math.max(0, targetVideoTime);
                return true;
            } catch (_) {
                // Fall through to Jellyfin OSD seek if allowed.
            }
        }

        if (allowExternalSeek === false) {
            return false;
        }

        // HLS/transcode seek outside current segment buffer: trigger Jellyfin's OSD position slider
        // (window.playbackManager is not exposed globally in webpack-bundled Jellyfin Web).
        if (seekViaOsdSlider(clamped, totalDuration)) {
            return true;
        }

        const ticks = Math.round(clamped * 10000000);
        if (window.playbackManager && typeof window.playbackManager.seek === 'function') {
            try {
                window.playbackManager.seek(ticks);
                return true;
            } catch (_) {
                // Fall through to best-effort currentTime seek.
            }
        }

        if (targetVideoTime >= 0) {
            try {
                video.currentTime = Math.max(0, targetVideoTime);
                return true;
            } catch (_) {
                return false;
            }
        }

        return false;
    }

    async function resolveCurrentItemId() {
        // 1. Zero-permission fallback from active <video> currentSrc/src (/videos/{id}/... or /Items/{id}/...)
        const fromVideo = extractItemIdFromVideo(getActiveVideo());
        if (fromVideo) {
            if (normalizeItemId(playbackState.itemId) !== normalizeItemId(fromVideo)) {
                playbackState.itemId = fromVideo;
                playbackState.mediaSourceId = null;
                playbackState.audioStreamIndex = null;
                playbackState.subtitleStreamIndex = null;
            }
            return playbackState.itemId;
        }

        // 2. Passively observed itemId from /PlaybackInfo, /Sessions/Playing, or HLS /videos/{id}/... traffic
        if (playbackState.itemId) {
            return playbackState.itemId;
        }

        // 3. Final fallback: query Jellyfin active sessions for this device (may return 403 for non-admins)
        const client = getApiClient();
        if (client && typeof client.deviceId === 'function') {
            try {
                const deviceId = client.deviceId();
                const sessions = await apiFetchJson('Sessions?DeviceId=' + encodeURIComponent(deviceId));
                if (Array.isArray(sessions)) {
                    const active = sessions.find(function (s) { return s && s.NowPlayingItem && s.NowPlayingItem.Id; });
                    if (active) {
                        playbackState.itemId = active.NowPlayingItem.Id;
                        if (active.PlayState) {
                            if (active.PlayState.MediaSourceId) {
                                playbackState.mediaSourceId = active.PlayState.MediaSourceId;
                            }
                            if (active.PlayState.AudioStreamIndex !== undefined) {
                                playbackState.audioStreamIndex = active.PlayState.AudioStreamIndex;
                            }
                            if (active.PlayState.SubtitleStreamIndex !== undefined) {
                                playbackState.subtitleStreamIndex = active.PlayState.SubtitleStreamIndex;
                            }
                            if (active.PlayState.PlayMethod) {
                                playbackState.playMethod = active.PlayState.PlayMethod;
                            }
                        }
                        return playbackState.itemId;
                    }
                }
            } catch (_) {
                // Ignore session fallback failure (e.g. 403 Forbidden for non-admin users).
            }
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // Formatting & parsing helpers
    // -------------------------------------------------------------------------
    function formatTimecode(totalSec, includeTenths) {
        const safe = Math.max(0, Number.isFinite(totalSec) ? totalSec : 0);
        const hours = Math.floor(safe / 3600);
        const mins = Math.floor((safe % 3600) / 60);
        const secs = Math.floor(safe % 60);
        const tenths = Math.floor((safe - Math.floor(safe)) * 10);

        const pad2 = function (n) { return n < 10 ? '0' + n : String(n); };
        const base = hours > 0
            ? pad2(hours) + ':' + pad2(mins) + ':' + pad2(secs)
            : pad2(mins) + ':' + pad2(secs);

        return includeTenths ? base + '.' + tenths : base;
    }

    function parseUserTimecode(raw) {
        if (!raw || typeof raw !== 'string') {
            return null;
        }
        const trimmed = raw.trim();
        if (!trimmed) {
            return null;
        }

        // Plain seconds e.g. "75.5"
        if (/^\d+(?:\.\d+)?$/.test(trimmed)) {
            return parseFloat(trimmed);
        }

        const parts = trimmed.split(':');
        if (parts.length < 2 || parts.length > 3) {
            return null;
        }

        const nums = parts.map(function (p) { return parseFloat(p); });
        if (nums.some(function (n) { return !Number.isFinite(n) || n < 0; })) {
            return null;
        }

        if (nums.length === 2) {
            return nums[0] * 60 + nums[1];
        }
        return nums[0] * 3600 + nums[1] * 60 + nums[2];
    }

    function formatBytes(bytes) {
        if (!bytes || bytes <= 0) {
            return '';
        }
        if (bytes < 1024 * 1024) {
            return (bytes / 1024).toFixed(0) + ' KB';
        }
        return (bytes / (1024 * 1024)).toFixed(2) + ' MB';
    }

    function clamp(val, min, max) {
        return Math.max(min, Math.min(max, val));
    }

    // -------------------------------------------------------------------------
    // Clipper Drawer Controller
    // -------------------------------------------------------------------------
    const state = {
        isOpen: false,
        itemInfo: null,
        activeMediaSource: null,
        duration: 0,
        startSec: 0,
        endSec: 15,
        windowStart: 0,
        windowSize: 60,
        format: 'mp4',
        quality: 720,
        subtitleStreamIndex: -1,
        audioStreamIndex: null,
        cropBlackBars: false,
        isDragging: false,
        dragMode: null, // 'start' | 'end' | 'move'
        dragOriginX: 0,
        dragOriginStart: 0,
        dragOriginEnd: 0,
        seekDebounceTimer: null,
        loopRafId: null,
        lastLoopSeekMs: 0,
        activeClipId: null,
        activeClipItemId: null,
        isRendering: false,
        activeClipStage: '',
        activeClipProgress: 0,
        pollTimer: null,
        previewBlobUrl: null,
        previewFileName: '',
        inPreviewMode: false,
        wasPlayingBeforePreview: false
    };

    const uiCache = {
        loopDotPaused: null,
        loopText: null,
        playToggleText: null,
        playheadOpacity: null,
        playheadLeft: null,
        rulerKey: null
    };

    const dom = {};

    function getMaxDuration() {
        const limits = state.itemInfo && state.itemInfo.limits;
        if (!limits) {
            return state.format === 'gif' ? 15 : 60;
        }
        return state.format === 'gif'
            ? limits.maxGifDurationSeconds
            : limits.maxMp4DurationSeconds;
    }

    function getMinDuration() {
        const limits = state.itemInfo && state.itemInfo.limits;
        return (limits && limits.minDurationSeconds) || 0.5;
    }

    function buildDrawerDom() {
        if (document.getElementById('cs-drawer')) {
            return;
        }

        const drawer = document.createElement('aside');
        drawer.id = 'cs-drawer';
        drawer.setAttribute('role', 'dialog');
        drawer.setAttribute('aria-label', 'Create Video Clip');
        drawer.setAttribute('tabindex', '-1');

        drawer.innerHTML =
            '<div class="cs-header">' +
                '<div class="cs-header-left">' +
                    '<div class="cs-header-icon">' + SCISSORS_SVG + '</div>' +
                    '<div class="cs-title-wrap">' +
                        '<div class="cs-title" id="cs-item-title">Create Clip</div>' +
                        '<div class="cs-subtitle" id="cs-item-subtitle">YouTube-style clip editor</div>' +
                    '</div>' +
                '</div>' +
                '<div class="cs-header-actions">' +
                    '<button type="button" class="cs-icon-btn" id="cs-close-btn" title="Close (Esc)" aria-label="Close Clipper">' + CLOSE_SVG + '</button>' +
                '</div>' +
            '</div>' +
            '<div class="cs-body">' +
                '<div class="cs-banner" id="cs-banner"></div>' +
                '<div class="cs-loading" id="cs-loading"><div class="cs-spinner"></div><span>Loading clip tracks…</span></div>' +

                '<div id="cs-editor-view">' +
                    '<div class="cs-loop-bar">' +
                        '<div class="cs-loop-indicator">' +
                            '<span class="cs-loop-dot" id="cs-loop-dot"></span>' +
                            '<span id="cs-loop-text">Looping clip</span>' +
                        '</div>' +
                        '<button type="button" class="cs-loop-btn" id="cs-play-toggle">Pause</button>' +
                    '</div>' +

                    '<div class="cs-scrubber-section">' +
                        '<div class="cs-window-controls">' +
                            '<button type="button" class="cs-shift-btn" id="cs-shift-left">◀ -15s</button>' +
                            '<span class="cs-duration-badge" id="cs-duration-badge">15.0s / 60s</span>' +
                            '<button type="button" class="cs-shift-btn" id="cs-shift-right">+15s ▶</button>' +
                        '</div>' +
                        '<div class="cs-scrubber-wrap">' +
                            '<div class="cs-ruler" id="cs-ruler"></div>' +
                            '<div class="cs-track" id="cs-track">' +
                                '<div class="cs-track-ticks"></div>' +
                                '<div class="cs-selection" id="cs-selection">' +
                                    '<div class="cs-handle cs-handle-start" id="cs-handle-start" title="Drag start time"></div>' +
                                    '<div class="cs-handle cs-handle-end" id="cs-handle-end" title="Drag end time"></div>' +
                                '</div>' +
                                '<div class="cs-playhead" id="cs-playhead"></div>' +
                            '</div>' +
                        '</div>' +

                        '<div class="cs-timecodes">' +
                            '<div class="cs-tc-group">' +
                                '<span class="cs-tc-label">Start</span>' +
                                '<div class="cs-tc-row">' +
                                    '<button type="button" class="cs-nudge-btn" data-cs-nudge="start:-0.25" title="-0.25s">−</button>' +
                                    '<input type="text" class="cs-tc-input" id="cs-start-input" aria-label="Start time" />' +
                                    '<button type="button" class="cs-nudge-btn" data-cs-nudge="start:0.25" title="+0.25s">+</button>' +
                                '</div>' +
                            '</div>' +
                            '<div class="cs-tc-group">' +
                                '<span class="cs-tc-label">End</span>' +
                                '<div class="cs-tc-row">' +
                                    '<button type="button" class="cs-nudge-btn" data-cs-nudge="end:-0.25" title="-0.25s">−</button>' +
                                    '<input type="text" class="cs-tc-input" id="cs-end-input" aria-label="End time" />' +
                                    '<button type="button" class="cs-nudge-btn" data-cs-nudge="end:0.25" title="+0.25s">+</button>' +
                                '</div>' +
                            '</div>' +
                        '</div>' +
                    '</div>' +

                    '<div class="cs-controls">' +
                        '<div class="cs-control-row">' +
                            '<div class="cs-field">' +
                                '<span class="cs-field-label">Format</span>' +
                                '<div class="cs-segmented" id="cs-format-group">' +
                                    '<button type="button" class="cs-seg-btn cs-selected" data-cs-format="mp4">MP4</button>' +
                                    '<button type="button" class="cs-seg-btn" data-cs-format="gif">GIF</button>' +
                                '</div>' +
                            '</div>' +
                            '<div class="cs-field">' +
                                '<span class="cs-field-label">Quality</span>' +
                                '<div class="cs-segmented" id="cs-quality-group">' +
                                    '<button type="button" class="cs-seg-btn" data-cs-quality="480">480p</button>' +
                                    '<button type="button" class="cs-seg-btn cs-selected" data-cs-quality="720">720p</button>' +
                                    '<button type="button" class="cs-seg-btn" data-cs-quality="1080">1080p</button>' +
                                '</div>' +
                            '</div>' +
                        '</div>' +

                        '<div class="cs-field">' +
                            '<label class="cs-field-label" for="cs-sub-select">Subtitles</label>' +
                            '<select class="cs-select" id="cs-sub-select"></select>' +
                        '</div>' +

                        '<div class="cs-field cs-hidden" id="cs-audio-field">' +
                            '<label class="cs-field-label" for="cs-audio-select">Audio Track</label>' +
                            '<select class="cs-select" id="cs-audio-select"></select>' +
                        '</div>' +

                        '<label class="cs-toggle-row" id="cs-crop-row">' +
                            '<span class="cs-toggle-label">Crop black bars</span>' +
                            '<input type="checkbox" class="cs-checkbox" id="cs-crop-toggle" />' +
                        '</label>' +

                        '<div class="cs-progress-card" id="cs-progress-card">' +
                            '<div class="cs-progress-header">' +
                                '<span class="cs-progress-stage" id="cs-progress-stage">Queued…</span>' +
                                '<span class="cs-progress-pct" id="cs-progress-pct">0%</span>' +
                            '</div>' +
                            '<div class="cs-progress-bar-bg">' +
                                '<div class="cs-progress-bar-fill" id="cs-progress-fill"></div>' +
                            '</div>' +
                            '<button type="button" class="cs-secondary-btn cs-danger-btn" id="cs-cancel-btn">Cancel Render</button>' +
                        '</div>' +

                        '<button type="button" class="cs-primary-btn" id="cs-create-btn">Create Clip</button>' +
                    '</div>' +
                '</div>' +

                '<div class="cs-preview-card" id="cs-preview-card">' +
                    '<div class="cs-preview-media-wrap" id="cs-preview-wrap"></div>' +
                    '<div class="cs-preview-meta">' +
                        '<span class="cs-preview-filename" id="cs-preview-filename"></span>' +
                        '<span id="cs-preview-size"></span>' +
                    '</div>' +
                    '<div class="cs-preview-actions">' +
                        '<button type="button" class="cs-primary-btn" id="cs-download-btn">Download</button>' +
                        '<button type="button" class="cs-secondary-btn" id="cs-new-clip-btn">Back</button>' +
                    '</div>' +
                '</div>' +
            '</div>';

        document.body.appendChild(drawer);

        dom.drawer = drawer;
        dom.title = drawer.querySelector('#cs-item-title');
        dom.subtitle = drawer.querySelector('#cs-item-subtitle');
        dom.closeBtn = drawer.querySelector('#cs-close-btn');
        dom.banner = drawer.querySelector('#cs-banner');
        dom.loading = drawer.querySelector('#cs-loading');
        dom.editorView = drawer.querySelector('#cs-editor-view');
        dom.loopDot = drawer.querySelector('#cs-loop-dot');
        dom.loopText = drawer.querySelector('#cs-loop-text');
        dom.playToggle = drawer.querySelector('#cs-play-toggle');
        dom.shiftLeft = drawer.querySelector('#cs-shift-left');
        dom.shiftRight = drawer.querySelector('#cs-shift-right');
        dom.durationBadge = drawer.querySelector('#cs-duration-badge');
        dom.ruler = drawer.querySelector('#cs-ruler');
        dom.track = drawer.querySelector('#cs-track');
        dom.selection = drawer.querySelector('#cs-selection');
        dom.handleStart = drawer.querySelector('#cs-handle-start');
        dom.handleEnd = drawer.querySelector('#cs-handle-end');
        dom.playhead = drawer.querySelector('#cs-playhead');
        dom.startInput = drawer.querySelector('#cs-start-input');
        dom.endInput = drawer.querySelector('#cs-end-input');
        dom.formatGroup = drawer.querySelector('#cs-format-group');
        dom.qualityGroup = drawer.querySelector('#cs-quality-group');
        dom.subSelect = drawer.querySelector('#cs-sub-select');
        dom.audioField = drawer.querySelector('#cs-audio-field');
        dom.audioSelect = drawer.querySelector('#cs-audio-select');
        dom.cropRow = drawer.querySelector('#cs-crop-row');
        dom.cropToggle = drawer.querySelector('#cs-crop-toggle');
        dom.progressCard = drawer.querySelector('#cs-progress-card');
        dom.progressStage = drawer.querySelector('#cs-progress-stage');
        dom.progressPct = drawer.querySelector('#cs-progress-pct');
        dom.progressFill = drawer.querySelector('#cs-progress-fill');
        dom.cancelBtn = drawer.querySelector('#cs-cancel-btn');
        dom.createBtn = drawer.querySelector('#cs-create-btn');
        dom.previewCard = drawer.querySelector('#cs-preview-card');
        dom.previewWrap = drawer.querySelector('#cs-preview-wrap');
        dom.previewFilename = drawer.querySelector('#cs-preview-filename');
        dom.previewSize = drawer.querySelector('#cs-preview-size');
        dom.downloadBtn = drawer.querySelector('#cs-download-btn');
        dom.newClipBtn = drawer.querySelector('#cs-new-clip-btn');

        wireDrawerEvents();
    }

    function stopEventLeak(e) {
        if (e.type === 'keydown' && e.key === 'Escape') {
            e.preventDefault();
            e.stopPropagation();
            closeDrawer();
            return;
        }
        e.stopPropagation();
    }

    function wireDrawerEvents() {
        // Isolate keyboard, pointer, click, and wheel events inside the drawer from Jellyfin & Jellyfin Enhanced
        ['keydown', 'keyup', 'keypress', 'pointerdown', 'mousedown', 'click', 'dblclick', 'wheel', 'touchstart'].forEach(
            function (evtName) {
                dom.drawer.addEventListener(evtName, stopEventLeak, false);
            }
        );

        dom.closeBtn.addEventListener('click', function () {
            closeDrawer(false);
        });

        dom.playToggle.addEventListener('click', function () {
            const video = getActiveVideo();
            if (!video) {
                return;
            }
            if (video.paused) {
                video.play().catch(function () {});
            } else {
                video.pause();
            }
            updateLoopStatusUi();
        });

        // Window shift buttons
        dom.shiftLeft.addEventListener('click', function () {
            shiftWindow(-15);
        });
        dom.shiftRight.addEventListener('click', function () {
            shiftWindow(15);
        });

        // Pointer drag handlers for Start, End, and Selection body
        dom.handleStart.addEventListener('pointerdown', function (e) {
            beginDrag(e, 'start');
        });
        dom.handleEnd.addEventListener('pointerdown', function (e) {
            beginDrag(e, 'end');
        });
        dom.selection.addEventListener('pointerdown', function (e) {
            if (e.target === dom.handleStart || e.target === dom.handleEnd) {
                return;
            }
            beginDrag(e, 'move');
        });

        // Click on track outside selection jumps playhead or snaps nearest handle preview
        dom.track.addEventListener('pointerdown', function (e) {
            if (e.target === dom.handleStart || e.target === dom.handleEnd || e.target === dom.selection) {
                return;
            }
            const rect = dom.track.getBoundingClientRect();
            const frac = clamp((e.clientX - rect.left) / rect.width, 0, 1);
            const clickedTime = state.windowStart + frac * state.windowSize;

            if (clickedTime >= state.startSec && clickedTime <= state.endSec) {
                seekMainPlayer(clickedTime, state.duration);
            } else {
                // Center current selection length on clicked time
                const len = state.endSec - state.startSec;
                let newStart = clamp(clickedTime - len / 2, 0, Math.max(0, state.duration - len));
                state.startSec = newStart;
                state.endSec = Math.min(state.duration, newStart + len);
                ensureSelectionVisibleInWindow();
                renderScrubber();
                scheduleSeek(state.startSec, true);
            }
        });

        window.addEventListener('pointermove', onDragMove);
        window.addEventListener('pointerup', endDrag);
        window.addEventListener('pointercancel', endDrag);

        // Micro-nudge buttons (±0.25s)
        dom.drawer.querySelectorAll('[data-cs-nudge]').forEach(function (btn) {
            btn.addEventListener('click', function () {
                const parts = btn.getAttribute('data-cs-nudge').split(':');
                const target = parts[0];
                const delta = parseFloat(parts[1]);
                nudgeTime(target, delta);
            });
        });

        // Manual timecode inputs
        wireTimecodeInput(dom.startInput, 'start');
        wireTimecodeInput(dom.endInput, 'end');

        // Format buttons
        dom.formatGroup.querySelectorAll('[data-cs-format]').forEach(function (btn) {
            btn.addEventListener('click', function () {
                setFormat(btn.getAttribute('data-cs-format'));
            });
        });

        // Quality buttons
        dom.qualityGroup.querySelectorAll('[data-cs-quality]').forEach(function (btn) {
            btn.addEventListener('click', function () {
                if (btn.disabled) {
                    return;
                }
                state.quality = parseInt(btn.getAttribute('data-cs-quality'), 10);
                renderExportControls();
            });
        });

        dom.subSelect.addEventListener('change', function () {
            state.subtitleStreamIndex = parseInt(dom.subSelect.value, 10);
        });

        dom.audioSelect.addEventListener('change', function () {
            const val = parseInt(dom.audioSelect.value, 10);
            state.audioStreamIndex = Number.isNaN(val) ? null : val;
        });

        dom.cropToggle.addEventListener('change', function () {
            state.cropBlackBars = dom.cropToggle.checked;
        });

        dom.createBtn.addEventListener('click', startClipCreation);
        dom.cancelBtn.addEventListener('click', cancelActiveClip);
        dom.downloadBtn.addEventListener('click', triggerBlobDownload);
        dom.newClipBtn.addEventListener('click', exitPreviewMode);
    }

    function wireTimecodeInput(inputEl, which) {
        inputEl.addEventListener('focus', function () {
            inputEl.select();
        });
        inputEl.addEventListener('keydown', function (e) {
            if (e.key === 'Enter') {
                e.preventDefault();
                applyManualTimecode(inputEl, which);
                inputEl.blur();
            } else if (e.key === 'ArrowUp') {
                e.preventDefault();
                nudgeTime(which, 0.25);
            } else if (e.key === 'ArrowDown') {
                e.preventDefault();
                nudgeTime(which, -0.25);
            }
        });
        inputEl.addEventListener('blur', function () {
            applyManualTimecode(inputEl, which);
        });
    }

    function applyManualTimecode(inputEl, which) {
        const parsed = parseUserTimecode(inputEl.value);
        if (parsed === null) {
            renderScrubber();
            return;
        }

        const minDur = getMinDuration();
        const maxDur = getMaxDuration();

        if (which === 'start') {
            const newStart = clamp(parsed, 0, Math.max(0, state.duration - minDur));
            state.startSec = newStart;
            if (state.endSec < state.startSec + minDur) {
                state.endSec = Math.min(state.duration, state.startSec + minDur);
            } else if (state.endSec - state.startSec > maxDur) {
                state.endSec = Math.min(state.duration, state.startSec + maxDur);
            }
            ensureSelectionVisibleInWindow();
            renderScrubber();
            scheduleSeek(state.startSec, true);
        } else {
            const newEnd = clamp(parsed, minDur, state.duration);
            state.endSec = newEnd;
            if (state.startSec > state.endSec - minDur) {
                state.startSec = Math.max(0, state.endSec - minDur);
            } else if (state.endSec - state.startSec > maxDur) {
                state.startSec = Math.max(0, state.endSec - maxDur);
            }
            ensureSelectionVisibleInWindow();
            renderScrubber();
            scheduleSeek(Math.max(state.startSec, state.endSec - 1.5), true);
        }
    }

    function nudgeTime(which, delta) {
        const minDur = getMinDuration();
        const maxDur = getMaxDuration();

        if (which === 'start') {
            const minAllowed = Math.max(0, state.endSec - maxDur);
            const maxAllowed = Math.max(0, state.endSec - minDur);
            state.startSec = clamp(state.startSec + delta, minAllowed, maxAllowed);
            ensureSelectionVisibleInWindow();
            renderScrubber();
            scheduleSeek(state.startSec, true);
        } else {
            const minAllowed = Math.min(state.duration, state.startSec + minDur);
            const maxAllowed = Math.min(state.duration, state.startSec + maxDur);
            state.endSec = clamp(state.endSec + delta, minAllowed, maxAllowed);
            ensureSelectionVisibleInWindow();
            renderScrubber();
            scheduleSeek(Math.max(state.startSec, state.endSec - 1.5), true);
        }
    }

    function beginDrag(e, mode) {
        e.preventDefault();
        e.stopPropagation();

        state.isDragging = true;
        state.dragMode = mode;
        state.dragOriginX = e.clientX;
        state.dragOriginStart = state.startSec;
        state.dragOriginEnd = state.endSec;

        if (e.target && typeof e.target.setPointerCapture === 'function') {
            try {
                e.target.setPointerCapture(e.pointerId);
            } catch (_) {
                // Ignore if synthetic event.
            }
        }

        dom.selection.classList.toggle('cs-dragging', mode === 'move');
        dom.handleStart.classList.toggle('cs-dragging', mode === 'start');
        dom.handleEnd.classList.toggle('cs-dragging', mode === 'end');
    }

    function onDragMove(e) {
        if (!state.isDragging || !dom.track) {
            return;
        }
        e.preventDefault();

        const rect = dom.track.getBoundingClientRect();
        if (rect.width <= 0) {
            return;
        }

        const dx = e.clientX - state.dragOriginX;
        const deltaSec = (dx / rect.width) * state.windowSize;
        const minDur = getMinDuration();
        const maxDur = getMaxDuration();

        let dragSeekTarget = null;
        if (state.dragMode === 'start') {
            const minAllowed = Math.max(0, state.dragOriginEnd - maxDur);
            const maxAllowed = Math.max(0, state.dragOriginEnd - minDur);
            state.startSec = clamp(state.dragOriginStart + deltaSec, minAllowed, maxAllowed);
            dragSeekTarget = state.startSec;
        } else if (state.dragMode === 'end') {
            const minAllowed = Math.min(state.duration, state.dragOriginStart + minDur);
            const maxAllowed = Math.min(state.duration, state.dragOriginStart + maxDur);
            state.endSec = clamp(state.dragOriginEnd + deltaSec, minAllowed, maxAllowed);
            dragSeekTarget = Math.max(state.startSec, state.endSec - 1.5);
        } else if (state.dragMode === 'move') {
            const len = state.dragOriginEnd - state.dragOriginStart;
            const newStart = clamp(state.dragOriginStart + deltaSec, 0, Math.max(0, state.duration - len));
            state.startSec = newStart;
            state.endSec = Math.min(state.duration, newStart + len);
            dragSeekTarget = state.startSec;
        }

        if (dragSeekTarget !== null) {
            renderScrubber();
            // Avoid HLS/transcode seek thrashing during drag: only live-seek when DirectPlay or inside video.seekable.
            if (canLiveSeekDuringDrag(dragSeekTarget, state.duration)) {
                scheduleSeek(dragSeekTarget, false);
            } else if (state.seekDebounceTimer) {
                clearTimeout(state.seekDebounceTimer);
                state.seekDebounceTimer = null;
            }
        }
    }

    function endDrag() {
        if (!state.isDragging) {
            return;
        }

        const finishedMode = state.dragMode;
        state.isDragging = false;
        state.dragMode = null;

        dom.selection.classList.remove('cs-dragging');
        dom.handleStart.classList.remove('cs-dragging');
        dom.handleEnd.classList.remove('cs-dragging');

        ensureSelectionVisibleInWindow();
        renderScrubber();

        if (finishedMode === 'end') {
            scheduleSeek(Math.max(state.startSec, state.endSec - 1.5), true);
        } else {
            scheduleSeek(state.startSec, true);
        }
    }

    function scheduleSeek(targetMovieSec, immediate) {
        if (state.seekDebounceTimer) {
            clearTimeout(state.seekDebounceTimer);
            state.seekDebounceTimer = null;
        }

        if (immediate) {
            state.lastLoopSeekMs = performance.now();
            seekMainPlayer(targetMovieSec, state.duration, true);
            return;
        }

        // Debounce ~120ms for smooth in-buffer scrubbing without triggering out-of-buffer HLS restarts
        state.seekDebounceTimer = setTimeout(function () {
            state.seekDebounceTimer = null;
            state.lastLoopSeekMs = performance.now();
            seekMainPlayer(targetMovieSec, state.duration, false);
        }, 120);
    }

    function shiftWindow(deltaSeconds) {
        const maxWinStart = Math.max(0, state.duration - state.windowSize);
        state.windowStart = clamp(state.windowStart + deltaSeconds, 0, maxWinStart);
        renderScrubber();
    }

    function ensureSelectionVisibleInWindow() {
        const maxWinStart = Math.max(0, state.duration - state.windowSize);
        const winEnd = state.windowStart + state.windowSize;

        if (state.startSec < state.windowStart || state.endSec > winEnd) {
            const mid = (state.startSec + state.endSec) / 2;
            state.windowStart = clamp(mid - state.windowSize / 2, 0, maxWinStart);
        }
    }

    function setFormat(fmt) {
        if (fmt !== 'mp4' && fmt !== 'gif') {
            return;
        }
        state.format = fmt;

        if (fmt === 'gif' && state.quality > 720) {
            state.quality = 720;
        }

        const maxDur = getMaxDuration();
        if (state.endSec - state.startSec > maxDur) {
            state.endSec = Math.min(state.duration, state.startSec + maxDur);
            showBanner('info', 'Selection adjusted to ' + maxDur + 's ' + fmt.toUpperCase() + ' limit.');
        } else {
            clearBanner();
        }

        renderExportControls();
        renderScrubber();
    }

    function showBanner(type, message) {
        dom.banner.textContent = message;
        dom.banner.className = 'cs-banner cs-show ' + (type === 'error' ? 'cs-error' : 'cs-info');
    }

    function clearBanner() {
        dom.banner.textContent = '';
        dom.banner.className = 'cs-banner';
    }

    function renderExportControls() {
        dom.formatGroup.querySelectorAll('[data-cs-format]').forEach(function (btn) {
            btn.classList.toggle('cs-selected', btn.getAttribute('data-cs-format') === state.format);
        });

        dom.qualityGroup.querySelectorAll('[data-cs-quality]').forEach(function (btn) {
            const q = parseInt(btn.getAttribute('data-cs-quality'), 10);
            const isDisabled = state.format === 'gif' && q > 720;
            btn.disabled = isDisabled;
            btn.title = isDisabled ? '1080p is disabled for GIF exports' : '';
            btn.classList.toggle('cs-selected', !isDisabled && q === state.quality);
        });

        if (dom.audioField) {
            const hasMultiAudio =
                state.activeMediaSource &&
                Array.isArray(state.activeMediaSource.audioStreams) &&
                state.activeMediaSource.audioStreams.length > 1;
            dom.audioField.classList.toggle('cs-hidden', state.format === 'gif' || !hasMultiAudio);
        }

        const dur = Math.max(0, state.endSec - state.startSec);
        dom.createBtn.textContent =
            (state.format === 'gif' ? 'Create GIF' : 'Create Clip') + ' (' + dur.toFixed(1) + 's)';
    }

    function renderScrubber() {
        if (!dom.track || state.duration <= 0) {
            return;
        }

        const winStart = state.windowStart;
        const winSize = Math.max(1, state.windowSize);
        const winEnd = winStart + winSize;

        // Render ruler ticks (5 evenly spaced timestamps) only when window or duration changed
        const rulerKey = winStart.toFixed(3) + '|' + winSize.toFixed(3) + '|' + state.duration.toFixed(3);
        if (uiCache.rulerKey !== rulerKey) {
            uiCache.rulerKey = rulerKey;
            dom.ruler.innerHTML = '';
            const steps = 4;
            for (let i = 0; i <= steps; i++) {
                const frac = i / steps;
                const t = winStart + frac * winSize;
                const tick = document.createElement('span');
                tick.className = 'cs-ruler-tick';
                tick.style.left = (frac * 100).toFixed(2) + '%';
                if (i === 0) {
                    tick.style.transform = 'translateX(0)';
                } else if (i === steps) {
                    tick.style.transform = 'translateX(-100%)';
                }
                tick.textContent = formatTimecode(t, false);
                dom.ruler.appendChild(tick);
            }
        }

        // Selection box position relative to visible 60s window
        if (state.endSec <= winStart || state.startSec >= winEnd) {
            dom.selection.style.visibility = 'hidden';
        } else {
            dom.selection.style.visibility = 'visible';
            const leftPct = clamp(((state.startSec - winStart) / winSize) * 100, 0, 100);
            const rightPct = clamp(((state.endSec - winStart) / winSize) * 100, 0, 100);
            const widthPct = Math.max(1.5, rightPct - leftPct);

            dom.selection.style.left = leftPct.toFixed(3) + '%';
            dom.selection.style.width = Math.min(100 - leftPct, widthPct).toFixed(3) + '%';
            dom.handleStart.style.visibility = state.startSec >= winStart - 0.05 ? 'visible' : 'hidden';
            dom.handleEnd.style.visibility = state.endSec <= winEnd + 0.05 ? 'visible' : 'hidden';
        }

        // Window shift button states
        dom.shiftLeft.disabled = winStart <= 0.01;
        dom.shiftRight.disabled = winEnd >= state.duration - 0.01;

        // Duration badge
        const dur = Math.max(0, state.endSec - state.startSec);
        dom.durationBadge.textContent = dur.toFixed(1) + 's / ' + getMaxDuration() + 's max';

        // Sync inputs (only if user isn't currently editing them)
        if (document.activeElement !== dom.startInput) {
            dom.startInput.value = formatTimecode(state.startSec, true);
        }
        if (document.activeElement !== dom.endInput) {
            dom.endInput.value = formatTimecode(state.endSec, true);
        }

        renderExportControls();
        updatePlayheadUi();
        updateLoopStatusUi();
    }

    function updatePlayheadUi() {
        if (!dom.playhead || state.duration <= 0) {
            return;
        }
        const current = getCurrentMovieTime(state.duration);
        const frac = (current - state.windowStart) / Math.max(1, state.windowSize);
        if (frac < -0.01 || frac > 1.01) {
            if (uiCache.playheadOpacity !== '0') {
                uiCache.playheadOpacity = '0';
                dom.playhead.style.opacity = '0';
            }
        } else {
            if (uiCache.playheadOpacity !== '1') {
                uiCache.playheadOpacity = '1';
                dom.playhead.style.opacity = '1';
            }
            const nextLeft = (clamp(frac, 0, 1) * 100).toFixed(3) + '%';
            if (uiCache.playheadLeft !== nextLeft) {
                uiCache.playheadLeft = nextLeft;
                dom.playhead.style.left = nextLeft;
            }
        }
    }

    function updateLoopStatusUi() {
        if (!dom.loopDot || !dom.loopText || !dom.playToggle) {
            return;
        }
        const video = getActiveVideo();
        const isPaused = !video || video.paused;
        const dotPaused = isPaused || state.inPreviewMode;
        const rangeText = formatTimecode(state.startSec, false) + ' – ' + formatTimecode(state.endSec, false);
        const nextLoopText = (isPaused ? 'Paused · ' : 'Looping · ') + rangeText;
        const nextToggleText = isPaused ? 'Play' : 'Pause';

        if (uiCache.loopDotPaused !== dotPaused) {
            uiCache.loopDotPaused = dotPaused;
            dom.loopDot.classList.toggle('cs-paused', dotPaused);
        }
        if (uiCache.loopText !== nextLoopText) {
            uiCache.loopText = nextLoopText;
            dom.loopText.textContent = nextLoopText;
        }
        if (uiCache.playToggleText !== nextToggleText) {
            uiCache.playToggleText = nextToggleText;
            dom.playToggle.textContent = nextToggleText;
        }
    }

    // -------------------------------------------------------------------------
    // Automatic Live Looping Engine
    // -------------------------------------------------------------------------
    function startLoopMonitor() {
        stopLoopMonitor();

        function tick() {
            if (!state.isOpen) {
                return;
            }

            if (state.duration > 0 && !state.inPreviewMode) {
                updatePlayheadUi();
                updateLoopStatusUi();

                const video = getActiveVideo();
                if (video && !video.paused && !video.seeking && video.readyState >= 2 && !state.isDragging) {
                    const now = performance.now();
                    const cooldownMs = playbackState.playMethod === 'DirectPlay' ? 300 : 1500;
                    if (now - state.lastLoopSeekMs > cooldownMs) {
                        const current = getCurrentMovieTime(state.duration);
                        if (current >= state.endSec - 0.08 || current < state.startSec - 0.5) {
                            state.lastLoopSeekMs = now;
                            seekMainPlayer(state.startSec, state.duration, true);
                        }
                    }
                }
            }

            state.loopRafId = requestAnimationFrame(tick);
        }

        state.loopRafId = requestAnimationFrame(tick);
    }

    function stopLoopMonitor() {
        if (state.loopRafId) {
            cancelAnimationFrame(state.loopRafId);
            state.loopRafId = null;
        }
        if (state.seekDebounceTimer) {
            clearTimeout(state.seekDebounceTimer);
            state.seekDebounceTimer = null;
        }
    }

    // -------------------------------------------------------------------------
    // Clip Creation, Progress Polling, Authenticated Blob Preview & Download
    // -------------------------------------------------------------------------
    function setRenderingUi(isRendering, stage, pct) {
        dom.progressCard.classList.toggle('cs-show', isRendering);
        dom.createBtn.classList.toggle('cs-hidden', isRendering);
        dom.createBtn.disabled = isRendering;

        if (isRendering) {
            const safeStage = stage || 'Queued…';
            const clampedPct = clamp(Math.round(pct || 0), 0, 100);
            state.activeClipStage = safeStage;
            state.activeClipProgress = clampedPct;
            dom.progressStage.textContent = safeStage;
            dom.progressPct.textContent = clampedPct + '%';
            dom.progressFill.style.width = clampedPct + '%';
        }
    }

    async function startClipCreation() {
        if (!state.itemInfo || !state.activeMediaSource) {
            return;
        }

        clearBanner();
        stopStatusPolling();
        state.isRendering = true;
        state.activeClipItemId = state.itemInfo.itemId;
        setRenderingUi(true, 'Queued…', 2);

        try {
            const payload = {
                itemId: state.itemInfo.itemId,
                mediaSourceId: state.activeMediaSource.id,
                startSeconds: Number(state.startSec.toFixed(3)),
                endSeconds: Number(state.endSec.toFixed(3)),
                format: state.format,
                quality: state.quality,
                audioStreamIndex: state.format === 'mp4' ? state.audioStreamIndex : null,
                subtitleStreamIndex: state.subtitleStreamIndex >= 0 ? state.subtitleStreamIndex : null,
                cropBlackBars: state.cropBlackBars
            };

            const job = await apiFetchJson('Clipper/Clips', {
                method: 'POST',
                body: JSON.stringify(payload)
            });

            state.activeClipId = job.clipId;
            state.activeClipItemId = state.itemInfo.itemId;
            state.isRendering = true;
            setRenderingUi(true, job.stage || 'Queued…', job.progress || 2);
            pollClipStatus(job.clipId);
        } catch (err) {
            state.isRendering = false;
            state.activeClipId = null;
            state.activeClipItemId = null;
            setRenderingUi(false);
            showBanner('error', err.message || 'Could not start clip render.');
        }
    }

    function stopStatusPolling() {
        if (state.pollTimer) {
            clearTimeout(state.pollTimer);
            state.pollTimer = null;
        }
    }

    function pollClipStatus(clipId) {
        stopStatusPolling();

        async function step() {
            if (!state.isOpen || state.activeClipId !== clipId) {
                return;
            }

            try {
                const status = await apiFetchJson('Clipper/Clips/' + encodeURIComponent(clipId) + '/Status');
                if (!state.isOpen || state.activeClipId !== clipId) {
                    return;
                }

                setRenderingUi(true, status.stage, status.progress);

                if (status.status === 'Completed') {
                    await loadAuthenticatedPreview(status);
                    return;
                }

                if (status.status === 'Failed' || status.status === 'Cancelled') {
                    state.activeClipId = null;
                    state.activeClipItemId = null;
                    state.isRendering = false;
                    setRenderingUi(false);
                    if (status.status === 'Failed') {
                        showBanner('error', status.errorMessage || 'Clip rendering failed.');
                    }
                    return;
                }

                state.pollTimer = setTimeout(step, 450);
            } catch (err) {
                state.activeClipId = null;
                state.activeClipItemId = null;
                state.isRendering = false;
                setRenderingUi(false);
                if (!err || err.status !== 404) {
                    showBanner('error', (err && err.message) || 'Lost connection while polling clip status.');
                }
            }
        }

        state.pollTimer = setTimeout(step, 300);
    }

    async function loadAuthenticatedPreview(statusDto) {
        setRenderingUi(true, 'Loading secure preview…', 99);

        try {
            // Fetch rendered file with Jellyfin's authenticated token into a local browser Blob
            const blob = await apiFetchBlob('Clipper/Clips/' + encodeURIComponent(statusDto.clipId) + '/Download');
            if (!state.isOpen) {
                return;
            }

            revokePreviewBlob();
            state.previewBlobUrl = URL.createObjectURL(blob);
            state.previewFileName = statusDto.downloadFileName || ('clip.' + (statusDto.format || 'mp4'));
            state.inPreviewMode = true;
            state.isRendering = false;

            // Pause Jellyfin's main video so audio doesn't overlap with the preview
            const mainVideo = getActiveVideo();
            state.wasPlayingBeforePreview = Boolean(mainVideo && !mainVideo.paused);
            if (mainVideo && !mainVideo.paused) {
                mainVideo.pause();
            }

            dom.previewWrap.innerHTML = '';
            if (statusDto.format === 'gif') {
                const img = document.createElement('img');
                img.className = 'cs-preview-img';
                img.src = state.previewBlobUrl;
                img.alt = state.previewFileName;
                dom.previewWrap.appendChild(img);
            } else {
                const vid = document.createElement('video');
                vid.className = 'cs-preview-video';
                vid.src = state.previewBlobUrl;
                vid.controls = true;
                vid.autoplay = true;
                vid.loop = true;
                vid.playsInline = true;
                dom.previewWrap.appendChild(vid);
            }

            dom.previewFilename.textContent = state.previewFileName;
            dom.previewSize.textContent = formatBytes(statusDto.fileSizeBytes || blob.size);

            setRenderingUi(false);
            dom.editorView.classList.add('cs-hidden');
            dom.previewCard.classList.add('cs-show');
        } catch (err) {
            state.isRendering = false;
            setRenderingUi(false);
            showBanner('error', err.message || 'Could not load clip preview.');
        }
    }

    function triggerBlobDownload() {
        if (!state.previewBlobUrl) {
            return;
        }
        const a = document.createElement('a');
        a.href = state.previewBlobUrl;
        a.download = state.previewFileName || 'clip.mp4';
        a.style.display = 'none';
        document.body.appendChild(a);
        a.click();
        setTimeout(function () {
            a.remove();
        }, 100);
    }

    async function cancelActiveClip() {
        const clipId = state.activeClipId;
        stopStatusPolling();
        state.activeClipId = null;
        state.activeClipItemId = null;
        state.isRendering = false;
        state.activeClipStage = '';
        state.activeClipProgress = 0;
        if (dom.progressCard && dom.createBtn) {
            setRenderingUi(false);
        }

        if (clipId) {
            try {
                await apiFetchJson('Clipper/Clips/' + encodeURIComponent(clipId), { method: 'DELETE' });
            } catch (_) {
                // Ignore best-effort cancel errors.
            }
        }
    }

    function revokePreviewBlob() {
        if (dom.previewWrap) {
            dom.previewWrap.innerHTML = '';
        }
        if (state.previewBlobUrl) {
            URL.revokeObjectURL(state.previewBlobUrl);
            state.previewBlobUrl = null;
        }
    }

    function exitPreviewMode() {
        revokePreviewBlob();
        state.inPreviewMode = false;
        state.activeClipId = null;
        state.activeClipItemId = null;
        state.isRendering = false;
        dom.previewCard.classList.remove('cs-show');
        dom.editorView.classList.remove('cs-hidden');

        if (state.wasPlayingBeforePreview) {
            const mainVideo = getActiveVideo();
            if (mainVideo) {
                seekMainPlayer(state.startSec, state.duration, true);
                mainVideo.play().catch(function () {});
            }
        }
        updateLoopStatusUi();
    }

    // -------------------------------------------------------------------------
    // Open / Close Lifecycle
    // -------------------------------------------------------------------------
    function populateTracks(mediaSource) {
        // Subtitles dropdown (auto-defaults to currently active Jellyfin subtitle track, or Off)
        dom.subSelect.innerHTML = '';
        const offOpt = document.createElement('option');
        offOpt.value = '-1';
        offOpt.textContent = 'Off';
        dom.subSelect.appendChild(offOpt);

        const subs = (mediaSource && mediaSource.subtitleStreams) || [];
        let matchedActiveSub = false;

        subs.forEach(function (sub) {
            const opt = document.createElement('option');
            opt.value = String(sub.index);
            const tag = sub.isImageSubtitle ? ' (Image)' : (sub.isExternal ? ' (External)' : '');
            opt.textContent = sub.displayTitle + tag + (sub.canBurnIn ? '' : ' — unsupported');
            opt.disabled = !sub.canBurnIn;
            if (sub.canBurnIn && playbackState.subtitleStreamIndex === sub.index) {
                opt.selected = true;
                matchedActiveSub = true;
            }
            dom.subSelect.appendChild(opt);
        });

        state.subtitleStreamIndex = matchedActiveSub ? playbackState.subtitleStreamIndex : -1;
        dom.subSelect.value = String(state.subtitleStreamIndex);

        // Audio tracks dropdown
        dom.audioSelect.innerHTML = '';
        const audios = (mediaSource && mediaSource.audioStreams) || [];
        let matchedAudio = null;

        audios.forEach(function (aud) {
            const opt = document.createElement('option');
            opt.value = String(aud.index);
            opt.textContent = aud.displayTitle;
            if (playbackState.audioStreamIndex === aud.index) {
                matchedAudio = aud.index;
            } else if (matchedAudio === null && aud.isDefault) {
                matchedAudio = aud.index;
            }
            dom.audioSelect.appendChild(opt);
        });

        if (matchedAudio === null && audios.length > 0) {
            matchedAudio = audios[0].index;
        }
        state.audioStreamIndex = matchedAudio;
        if (matchedAudio !== null) {
            dom.audioSelect.value = String(matchedAudio);
        }
    }

    async function openDrawer() {
        buildDrawerDom();

        state.isOpen = true;
        state.inPreviewMode = false;
        clearBanner();
        revokePreviewBlob();
        setRenderingUi(false);

        dom.previewCard.classList.remove('cs-show');
        dom.editorView.classList.add('cs-hidden');
        dom.loading.classList.add('cs-show');
        dom.drawer.classList.add('cs-open');
        dom.drawer.focus({ preventScroll: true });
        updateOsdButtonActiveState(true);

        try {
            const itemId = await resolveCurrentItemId();
            if (!itemId) {
                throw new Error('Unable to detect the active Jellyfin media item. Start video playback first.');
            }

            const info = await apiFetchJson('Clipper/Items/' + encodeURIComponent(itemId) + '/Info');
            if (!state.isOpen) {
                return;
            }

            state.itemInfo = info;

            const sources = info.mediaSources || [];
            const activeSource =
                sources.find(function (ms) {
                    return playbackState.mediaSourceId && ms.id === playbackState.mediaSourceId;
                }) ||
                sources.find(function (ms) {
                    return ms.id === info.defaultMediaSourceId;
                }) ||
                sources[0];

            if (!activeSource || !activeSource.isLocalFile) {
                throw new Error('This media item is not backed by a local clippable file.');
            }

            state.activeMediaSource = activeSource;

            const video = getActiveVideo();
            const fallbackVideoDur = video && Number.isFinite(video.duration) ? video.duration : 0;
            state.duration = activeSource.durationSeconds || info.durationSeconds || fallbackVideoDur;

            if (!state.duration || state.duration < 1) {
                throw new Error('Could not determine video duration.');
            }

            // Header title
            if (info.seriesName) {
                const epLabel =
                    info.seasonNumber != null && info.episodeNumber != null
                        ? 'S' + String(info.seasonNumber).padStart(2, '0') + 'E' + String(info.episodeNumber).padStart(2, '0') + ' · '
                        : '';
                dom.title.textContent = info.seriesName;
                dom.subtitle.textContent = epLabel + info.title;
            } else {
                dom.title.textContent = info.title || 'Create Clip';
                dom.subtitle.textContent = info.productionYear ? String(info.productionYear) : 'YouTube-style clip editor';
            }

            // Default selection: 15s around current timestamp [T - 10s, T + 5s], clamped cleanly
            const currentTime = getCurrentMovieTime(state.duration);
            const maxDur = getMaxDuration();
            const defaultLen = Math.min(15, maxDur, state.duration);
            let start = clamp(currentTime - 10, 0, Math.max(0, state.duration - defaultLen));
            let end = clamp(start + defaultLen, Math.min(state.duration, start + getMinDuration()), state.duration);

            state.startSec = Number(start.toFixed(2));
            state.endSec = Number(end.toFixed(2));
            state.windowSize = Math.min(60, state.duration);
            const midpoint = (state.startSec + state.endSec) / 2;
            state.windowStart = clamp(midpoint - state.windowSize / 2, 0, Math.max(0, state.duration - state.windowSize));

            populateTracks(activeSource);

            const allowCrop = !info.limits || info.limits.enableAutoCrop !== false;
            dom.cropRow.classList.toggle('cs-hidden', !allowCrop);
            if (!allowCrop) {
                state.cropBlackBars = false;
                dom.cropToggle.checked = false;
            }

            dom.loading.classList.remove('cs-show');
            dom.editorView.classList.remove('cs-hidden');
            renderScrubber();

            // Resume tracking an in-flight render for the same item, or cancel a stale render for a different item
            if (state.activeClipId && state.isRendering) {
                if (normalizeItemId(state.activeClipItemId) === normalizeItemId(info.itemId)) {
                    setRenderingUi(true, state.activeClipStage || 'Rendering…', state.activeClipProgress || 5);
                    pollClipStatus(state.activeClipId);
                } else {
                    void cancelActiveClip();
                }
            }

            // Seek to clip start and begin automatic live loop
            state.lastLoopSeekMs = performance.now();
            seekMainPlayer(state.startSec, state.duration, true);
            startLoopMonitor();
        } catch (err) {
            dom.loading.classList.remove('cs-show');
            showBanner('error', err.message || 'Unable to load clipper metadata.');
        }
    }

    function closeDrawer(cancelInFlight) {
        const shouldCancel = cancelInFlight === true;
        if (!state.isOpen) {
            if (shouldCancel && state.activeClipId && state.isRendering) {
                void cancelActiveClip();
            }
            return;
        }
        state.isOpen = false;
        state.inPreviewMode = false;

        stopLoopMonitor();
        stopStatusPolling();
        revokePreviewBlob();

        if (shouldCancel && state.activeClipId && state.isRendering) {
            void cancelActiveClip();
        } else if (!state.isRendering) {
            state.activeClipId = null;
            state.activeClipItemId = null;
        }

        if (dom.drawer) {
            dom.drawer.classList.remove('cs-open');
        }
        updateOsdButtonActiveState(false);
    }

    function toggleDrawer() {
        if (state.isOpen) {
            closeDrawer();
        } else {
            openDrawer();
        }
    }

    function updateOsdButtonActiveState(active) {
        document.querySelectorAll('.cs-osd-btn').forEach(function (btn) {
            btn.classList.toggle('cs-active', active);
        });
    }

    // -------------------------------------------------------------------------
    // Native OSD Button Injection & Global Shortcuts
    // -------------------------------------------------------------------------
    function findOsdButtonBars() {
        const bars = new Set();

        const directSelectors = [
            '.videoOsdBottom .buttons',
            '.videoOsdBottom-buttons',
            '.videoOsd .buttons'
        ];

        directSelectors.forEach(function (sel) {
            document.querySelectorAll(sel).forEach(function (el) {
                bars.add(el);
            });
        });

        // Fallback: locate native video player control buttons and target their parent container
        const anchorSelectors = [
            '.videoOsdBottom .btnVideoOsdSettings',
            '.videoOsdBottom .btnFullscreen',
            '.videoOsdBottom .btnSubtitles',
            '.videoOsdBottom .btnAudio',
            '.videoOsdBottom .btnPip',
            '.videoOsd .btnVideoOsdSettings',
            '.videoOsd .btnFullscreen'
        ];

        anchorSelectors.forEach(function (sel) {
            document.querySelectorAll(sel).forEach(function (anchorEl) {
                if (anchorEl.parentElement) {
                    bars.add(anchorEl.parentElement);
                }
            });
        });

        return Array.from(bars);
    }

    function createOsdButtonElement() {
        let btn;
        try {
            btn = document.createElement('button', { is: 'paper-icon-button-light' });
        } catch (_) {
            btn = document.createElement('button');
        }
        btn.type = 'button';
        btn.setAttribute('is', 'paper-icon-button-light');
        btn.className = 'autoSize paper-icon-button-light cs-osd-btn';
        btn.title = 'Create Clip (Shift+C)';
        btn.setAttribute('aria-label', 'Create Clip');
        btn.innerHTML = SCISSORS_SVG;
        if (state.isOpen) {
            btn.classList.add('cs-active');
        }

        btn.addEventListener('click', function (e) {
            e.preventDefault();
            e.stopPropagation();
            toggleDrawer();
        });

        return btn;
    }

    function injectOsdButton() {
        const buttonBars = findOsdButtonBars();
        if (!buttonBars.length) {
            // Auto-close drawer and cancel any orphaned render if user navigated away from video player
            if (!getActiveVideo()) {
                if (state.isOpen) {
                    closeDrawer(true);
                } else if (state.activeClipId && state.isRendering) {
                    void cancelActiveClip();
                }
            }
            return;
        }

        buttonBars.forEach(function (buttonBar) {
            if (buttonBar.querySelector('.cs-osd-btn')) {
                return;
            }

            const btn = createOsdButtonElement();

            // Insert right before Settings / Fullscreen buttons if present, otherwise append cleanly
            const anchor =
                buttonBar.querySelector('.btnVideoOsdSettings') ||
                buttonBar.querySelector('.btnFullscreen') ||
                null;

            if (anchor && anchor.parentNode === buttonBar) {
                buttonBar.insertBefore(btn, anchor);
            } else {
                buttonBar.appendChild(btn);
            }
        });
    }

    function isEditableElement(el) {
        if (!el) {
            return false;
        }
        const tag = (el.tagName || '').toUpperCase();
        return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || el.isContentEditable;
    }

    window.addEventListener('keydown', function (e) {
        if (state.isOpen && e.key === 'Escape') {
            e.preventDefault();
            e.stopPropagation();
            closeDrawer();
            return;
        }

        if (e.shiftKey && !e.ctrlKey && !e.altKey && !e.metaKey && (e.key === 'C' || e.key === 'c')) {
            if (isEditableElement(document.activeElement)) {
                return;
            }
            if (!getActiveVideo() && !findOsdButtonBars().length) {
                return;
            }
            e.preventDefault();
            e.stopPropagation();
            toggleDrawer();
        }
    }, true);

    // Observe SPA DOM transitions to inject the scissors button whenever Jellyfin opens the video OSD
    let injectScheduled = false;
    function scheduleInject() {
        if (injectScheduled) {
            return;
        }
        injectScheduled = true;
        requestAnimationFrame(function () {
            injectScheduled = false;
            injectOsdButton();
        });
    }

    const observer = new MutationObserver(function (mutations) {
        const drawerEl = dom.drawer || document.getElementById('cs-drawer');
        for (let i = 0; i < mutations.length; i++) {
            const target = mutations[i].target;
            if (drawerEl && target && (target === drawerEl || drawerEl.contains(target))) {
                continue;
            }
            scheduleInject();
            return;
        }
    });
    function startObserving() {
        if (document.body) {
            observer.observe(document.body, { childList: true, subtree: true });
            injectOsdButton();
        }
    }

    window.addEventListener('hashchange', scheduleInject);
    document.addEventListener('viewshow', scheduleInject);
    document.addEventListener('pageshow', scheduleInject);

    // Lightweight safety check while a video element is present in case async OSD controls mount without childList mutations
    setInterval(function () {
        if (getActiveVideo() || document.querySelector('.videoOsdBottom')) {
            injectOsdButton();
        }
    }, 1500);

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', startObserving);
    } else {
        startObserving();
    }
})();
