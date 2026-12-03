using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace ELD.LcdYouTube
{
    // Only the WebView viewport is captured. The LCD sprites, including the pilot's pointer, are drawn later.
    internal sealed class LcdSharedPageFrame
    {
        const int Width = 1024, Height = 512;
        const int MaxPayload = 65536;
        static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(x => x.MimeType == "image/jpeg");
        const string Layout = @"(() => {
            const v = document.querySelector('#movie_player video,video');
            const b = v?.getBoundingClientRect();
            const p = document.getElementById('movie_player');
            const inside = b && b.width > 8 && b.height > 8 && b.x >= 0 && b.y >= 0 &&
                b.right <= innerWidth+1 && b.bottom <= innerHeight+1;
            const visible = inside && [.1,.5,.9].every(x => [.1,.5,.9].every(y => {
                const e=document.elementFromPoint(b.x+b.width*x,b.y+b.height*y);
                return e===v || e?.classList.contains('ytp-cued-thumbnail-overlay')===false && e===v.parentElement;
            }));
            const menu=p?.querySelector('.ytp-settings-menu');
            return [scrollX,scrollY,...(visible ? [b.x,b.y,b.width,b.height] : [0,0,0,0]),
                p?.classList.contains('ytp-autohide') && !p.classList.contains('ad-showing') ? 1:0,
                menu && menu.getBoundingClientRect().height>0 && getComputedStyle(menu).display!=='none' ? 1:0].map(Math.round).join(',');
        })()";

        public string Address, Payload, Timeline;
        public long ScrollX, ScrollY;
        public bool Fullscreen;

        public bool SameAs(LcdSharedPageFrame other) => other != null && other.Address == Address &&
            other.Payload == Payload && other.ScrollX == ScrollX && other.ScrollY == ScrollY && other.Fullscreen == Fullscreen;

        public static async Task<Rectangle> LocalVideoAsync(CoreWebView2 web)
        {
            var layout = await ReadLayout(web);
            return layout == null ? Rectangle.Empty : Bounds(layout[2], layout[3], layout[4], layout[5]);
        }

        static async Task<int[]> ReadLayout(CoreWebView2 web)
        {
            string value = (await web.ExecuteScriptAsync(Layout)).Trim('"');
            var fields = value.Split(',');
            if (fields.Length != 8) return null;
            var result = new int[8];
            for (int i = 0; i < fields.Length; i++)
                if (!int.TryParse(fields[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out result[i])) return null;
            return result;
        }

        public static async Task<LcdSharedPageFrame> CaptureAsync(CoreWebView2 web, string mediaAddress)
        {
            string url = web.Source;
            if (!LcdBrowserAddress.TryWebAddress(url, out var uri)) return null;
            // A long or credential-bearing URL is only shown by origin. Pixels still describe the page.
            string asciiUrl = uri.HostNameType == UriHostNameType.Dns ? new UriBuilder(uri) { Host = uri.IdnHost }.Uri.AbsoluteUri : uri.AbsoluteUri;
            string label = uri.UserInfo.Length == 0 && asciiUrl.Length <= 2048 ? asciiUrl :
                uri.Scheme + "://" + uri.IdnHost + "/";
            bool media = LcdSharedMediaSource.TryParse(url, out string canonical, out string youtube) && canonical == mediaAddress;
            bool full = web.ContainsFullScreenElement;
            var layout = await ReadLayout(web);
            if (layout == null || web.Source != url) return null;
            var frame = new LcdSharedPageFrame { Address = label, Fullscreen = full,
                ScrollX = Math.Max(0, layout[0]), ScrollY = Math.Max(0, layout[1]), Payload = "", Timeline = mediaAddress };
            if (media && (full && layout[7] == 0 || youtube == null)) return frame;
            var hole = media && layout[6] == 1 ? Bounds(layout[2], layout[3], layout[4], layout[5]) : Rectangle.Empty;
            using (var buffer = new MemoryStream())
            {
                await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, buffer);
                if (web.Source != url || web.ContainsFullScreenElement != full) return null;
                buffer.Position = 0;
                using (var original = new Bitmap(buffer))
                {
                    if (original.Size != new Size(Width, Height)) return null;
                    string rect = string.Join(",", new[] { hole.X, hole.Y, hole.Width, hole.Height });
                    foreach (int width in new[] { Width, 768, 512 })
                    using (var scaled = new Bitmap(original, width, width / 2))
                    using (var parameters = new EncoderParameters(1))
                    {
                        parameters.Param[0] = new EncoderParameter(Encoder.Quality, width == 512 ? 38L : 58L);
                        using (var encoded = new MemoryStream())
                        {
                            scaled.Save(encoded, Jpeg, parameters);
                            if (encoded.Length > (MaxPayload - 32) / 4 * 3) continue;
                            frame.Payload = rect + ":" + Convert.ToBase64String(encoded.GetBuffer(), 0, (int)encoded.Length);
                            return frame;
                        }
                    }
                }
            }
            return null;
        }

        static Rectangle Bounds(int x, int y, int w, int h) =>
            x >= 0 && y >= 0 && x < Width && y < Height && w > 0 && h > 0 && w <= Width-x && h <= Height-y
                ? new Rectangle(x,y,w,h) : Rectangle.Empty;

        public byte[] Decode(out Rectangle video)
        {
            video = Rectangle.Empty;
            if (string.IsNullOrEmpty(Payload) || Payload.Length > MaxPayload) return null;
            int colon = Payload.IndexOf(':');
            if (colon < 1 || colon > 24) return null;
            var fields = Payload.Substring(0, colon).Split(',');
            var rect = new int[4];
            if (fields.Length != 4) return null;
            for (int i = 0; i < 4; i++)
                if (!int.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out rect[i])) return null;
            try
            {
                byte[] data = Convert.FromBase64String(Payload.Substring(colon + 1));
                if (!IsViewportJpeg(data)) return null;
                using (var stream = new MemoryStream(data))
                using (var image = new Bitmap(stream))
                using (var scaled = new Bitmap(image, Width, Height))
                {
                    var pixels = new byte[Width * Height * 4];
                    WindowFrameCapture.DecodeBitmap(scaled, pixels, scaled.Size, out _);
                    video = Bounds(rect[0], rect[1], rect[2], rect[3]);
                    return pixels;
                }
            }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            catch (System.Runtime.InteropServices.ExternalException) { return null; }
        }

        static bool IsViewportJpeg(byte[] data)
        {
            if (data.Length < 20 || data[0] != 255 || data[1] != 216) return false;
            for (int i = 2; i + 9 < data.Length && data[i] == 255;)
            {
                int marker = data[i+1], length = (data[i+2] << 8) | data[i+3];
                if (length < 2 || length > data.Length-i-2) return false;
                if (marker == 192)
                {
                    int height = (data[i+5] << 8) | data[i+6], width = (data[i+7] << 8) | data[i+8];
                    return data[i+4] == 8 && (width == Width || width == 768 || width == 512) && height == width/2;
                }
                if (marker != 224 && marker != 219 && marker != 196) return false;
                i += 2+length;
            }
            return false;
        }

        public static void CopyVideo(byte[] source, Rectangle from, byte[] destination, Rectangle to)
        {
            if (from.IsEmpty || to.IsEmpty) return;
            for (int y = 0; y < to.Height; y++)
            {
                int src = ((from.Y + y * from.Height / to.Height) * Width + from.X) * 4;
                int dst = ((to.Y+y)*Width+to.X)*4;
                if (from.Width == to.Width) Buffer.BlockCopy(source, src, destination, dst, to.Width*4);
                else for (int x = 0; x < to.Width; x++)
                {
                    int pixel = src + x * from.Width / to.Width * 4;
                    for (int c = 0; c < 4; c++) destination[dst++] = source[pixel+c];
                }
            }
        }
    }
}
