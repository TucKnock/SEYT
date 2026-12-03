using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace ELD.LcdYouTube
{
    // Owned by the WebView STA. Each document mixes its own HTML media and Web Audio output.
    internal sealed class LcdBrowserAudio
    {
        readonly CoreWebView2 browser;
        readonly HashSet<CoreWebView2Frame> frames = new HashSet<CoreWebView2Frame>();
        readonly Dictionary<CoreWebView2Frame, LcdBassChannel> frameBass = new Dictionary<CoreWebView2Frame, LcdBassChannel>();
        readonly LcdBassChannel mainBass;
        readonly byte[] spectrumScratch = new byte[LcdBassWave.SpectrumBands];
        public bool SpectrumRequested { get; set; }
        public byte[] Spectrum { get; private set; }
        public LcdBassWave BassWave { get; private set; }
        public LcdBassWave StudioBassWave { get; private set; }
        public float MidLevel { get; private set; }
        public float TrebleLevel { get; private set; }
        static readonly Lazy<string> Install = new Lazy<string>(ReadScript);
        bool dirty = true;
        int volume = -1;
        long nextUpdate;
        public bool Busy { get; private set; }

        public LcdBrowserAudio(CoreWebView2 browser)
        {
            this.browser = browser;
            mainBass = new LcdBassChannel(browser.ExecuteScriptAsync);
        }

        static string ReadScript()
        {
            string path = YouTubePlugin.AudioScriptPath;
            if (path != null)
                return File.ReadAllText(path);

            using (var stream = typeof(LcdBrowserAudio).Assembly.GetManifestResourceStream("ELD.LcdBrowserAudio.js"))
            using (var reader = new StreamReader(stream ?? throw new InvalidDataException("Missing LCD audio mixer")))
                return reader.ReadToEnd();
        }

        public Task InstallAsync()
        {
            browser.FrameCreated += (_, e) => Watch(e.Frame);
            browser.ContentLoading += (_, __) => { mainBass.DocumentChanged(); dirty = true; };
            browser.DOMContentLoaded += (_, __) => dirty = true;
            return browser.AddScriptToExecuteOnDocumentCreatedAsync(Install.Value);
        }

        void Watch(CoreWebView2Frame frame)
        {
            if (!frames.Add(frame)) return;
            var channel = frameBass[frame] = new LcdBassChannel(frame.ExecuteScriptAsync);
            dirty = true;
            frame.FrameCreated += (_, e) => Watch(e.Frame);
            frame.ContentLoading += (_, __) => { channel.DocumentChanged(); dirty = true; };
            frame.DOMContentLoaded += (_, __) => dirty = true;
            frame.Destroyed += (_, __) => { frames.Remove(frame); frameBass.Remove(frame); };
        }

        public float ReadBass(bool enabled, long now, bool studio = true)
        {
            // Chromium's tab-audibility hint also reflects the physical sink. A quiet
            // or externally muted sink can still carry low-frequency media samples.
            bool sample = enabled && volume > 0 && !browser.IsMuted;
            BassWave = StudioBassWave = null;
            MidLevel = TrebleLevel = 0;
            bool spectrum = sample && SpectrumRequested;
            if (spectrum) Array.Clear(spectrumScratch, 0, spectrumScratch.Length);
            mainBass.Update(sample, now, studio, spectrum);
            Include(mainBass.Wave);
            foreach (var channel in frameBass.Values)
            {
                channel.Update(sample, now, studio, spectrum);
                Include(channel.Wave);
            }
            if (!spectrum || Array.TrueForAll(spectrumScratch, SilentBand)) Spectrum = null;
            else if (Spectrum == null || !SameSpectrum(Spectrum)) Spectrum = (byte[])spectrumScratch.Clone();
            return BassWave?.Level ?? 0;
        }

        static bool SilentBand(byte value) => value == 0;

        bool SameSpectrum(byte[] previous)
        {
            for (int i = 0; i < previous.Length; i++)
                if (previous[i] != spectrumScratch[i]) return false;
            return true;
        }

        void Include(LcdBassWave wave)
        {
            if (wave == null) return;
            if (BassWave == null || wave.Level > BassWave.Level) BassWave = wave;
            if (StudioBassWave == null || wave.StudioLevel > StudioBassWave.StudioLevel) StudioBassWave = wave;
            MidLevel = Math.Max(MidLevel, wave.MidLevel);
            TrebleLevel = Math.Max(TrebleLevel, wave.TrebleLevel);
            if (SpectrumRequested)
                for (int i = 0; i < spectrumScratch.Length; i++)
                    spectrumScratch[i] = Math.Max(spectrumScratch[i], wave.Spectrum(i));
        }

        public void Update(int level, long now)
        {
            if (volume != level)
            {
                if (level == 0) browser.IsMuted = true;
                volume = level;
                dirty = true;
            }
            if (Busy || !dirty || now < nextUpdate) return;
            nextUpdate = now + Stopwatch.Frequency / 12;
            dirty = false;
            Apply(level);
        }

        async void Apply(int level)
        {
            Busy = true;
            try
            {
                string script = "globalThis.__eldLcdOutputGain?.(" +
                    (level / 1000d).ToString("R", CultureInfo.InvariantCulture) + ")";
                var updates = new List<Task> { browser.ExecuteScriptAsync(script) };
                foreach (var frame in frames) updates.Add(ApplyFrame(frame, script));
                await Task.WhenAll(updates);
                if (volume == level && level > 0 && browser.IsMuted) browser.IsMuted = false;
            }
            catch (Exception e) when (e is InvalidOperationException || e is COMException || e is ArgumentException)
            {
                // Recover a disconnected or navigating top-level document on its next update.
                dirty = true;
            }
            finally
            {
                Busy = false;
            }
        }

        static async Task ApplyFrame(CoreWebView2Frame frame, string script)
        {
            try { await frame.ExecuteScriptAsync(script); }
            catch (Exception e) when (e is InvalidOperationException || e is COMException || e is ArgumentException)
            {
                // A child frame can navigate or be destroyed independently while a delivery is pending.
            }
        }
    }
}
