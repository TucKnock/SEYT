// Installed before page scripts, separately in every top-level and embedded document.
(() => {
    'use strict';
    const key = '__eldLcdOutputGain';
    if (Object.hasOwn(globalThis, key)) return;
    let gain = 0;
    const media = new WeakMap();
    const sinks = new WeakMap();
    // Audio elements can be detached (new Audio()) and frames can navigate repeatedly.
    const targets = new Set();
    const cleanup = new FinalizationRegistry(ref => targets.delete(ref));
    function track(value) {
        const ref = new WeakRef(value);
        targets.add(ref);
        cleanup.register(value, ref);
    }

    const proto = HTMLMediaElement.prototype;
    const volume = Object.getOwnPropertyDescriptor(proto, 'volume');
    function write(element, state) {
        // A media element connected to a Web Audio graph gets its attenuation at the graph output.
        state.applied = state.volume * (state.routed ? 1 : gain);
        if (volume.get.call(element) !== state.applied) volume.set.call(element, state.applied);
    }
    function observe(element) {
        let state = media.get(element);
        if (!state) {
            state = { volume: volume.get.call(element), routed: false };
            media.set(element, state);
            track(element);
            write(element, state);
        }
        return state;
    }
    Object.defineProperty(proto, 'volume', {
        configurable: volume.configurable,
        enumerable: volume.enumerable,
        get() { return observe(this).volume; },
        set(value) {
            const level = Number(value);
            // Let Chromium report the native exception for invalid input.
            if (!(level >= 0 && level <= 1)) return volume.set.call(this, level);
            const state = observe(this);
            state.volume = level;
            write(this, state);
        }
    });
    const play = proto.play;
    proto.play = function (...args) {
        observe(this);
        return play.apply(this, args);
    };
    function adjustNativeControl(e) {
        const state = media.get(e.target);
        if (!state) return;
        // Chromium's native controls change the backing value directly.
        const raw = volume.get.call(e.target);
        if (Math.abs(raw - state.applied) > 0.000001) {
            state.volume = raw;
            write(e.target, state);
        }
    }
    function watchMedia(root) {
        root.addEventListener('play', e => {
            if (e.target instanceof HTMLMediaElement) observe(e.target);
        }, true);
        root.addEventListener('volumechange', adjustNativeControl, true);
    }
    watchMedia(document);
    const attachShadow = Element.prototype.attachShadow;
    Element.prototype.attachShadow = function (...args) {
        const root = attachShadow.apply(this, args);
        watchMedia(root);
        return root;
    };

    const connect = AudioNode.prototype.connect;
    const disconnect = AudioNode.prototype.disconnect;
    const createGain = BaseAudioContext.prototype.createGain;
    function output(context) {
        let node = sinks.get(context);
        if (!node) {
            node = createGain.call(context);
            node.channelCount = context.destination.channelCount;
            node.gain.value = gain;
            connect.call(node, context.destination);
            sinks.set(context, node);
            track(node);
        }
        return node;
    }
    // Keep each site's audio graph intact and scale only its final live output.
    // Offline rendering and recording to a MediaStreamDestination retain their source levels.
    AudioNode.prototype.connect = function (destination, ...ports) {
        if (!(this.context instanceof AudioContext) || destination !== this.context.destination)
            return connect.call(this, destination, ...ports);
        connect.call(this, output(this.context), ...ports);
        return destination;
    };
    AudioNode.prototype.disconnect = function (...args) {
        if (args[0] === this.context.destination && sinks.has(this.context)) args[0] = sinks.get(this.context);
        return disconnect.apply(this, args);
    };
    function routed(node) {
        const state = observe(node.mediaElement);
        state.routed = true;
        write(node.mediaElement, state);
        return node;
    }
    const createSource = AudioContext.prototype.createMediaElementSource;
    AudioContext.prototype.createMediaElementSource = function (...args) {
        return routed(createSource.apply(this, args));
    };
    if (globalThis.MediaElementAudioSourceNode) {
        globalThis.MediaElementAudioSourceNode = new Proxy(MediaElementAudioSourceNode, {
            construct(target, args, newTarget) { return routed(Reflect.construct(target, args, newTarget)); }
        });
    }

    // The host samples only while the matching physical woofer is close. Analyser
    // branches have no destination, so they cannot double or replace the site's sound.
    const taps = new Map();
    const rejected = new WeakMap();
    // Both waveform windows cover 160 ms. Keep Classic's 600 Hz format and use
    // 1 kHz for the wider Studio woofer. Upper bands only need an RMS envelope.
    const bassWave = new Float32Array(96);
    const studioWave = new Float32Array(160);
    const bassPacket = new Uint8Array(1 + bassWave.length);
    const studioPacket = new Uint8Array(4 + bassWave.length + studioWave.length);
    // The 13 columns share one FFT per audible input. Bands in Hz from amber to cyan.
    const spectrumEdges = [34, 64, 99, 151, 230, 350, 532, 810, 1230, 1870, 2840, 4310, 6550, 16000];
    const spectrumPacket = new Uint8Array(studioPacket.length + 13);
    let meterContext;
    function release(item, tap) {
        if (tap.connected) disconnect.call(tap.source, tap.firstFilter);
        if (tap.stream) {
            tap.stream.onaddtrack = null;
            for (const track of tap.stream.getTracks()) track.stop();
        }
        taps.delete(item);
    }

    function filter(source, type, hz, q = -3.0103) {
        const node = source.context.createBiquadFilter();
        node.type = type;
        node.frequency.value = hz;
        node.Q.value = q; // Web Audio expresses low/high-pass Q in dB.
        connect.call(source, node);
        return node;
    }

    function analyser(source, seconds, rate) {
        const node = source.context.createAnalyser();
        node.fftSize = Math.min(32768, 2 ** Math.ceil(Math.log2(source.context.sampleRate * seconds)));
        connect.call(source, node);
        return {node, pcm: new Float32Array(node.fftSize), stride: source.context.sampleRate / rate};
    }

    function addStudio(tap) {
        // Two cascaded 2nd-order Butterworth sections per side: a 4th-order
        // Linkwitz-Riley crossover. All branches terminate at analysis nodes.
        const branch = (input, type, hz) => filter(filter(input, type, hz), type, hz);
        const lowStart = filter(tap.firstFilter, 'lowpass', 300);
        const midStart = filter(tap.firstFilter, 'highpass', 300);
        const upper = filter(midStart, 'highpass', 300);
        return {
            lowStart, midStart,
            bass: analyser(filter(lowStart, 'lowpass', 300), .16, 1000),
            mid: analyser(branch(upper, 'lowpass', 2800), .05, 1),
            treble: analyser(branch(upper, 'highpass', 2800), .05, 1)
        };
    }

    function removeStudio(tap) {
        disconnect.call(tap.firstFilter, tap.studio.lowStart);
        disconnect.call(tap.firstFilter, tap.studio.midStart);
        tap.studio = null;
    }

    function addSpectrum(tap, volume) {
        let meter = tap.spectrum;
        if (!meter) {
            const node = tap.source.context.createAnalyser();
            node.fftSize = 4096;
            node.smoothingTimeConstant = .22;
            node.minDecibels = -62;
            node.maxDecibels = -8;
            connect.call(tap.firstFilter, node);
            const bins = node.frequencyBinCount;
            const step = node.context.sampleRate / node.fftSize;
            meter = tap.spectrum = {node, bins: new Uint8Array(bins),
                edges: spectrumEdges.map(hz => Math.min(bins, Math.max(1, Math.ceil(hz / step))))};
        }
        meter.node.getByteFrequencyData(meter.bins);
        const gainDb = 20 * Math.log10(volume) * 255 / 54;
        for (let band = 0; band < 13; band++) {
            let peak = 0;
            for (let i = meter.edges[band]; i < meter.edges[band + 1]; i++)
                peak = Math.max(peak, meter.bins[i]);
            if (peak === 0) continue;
            const offset = studioPacket.length + band;
            spectrumPacket[offset] = Math.max(spectrumPacket[offset], Math.min(255, Math.max(0, Math.round(peak + gainDb))));
        }
    }

    function addWave(band, wave, volume) {
        band.node.getFloatTimeDomainData(band.pcm);
        for (let i = 0; i < wave.length; i++) {
            const index = band.pcm.length - 1 - Math.round((wave.length - 1 - i) * band.stride);
            if (index >= 0) wave[i] += volume * band.pcm[index];
        }
    }

    function meanPower(band) {
        band.node.getFloatTimeDomainData(band.pcm);
        let power = 0;
        for (const sample of band.pcm) power += sample * sample;
        return power / band.pcm.length;
    }

    // The animation calibration can exceed unity on loud masters. Leave the low
    // range linear, then ease towards full excursion without chopping the peaks.
    function studioPeak(amplitude) {
        return amplitude <= .7 ? amplitude : 1 - .3 / (1 + (amplitude - .7) / .3);
    }

    function peakByte(power, studio) {
        const amplitude = Math.sqrt(2 * power);
        return Math.round(255 * (studio ? studioPeak(amplitude) : Math.min(1, amplitude)));
    }

    function packWave(wave, packet, offset, recentCount, studio = false) {
        let power = 0;
        for (let i = 0; i < wave.length; i++) {
            const raw = wave[i];
            const sample = studio ? Math.sign(raw) * studioPeak(Math.abs(raw)) : Math.max(-1, Math.min(1, raw));
            packet[offset + i] = 128 + Math.round(127 * sample);
            if (i >= wave.length - recentCount) power += studio ? raw * raw : sample * sample;
        }
        return peakByte(power / recentCount, studio);
    }

    function makeTap(item, state) {
        const tap = {};
        try {
            if (state) {
                if (item.mediaKeys) return null;
                tap.input = item.srcObject || item.currentSrc;
                let stream = item.srcObject;
                if (!(stream instanceof MediaStream)) {
                    // Copy rendered audio without claiming the element's sole MediaElementSource.
                    stream = tap.stream = item.captureStream();
                    for (const video of stream.getVideoTracks()) video.stop();
                    stream.onaddtrack = e => { if (e.track.kind === 'video') e.track.stop(); };
                }
                const track = stream.getAudioTracks().find(t => t.readyState === 'live');
                if (!track) { release(item, tap); return null; }
                tap.track = track;
                if (!meterContext) meterContext = new AudioContext();
                if (meterContext.state === 'suspended') meterContext.resume().catch(() => {});
                tap.source = meterContext.createMediaStreamSource(new MediaStream([track]));
            } else {
                tap.source = item; // Existing site-owned graph, after its output gain.
            }
            tap.firstFilter = filter(tap.source, 'highpass', 30, -3);
            tap.connected = true;
            const classic = filter(filter(tap.firstFilter, 'lowpass', 160, -3), 'lowpass', 160, -3);
            tap.classic = analyser(classic, .16, 600);
            taps.set(item, tap);
            return tap;
        } catch (_) {
            // Inaccessible media stays on the native playback path.
            release(item, tap);
            return null;
        }
    }

    Object.defineProperty(globalThis, '__eldLcdBass', {
        value(enabled, withStudio = true, withSpectrum = false) {
            const now = performance.now();
            let audible = false;
            let midPower = 0, treblePower = 0;
            bassWave.fill(0);
            if (withStudio) studioWave.fill(0);
            if (withSpectrum) spectrumPacket.fill(0, studioPacket.length);
            for (const [item, tap] of taps) {
                if (!enabled || (tap.track && tap.track.readyState !== 'live') ||
                    (tap.track && tap.input !== (item.srcObject || item.currentSrc)) ||
                    (media.has(item) && (item.paused || item.ended || item.muted || media.get(item).routed)) ||
                    tap.source.context.state === 'closed') release(item, tap);
            }
            if (enabled) for (const ref of targets) {
                const item = ref.deref();
                if (!item) continue;
                const state = media.get(item);
                if (state ? item.paused || item.ended || item.muted || state.routed ||
                    !state.volume || item.readyState < 2 : item.context.state !== 'running') continue;
                let tap = taps.get(item);
                if (!tap && (rejected.get(item) || 0) <= now) {
                    tap = makeTap(item, state);
                    if (!tap) rejected.set(item, now + 2000);
                }
                if (!tap || tap.track?.muted) continue;
                const volume = 2 * (state ? state.volume * gain : 1);
                audible = true;
                addWave(tap.classic, bassWave, volume);
                if (withStudio) {
                    if (!tap.studio) tap.studio = addStudio(tap);
                    addWave(tap.studio.bass, studioWave, volume);
                    midPower += volume * volume * meanPower(tap.studio.mid);
                    treblePower += volume * volume * meanPower(tap.studio.treble);
                } else if (tap.studio) removeStudio(tap);
                if (withSpectrum) addSpectrum(tap, volume);
                else if (tap.spectrum) {
                    disconnect.call(tap.firstFilter, tap.spectrum.node);
                    tap.spectrum = null;
                }
            }
            if (meterContext && ![...taps.values()].some(tap => tap.track)) {
                meterContext.close().catch(() => {});
                meterContext = null;
            }
            if (!audible) return null;
            const packet = withSpectrum ? spectrumPacket : withStudio ? studioPacket : bassPacket;
            packet[0] = packWave(bassWave, packet, withStudio ? 4 : 1, 24);
            if (withStudio) {
                packet[1] = packWave(studioWave, packet, 4 + bassWave.length, 40, true);
                packet[2] = peakByte(midPower, true);
                packet[3] = peakByte(treblePower, true);
            }
            return btoa(String.fromCharCode(...packet));
        }
    });

    Object.defineProperty(globalThis, key, {
        value(level) {
            if (!Number.isFinite(level) || level < 0 || level > 1 || level === gain) return;
            gain = level;
            for (const ref of targets) {
                const item = ref.deref();
                if (!item) targets.delete(ref);
                else if (media.has(item)) write(item, media.get(item));
                else item.gain.value = level;
            }
        }
    });
})();
