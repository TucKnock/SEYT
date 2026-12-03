using System;
using System.Globalization;
using System.IO;

namespace ELD.LcdYouTube
{
    internal sealed class LcdPlaybackPreferences
    {
        readonly string path;
        long saveAt;
        double lastAudible = 1;

        public double Volume { get; private set; } = 1;
        public bool Captions { get; private set; }

        public LcdPlaybackPreferences(string path)
        {
            this.path = path;
            try
            {
                if (!File.Exists(path)) return;
                var parts = File.ReadAllText(path).Trim().Split('|');
                if (parts.Length != 2 && parts.Length != 3) return;
                if (int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int percent)
                    && percent >= 0 && percent <= 100)
                    Volume = percent / 100.0;
                Captions = parts[1] == "1";
                if (Volume > 0) lastAudible = Volume;
                else if (parts.Length == 3 && int.TryParse(parts[2], NumberStyles.None,
                    CultureInfo.InvariantCulture, out int audible) && audible > 0 && audible <= 100)
                    lastAudible = audible / 100.0;
            }
            catch (IOException error) { YouTubePlugin.Log("Could not read local playback preferences: " + error.Message); }
            catch (UnauthorizedAccessException error) { YouTubePlugin.Log("Could not read local playback preferences: " + error.Message); }
        }

        public void SetVolume(double volume)
        {
            if (double.IsNaN(volume)) return;
            double rounded = Math.Round(Math.Max(0, Math.Min(1, volume)) * 100) / 100;
            if (rounded == Volume) return;
            Volume = rounded;
            if (rounded > 0) lastAudible = rounded;
            saveAt = DateTime.UtcNow.Ticks + TimeSpan.TicksPerSecond;
        }

        public void ToggleMute() => SetVolume(Volume > 0 ? 0 : lastAudible);

        public void ToggleCaptions()
        {
            Captions = !Captions;
            saveAt = DateTime.UtcNow.Ticks + TimeSpan.TicksPerSecond;
        }

        public void Save(long now)
        {
            if (saveAt == 0 || now < saveAt) return;
            saveAt = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string temporary = path + ".tmp";
                string percent = Math.Round(Volume * 100).ToString(CultureInfo.InvariantCulture);
                string previous = Math.Round(lastAudible * 100).ToString(CultureInfo.InvariantCulture);
                File.WriteAllText(temporary, percent + "|" + (Captions ? "1" : "0") + "|" + previous);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                YouTubePlugin.Log("Local playback preferences saved. Volume=" + percent + "%, captions=" + Captions);
            }
            catch (IOException error) { YouTubePlugin.Log("Could not save local playback preferences: " + error.Message); }
            catch (UnauthorizedAccessException error) { YouTubePlugin.Log("Could not save local playback preferences: " + error.Message); }
        }
    }
}
