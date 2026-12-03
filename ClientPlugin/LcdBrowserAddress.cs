using System;
using System.Text;
using System.Threading;
using Microsoft.Web.WebView2.Core;

namespace ELD.LcdYouTube
{
    internal static class LcdBrowserAddress
    {
        public const int MaxInputLength = 2048;
        public const string Home = "https://www.google.com/";

        public static string Resolve(string input)
        {
            string value = (input ?? "").Trim();
            if (value.Length == 0) return Home;
            if (value.Length > MaxInputLength) value = value.Substring(0, MaxInputLength);
            if (TryWebAddress(value, out var uri) || TryHostAddress(value, out uri)) return uri.AbsoluteUri;

            // An incomplete surrogate can arrive from the native input buffer or the length limit.
            string query = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(value));
            return Home + "search?q=" + Uri.EscapeDataString(query);
        }

        public static string Restore(string input) =>
            TryWebAddress(input, out var uri) ? uri.AbsoluteUri : Home;

        public static bool TryWebAddress(string input, out Uri uri) =>
            Uri.TryCreate(input, UriKind.Absolute, out uri) && uri.Host.Length > 0 &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

        static bool TryHostAddress(string input, out Uri uri)
        {
            uri = null;
            foreach (char character in input)
                if (char.IsWhiteSpace(character) || char.IsControl(character) || character == '\\')
                    return false;

            string prefix = input.StartsWith("//", StringComparison.Ordinal) ? "https:" : "https://";
            if (!TryWebAddress(prefix + input, out uri) || uri.UserInfo.Length != 0) return false;
            return uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6 ||
                uri.HostNameType == UriHostNameType.Dns &&
                (uri.Host.TrimEnd('.').IndexOf('.') > 0 || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
        }
    }

    internal sealed class LcdBrowserPage
    {
        string lastPage;
        string pageBeforeNavigation;
        ulong? navigationId;
        bool validDocument;
        bool waitingForDocument;
        bool rememberedDuringNavigation;

        public string LastPage => Volatile.Read(ref lastPage);

        public void ResetDocument()
        {
            FinishNavigation();
            validDocument = false;
        }

        public bool NavigationStarting(CoreWebView2NavigationStartingEventArgs args)
        {
            args.Cancel = !LcdBrowserAddress.TryWebAddress(args.Uri, out _);
            if (args.Cancel) return false;
            if (args.NavigationId != navigationId)
            {
                pageBeforeNavigation = LastPage;
                navigationId = args.NavigationId;
                rememberedDuringNavigation = false;
            }
            waitingForDocument = false;
            return true;
        }

        public void SourceChanged(CoreWebView2SourceChangedEventArgs args, string source)
        {
            if (args.IsNewDocument) validDocument = false;
            else if (validDocument && (!navigationId.HasValue || rememberedDuringNavigation)) Remember(source);
        }

        public void ContentLoading(CoreWebView2ContentLoadingEventArgs args)
        {
            if (args.NavigationId != navigationId) return;
            waitingForDocument = !args.IsErrorPage;
            if (args.IsErrorPage) RejectDocument();
        }

        public void DomContentLoaded(CoreWebView2DOMContentLoadedEventArgs args, string source)
        {
            if (args.NavigationId != navigationId || !waitingForDocument) return;
            waitingForDocument = false;
            // The document can be visible while a slow resource still delays NavigationCompleted.
            validDocument = Remember(source);
            rememberedDuringNavigation |= validDocument;
        }

        public bool NavigationCompleted(CoreWebView2NavigationCompletedEventArgs args, string source, bool nativeVideo = false)
        {
            if (args.NavigationId != navigationId) return false;
            if (nativeVideo || (args.IsSuccess && args.HttpStatusCode < 400))
            {
                if (Remember(source)) validDocument = true;
                else RejectDocument();
            }
            else if (args.IsSuccess || args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                RejectDocument();
            FinishNavigation();
            return true;
        }

        void RejectDocument()
        {
            validDocument = false;
            if (rememberedDuringNavigation) Volatile.Write(ref lastPage, pageBeforeNavigation);
            rememberedDuringNavigation = false;
        }

        void FinishNavigation()
        {
            navigationId = null;
            pageBeforeNavigation = null;
            waitingForDocument = false;
            rememberedDuringNavigation = false;
        }

        bool Remember(string source)
        {
            if (!LcdBrowserAddress.TryWebAddress(source, out var uri)) return false;
            Volatile.Write(ref lastPage, uri.AbsoluteUri);
            return true;
        }
    }
}
