using System;

namespace ELD.LcdYouTube
{
    internal static class LcdSpeakerAudio
    {
        public const double Radius = 30;

        public static double Gain(double metres) =>
            double.IsNaN(metres) ? 0 : Math.Max(0, 1 - Math.Max(0, metres) / Radius);
    }
}
