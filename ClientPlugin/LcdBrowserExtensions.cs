using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace ELD.LcdYouTube
{
    internal static class LcdBrowserExtensions
    {
        static readonly SemaphoreSlim Installation = new SemaphoreSlim(1);

        public static async Task InstallAsync(CoreWebView2Profile profile, string dataDirectory, bool shared)
        {
            string assemblyFolder = Path.GetDirectoryName(typeof(LcdBrowserExtensions).Assembly.Location);
            string packages = YouTubePlugin.BrowserExtensionsPath ?? Path.Combine(assemblyFolder, "BrowserExtensions");
            if (!Directory.Exists(packages))
            {
                YouTubePlugin.Log("LCD browser: missing bundled BrowserExtensions at " + packages);
                return;
            }

            // Different LCD views can briefly overlap while the previous controller closes.
            await Installation.WaitAsync();
            try
            {
                await InstallOneAsync(profile, dataDirectory, packages, "SponsorBlock", shared ? "6.1.7-shared1" : "6.1.7-lcd1");
                await InstallOneAsync(profile, dataDirectory, packages, "uBlockOriginLite", "2026.1124.1811");
            }
            finally { Installation.Release(); }
        }

        static async Task InstallOneAsync(CoreWebView2Profile profile, string dataDirectory, string packages,
            string name, string version)
        {
            string folder = Path.Combine(packages, name + "-" + version);
            if (!File.Exists(Path.Combine(folder, "manifest.json")) ||
                !File.Exists(Path.Combine(folder, ".lcd-package.sha256"))) return;

            try
            {
                string stamp = Path.Combine(dataDirectory, name + ".extension");
                string[] previous = File.Exists(stamp) ? File.ReadAllLines(stamp) : Array.Empty<string>();
                // The official unpacked builds use IDs derived from their install paths.
                var installed = await profile.GetBrowserExtensionsAsync();
                var old = previous.Length == 2 ? installed.FirstOrDefault(extension => extension.Id == previous[1]) : null;
                if (old != null && string.Equals(previous[0], folder, StringComparison.OrdinalIgnoreCase))
                {
                    if (!old.IsEnabled) await old.EnableAsync(true);
                    return;
                }

                var current = await profile.AddBrowserExtensionAsync(folder);
                if (!current.IsEnabled) await current.EnableAsync(true);
                if (old != null && old.Id != current.Id) await old.RemoveAsync();
                File.WriteAllLines(stamp, new[] { folder, current.Id });
                YouTubePlugin.Log("LCD browser extension installed: " + name + " " + version +
                    (current.IsEnabled ? " (enabled)." : " (disabled by WebView2)."));
            }
            catch (Exception error)
            {
                YouTubePlugin.Log("LCD browser extension unavailable: " + name + " " + version + ". " + error.Message);
            }
        }
    }
}
