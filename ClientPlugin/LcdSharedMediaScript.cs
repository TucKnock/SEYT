namespace ELD.LcdYouTube
{
    internal static class LcdSharedMediaScript
    {
        public const string Guard = "globalThis.__eldLcdSharedMedia";

        public const string Install = @"
(() => {
    if (window !== window.top) return;
    const play = 1, seek = 2;
    const youtube = ['www.youtube.com', 'youtube.com', 'm.youtube.com'].includes(location.hostname);
    let inputUntil = 0, gestureUntil = 0, gesture = 0, ignoreUntil = 0, settleUntil = 0;
    let flags = 0, selected = '', blocked = false, lastAttempt = -1000, previous = null;
    let pendingPlay = false, resetRate = false, youtubeAttempt = 0;
    let fullscreenUntil = 0, fullscreenSource = '', fullscreenBefore = false;
    const observedVideos = new WeakMap();
    const endedKey = '__eldLastNativeVideoEnd';
    let endedId = '', endedEpoch = '', endedAt = 0, observingId = '', observingEpoch = '';
    document.addEventListener('ended', event => {
        const video = event.target;
        if (youtube && event.isTrusted && video.ended && observedVideos.has(video) &&
            !video.closest('.ad-showing, .ad-interrupting')) {
            [endedId, endedEpoch] = observedVideos.get(video);
            endedAt = Date.now();
            // Same-origin full navigation destroys this document before the host's next sample.
            try { sessionStorage.setItem(endedKey, JSON.stringify([endedId, endedEpoch, endedAt])); } catch (_) {}
        }
    }, true);

    function player() {
        if (youtube) {
            const id = location.pathname === '/watch' && new URLSearchParams(location.search).get('v');
            const root = id && document.getElementById('movie_player');
            if (!root || root.classList.contains('ad-showing') || root.classList.contains('ad-interrupting') ||
                root.classList.contains('ytp-live')) return null;
            const details = typeof root.getVideoData === 'function' && root.getVideoData();
            if (!details || details.video_id !== id || details.isLive || details.isLiveContent) return null;
        const video = root.querySelector('video.html5-main-video');
        if (video && id === observingId) observedVideos.set(video, [id, observingEpoch]);
        return video;
        }
        if (location.protocol !== 'https:' || !/\.(mp4|webm)$/i.test(location.pathname) ||
            !document.contentType.startsWith('video/')) return null;
        return document.querySelector('video');
    }

    function find() {
        const video = player();
        if (!video || video === previous) return video;
        previous = video;
        blocked = false;
        pendingPlay = false;
        lastAttempt = -1000;
        youtubeAttempt = 0;
        return video;
    }

    function mark(mask, now) {
        // A new explicit control gesture supersedes a correction already sent to the player.
        ignoreUntil = 0;
        if (now > gestureUntil) gesture = 0;
        gesture |= mask;
        gestureUntil = now + 800;
    }

    function fullscreenMediaKey() {
        return youtube ? new URLSearchParams(location.search).get('v') : location.href;
    }

    function markFullscreen(now) {
        const source = fullscreenMediaKey();
        if (now > fullscreenUntil || source !== fullscreenSource) {
            fullscreenSource = source;
            fullscreenBefore = !!document.fullscreenElement;
        }
        fullscreenUntil = now + 1200;
    }

    function consentVisible() {
        if (location.protocol !== 'https:') return false;
        if (location.hostname === 'consent.youtube.com') return !!document.querySelector('form');
        if (!youtube) return false;
        const modal = document.querySelector('ytd-consent-bump-v2-lightbox tp-yt-paper-dialog, ytd-consent-bump-v2-lightbox[visible]');
        if (!modal || modal.hidden || modal.getAttribute('aria-hidden') === 'true') return false;
        const box = modal.getBoundingClientRect();
        return box.width > 0 && box.height > 0 && getComputedStyle(modal).visibility !== 'hidden';
    }

    for (const type of ['pointerdown', 'pointerup', 'click', 'dblclick', 'keydown']) {
        document.addEventListener(type, event => {
            const now = performance.now();
            if (!event.isTrusted || now > inputUntil) return;
            const element = event.target instanceof Element && event.target;
            if (!element || (type !== 'keydown' && event.button !== 0)) return;
            if (type === 'click' || (type === 'keydown' && event.key === 'Enter')) {
                const link = element.closest('a[href]');
                if (link) selected = link.href;
            }
            const video = player();
            if (!video) return;
            if (!youtube) {
                if (element === video) mark(play | seek, now);
                return;
            }
            if (type === 'keydown') {
                if (event.altKey || event.ctrlKey || event.metaKey ||
                    element.closest('input, textarea, select, [contenteditable=true], [role=textbox]')) return;
                const key = event.key.toLowerCase();
                if (key === 'k' || key === ' ' || key === 'enter' && element.closest('.ytp-play-button')) mark(play, now);
                if (/^(j|l|arrowleft|arrowright|home|end|[0-9])$/.test(key)) mark(seek, now);
                if (key === 'f' || (key === 'enter' || key === ' ') && element.closest('.ytp-fullscreen-button'))
                    markFullscreen(now);
            } else if (element.closest('.ytp-fullscreen-button') || type === 'dblclick' && element === video)
                markFullscreen(now);
            else if (element.closest('.ytp-progress-bar-container, .ytp-progress-bar')) mark(seek, now);
            else if (element === video || element.closest('.ytp-play-button, .ytp-large-play-button')) mark(play, now);
        }, true);
    }

    for (const type of ['play', 'pause', 'seeking', 'ratechange']) {
        document.addEventListener(type, event => {
            const video = player();
            if (!video || event.target !== video) return;
            if (type === 'ratechange') {
                if (resetRate && video.playbackRate !== 1) {
                    const root = youtube && video.closest('#movie_player');
                    if (root) root.setPlaybackRate(1);
                    else video.playbackRate = 1;
                }
                return;
            }
            if (type === 'play') blocked = false;
            const now = performance.now();
            if (now < ignoreUntil || now > gestureUntil || video.ended) return;
            if (type === 'seeking') flags |= gesture & seek;
            else flags |= gesture & play;
            if (flags) settleUntil = now + 95;
        }, true);
    }

    Object.defineProperty(globalThis, '__eldLcdSharedMedia', { value: Object.freeze({
        observe(id, epoch) { observingId = id; observingEpoch = epoch; return true; },
        retryPlay() { blocked = false; lastAttempt = -1000; youtubeAttempt = 0; },
        consumeEnded(id, epoch) {
            if (!endedId) {
                try { [endedId, endedEpoch, endedAt] = JSON.parse(sessionStorage.getItem(endedKey)) || ['', '', 0]; } catch (_) {}
            }
            if (id !== endedId || epoch !== endedEpoch || Date.now() - endedAt > 120000) return false;
            endedId = '';
            try { sessionStorage.removeItem(endedKey); } catch (_) {}
            return true;
        },
        arm(x, y, key) {
            const now = performance.now();
            inputUntil = now + 350;
            if (youtube && key === 'f' && player() &&
                !document.activeElement?.closest('input, textarea, select, [contenteditable=true], [role=textbox]'))
                markFullscreen(now);
            // Chromium's standalone media controls can consume the event inside their UA shadow root.
            const video = !youtube && player();
            if (!video) return;
            const area = video.getBoundingClientRect();
            const overVideo = x >= area.left && x <= area.right && y >= area.top && y <= area.bottom;
            if (overVideo ||
                key && /^([jkl 0-9]|ArrowLeft|ArrowRight|Home|End|Enter)$/.test(key)) mark(play | seek, now);
            if (overVideo || key === 'f' || key === 'Enter' || key === ' ') markFullscreen(now);
        },
        read() {
            const now = performance.now();
            const video = find();
            const ready = video && video.readyState >= 1 && Number.isFinite(video.duration) &&
                video.duration > 0 && Number.isFinite(video.currentTime);
            const evidence = ready && !video.seeking && now >= settleUntil ? flags : 0;
            if (evidence) flags = 0;
            if (now > gestureUntil + 3000) flags = 0;
            let link = '';
            try { link = encodeURIComponent(selected.slice(0, 2048)); } catch (_) {}
            selected = '';
            const isFullscreen = !!document.fullscreenElement;
            const fullscreenChanged = video && now <= fullscreenUntil && fullscreenSource === fullscreenMediaKey() &&
                isFullscreen !== fullscreenBefore;
            if (fullscreenChanged) fullscreenUntil = 0;
            const fullscreenAction = fullscreenChanged ? Number(isFullscreen) : -1;
            if (youtubeAttempt && video && now >= youtubeAttempt) {
                youtubeAttempt = 0;
                const state = video.closest('#movie_player')?.getPlayerState();
                blocked = video.paused && (state === -1 || state === 2 || state === 5);
            }
            return [link, ready ? 1 : 0, ready ? video.currentTime : 0, ready ? video.duration : 0,
                ready && !video.paused && !video.ended ? 1 : 0, evidence,
                ready && video.readyState >= 2 && !video.seeking ? 1 : 0, video && blocked ? 1 : 0, video ? 1 : 0,
                flags ? 1 : 0, consentVisible() ? 1 : 0, fullscreenAction,
                video && (video.ended || youtube && video.closest('#movie_player')?.getPlayerState?.() === 0) ? 1 : 0].join('|');
        },
        apply(position, playing, move, userActivated) {
            const video = find();
            if (!video) return;
            const root = youtube && video.closest('#movie_player');
            const now = performance.now();
            resetRate = true;
            if (video.playbackRate !== 1) {
                if (root) root.setPlaybackRate(1);
                else video.playbackRate = 1;
            }
            if (move && video.readyState >= 1) {
                flags = gesture = 0;
                ignoreUntil = now + 400;
                const target = Math.min(video.duration, Math.max(0, position));
                try {
                    if (root) root.seekTo(target, true);
                    else video.currentTime = target;
                } catch (_) {}
            }
            if (!playing) {
                blocked = false;
                youtubeAttempt = 0;
                if (!video.paused) {
                    flags = gesture = 0;
                    ignoreUntil = now + 400;
                    if (root) root.pauseVideo();
                    else video.pause();
                }
            } else if (video.paused && (userActivated || !blocked && !pendingPlay && !youtubeAttempt && now >= lastAttempt + 750)) {
                flags = gesture = 0;
                ignoreUntil = now + 400;
                lastAttempt = now;
                if (root) {
                    root.playVideo();
                    youtubeAttempt = now + 1000;
                } else {
                    pendingPlay = true;
                    video.play().then(() => { blocked = false; }, error => {
                        blocked = error && error.name === 'NotAllowedError';
                    }).finally(() => { pendingPlay = false; });
                }
            }
        },
        fullscreen(enabled) {
            fullscreenUntil = 0;
            if (!enabled) {
                if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
                return;
            }
            const video = find();
            const target = youtube && video ? video.closest('#movie_player') : video;
            if (target && !document.fullscreenElement) target.requestFullscreen().catch(() => {});
        },
        resetInput() {
            selected = '';
            flags = gesture = 0;
            inputUntil = gestureUntil = 0;
            fullscreenUntil = 0;
        }
    }) });
})();";
    }
}
