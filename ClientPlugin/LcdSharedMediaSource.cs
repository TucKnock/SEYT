using System;

namespace ELD.LcdYouTube
{
    internal static class LcdSharedMediaSource
    {
        public static bool TryParse(string address, out string canonicalAddress, out string youtubeId)
        {
            canonicalAddress = youtubeId = null;
            if (string.IsNullOrEmpty(address) || address.Length > LcdBrowserAddress.MaxInputLength ||
                !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0) return false;

            string host = uri.IdnHost;
            if (host == "youtube.com" || host == "www.youtube.com" || host == "m.youtube.com" || host == "youtu.be")
            {
                string id = null;
                string path = uri.AbsolutePath;
                if (host == "youtu.be" && path.Length == 12) id = path.Substring(1);
                else if (path == "/watch")
                {
                    foreach (string item in uri.Query.TrimStart('?').Split('&'))
                    {
                        if (!item.StartsWith("v=", StringComparison.Ordinal)) continue;
                        id = item.Substring(2);
                        break;
                    }
                }
                else if (path.StartsWith("/shorts/", StringComparison.Ordinal)) id = path.Substring(8);
                if (id == null || id.Length != 11) return false;
                foreach (char character in id)
                    if (!IsIdentifierCharacter(character)) return false;

                youtubeId = id;
                canonicalAddress = "https://www.youtube.com/watch?v=" + id;
                return true;
            }

            if (uri.HostNameType != UriHostNameType.Dns || host.EndsWith(".", StringComparison.Ordinal) ||
                host.IndexOf('.') < 0 || uri.Fragment.Length != 0 || IsPrivateHost(host) ||
                !(uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                  uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))) return false;

            string direct = uri.AbsoluteUri;
            if (direct.Length > LcdBrowserAddress.MaxInputLength) return false;
            foreach (char character in direct)
                if (character < 33 || character > 126 || character == '\\') return false;
            canonicalAddress = direct;
            return true;
        }

        static bool IsIdentifierCharacter(char c) => c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' ||
            c >= '0' && c <= '9' || c == '_' || c == '-';

        static bool IsPrivateHost(string host) => host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".internal", StringComparison.Ordinal) ||
            host.EndsWith(".lan", StringComparison.Ordinal) || host.EndsWith(".home", StringComparison.Ordinal) ||
            host.EndsWith(".test", StringComparison.Ordinal) || host.EndsWith(".invalid", StringComparison.Ordinal) ||
            host.EndsWith(".onion", StringComparison.Ordinal) || host.EndsWith(".arpa", StringComparison.Ordinal);
    }
}
