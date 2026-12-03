using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace ELD.LcdYouTube
{
    // A renderer tick reads the recent filtered waveform at its own rate, preserving
    // both excursion directions even during a constant bass note.
    internal sealed class LcdBassWave
    {
        const int ClassicSamples = 96, StudioSamples = 160;
        const int ClassicBytes = 1 + ClassicSamples, StudioBytes = 4 + ClassicSamples + StudioSamples;
        public const int SpectrumBands = 13;
        const int SpectrumBytes = StudioBytes + SpectrumBands;
        readonly byte[] packet;
        readonly long captured;
        public float Level => packet[0] / 255f;
        bool HasStudio => packet.Length >= StudioBytes;
        public byte Spectrum(int band) => packet.Length == SpectrumBytes ? packet[StudioBytes + band] : (byte)0;
        public float StudioLevel => HasStudio ? packet[1] / 255f : 0;
        public float MidLevel => HasStudio ? packet[2] / 255f : 0;
        public float TrebleLevel => HasStudio ? packet[3] / 255f : 0;

        LcdBassWave(byte[] packet, long captured)
        {
            this.packet = packet;
            this.captured = captured;
        }

        internal static LcdBassWave Decode(string json, long captured)
        {
            if (json == null || (json.Length != 134 && json.Length != 350 && json.Length != 366) ||
                json[0] != '"' || json[json.Length-1] != '"') return null;
            try
            {
                var bytes = Convert.FromBase64String(json.Substring(1, json.Length - 2));
                return bytes.Length == ClassicBytes || bytes.Length == StudioBytes || bytes.Length == SpectrumBytes ? new LcdBassWave(bytes, captured) : null;
            }
            catch (FormatException) { return null; }
        }

        public float Displacement(long now) => Displacement(now, HasStudio ? 4 : 1, ClassicSamples, 600);
        public float StudioDisplacement(long now) => HasStudio ? Displacement(now, 4 + ClassicSamples, StudioSamples, 1000) : 0;

        float Displacement(long now, int offset, int samples, int rate)
        {
            // Delayed by 90 ms so the next 25 Hz browser read overlaps this window.
            double elapsed = (now - captured) / (double)Stopwatch.Frequency;
            double index = samples - 1 + (elapsed - .09) * rate;
            if (index < 0 || index >= samples - 1) return 0;
            int i = (int)index;
            return (float)((packet[offset+i] - 128 + (packet[offset+i+1] - packet[offset+i]) * (index - i)) / 127);
        }
    }

    // One browser document. A slow or navigating iframe cannot delay other meters.
    internal sealed class LcdBassChannel
    {
        readonly Func<string, Task<string>> execute;
        long next, sampled;
        bool active, busy, threeWay, spectrum;
        int generation;
        public LcdBassWave Wave { get; private set; }

        internal LcdBassChannel(Func<string, Task<string>> execute) { this.execute = execute; }

        internal void DocumentChanged()
        {
            Wave = null;
            next = sampled = 0;
            generation++;
        }

        internal float Update(bool enabled, long now, bool studio = true, bool withSpectrum = false)
        {
            if (enabled != active || enabled && (studio != threeWay || withSpectrum != spectrum))
            {
                active = enabled;
                threeWay = studio;
                spectrum = withSpectrum;
                DocumentChanged();
            }
            if (!busy && now >= next)
            {
                next = active ? now + Stopwatch.Frequency / 25 : long.MaxValue;
                if (active || generation > 0) Read(active, generation);
            }
            if (now - sampled > Stopwatch.Frequency / 5) Wave = null;
            return Wave?.Level ?? 0;
        }

        async void Read(bool enabled, int token)
        {
            busy = true;
            long started = Stopwatch.GetTimestamp();
            try
            {
                string command = !enabled ? "false" : spectrum ? "true,true,true" : threeWay ? "true,true" : "true,false";
                string json = await execute("globalThis.__eldLcdBass?.(" + command + ")");
                if (!enabled || generation != token) return;
                sampled = Stopwatch.GetTimestamp();
                Wave = LcdBassWave.Decode(json, started + (sampled - started) / 2);
                if (Wave == null)
                    next = sampled + Stopwatch.Frequency / 2;
            }
            catch (Exception e) when (e is ArgumentException || e is COMException || e is InvalidOperationException)
            {
                Wave = null;
                if (enabled && token == generation) next = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            }
            finally { busy = false; }
        }
    }
}
