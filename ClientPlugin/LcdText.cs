namespace ELD.LcdYouTube
{
    internal sealed class LcdText
    {
        static volatile bool useRussian;
        readonly string russian, english;

        internal static bool Russian
        {
            get => useRussian;
            set => useRussian = value;
        }

        internal LcdText(string russian, string english, string detail = null)
        {
            string suffix = detail == null ? "" : ": " + detail;
            this.russian = russian + suffix;
            this.english = english + suffix;
        }

        internal string Value => Translate(russian, english);

        internal static string Translate(string russian, string english) => Russian ? russian : english;
    }
}
