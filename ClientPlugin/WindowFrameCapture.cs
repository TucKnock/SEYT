using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ELD.LcdYouTube
{
    internal sealed class WindowFrameCapture : IDisposable
    {
        const uint RenderFullContent = 2;
        static readonly IntPtr InvalidHandle = new IntPtr(-1);

        readonly Size size;
        IntPtr device, bitmap, previous, pixels;

        internal WindowFrameCapture(Size size)
        {
            this.size = size;
            device = CreateCompatibleDC(IntPtr.Zero);
            if (device == IntPtr.Zero) return;
            var header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader)),
                Width = size.Width,
                Height = -size.Height,
                Planes = 1,
                BitCount = 32
            };
            bitmap = CreateDIBSection(device, ref header, 0, out pixels, IntPtr.Zero, 0);
            if (bitmap != IntPtr.Zero && pixels != IntPtr.Zero)
                previous = SelectObject(device, bitmap);
            if (previous == IntPtr.Zero || previous == InvalidHandle) Dispose();
        }

        internal bool TryCapture(IntPtr window, byte[] rgba, Size output, out uint digest, out bool hasColor)
        {
            digest = 0;
            hasColor = false;
            if (device == IntPtr.Zero || window == IntPtr.Zero || !PrintWindow(window, device, RenderFullContent))
                return false;
            digest = CopyBgra(pixels, size.Width * 4, size, rgba, output, out hasColor);
            return true;
        }

        internal static uint DecodeBitmap(Bitmap bitmap, byte[] rgba, Size output, out bool hasColor)
        {
            var area = new Rectangle(Point.Empty, bitmap.Size);
            var source = bitmap.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { return CopyBgra(source.Scan0, source.Stride, bitmap.Size, rgba, output, out hasColor); }
            finally { bitmap.UnlockBits(source); }
        }

        static unsafe uint CopyBgra(IntPtr source, int stride, Size size, byte[] rgba, Size output, out bool hasColor)
        {
            if (size.Width * 2 == output.Width * 3 && size.Height * 2 == output.Height * 3)
                return DownsampleThreeToTwo(source, stride, rgba, output, out hasColor);
            if (size.Width < output.Width || size.Height < output.Height
                || size.Width % output.Width != 0 || size.Height % output.Height != 0)
                throw new InvalidOperationException("The browser reported an unexpected capture size.");

            int stepX = size.Width / output.Width;
            int stepY = size.Height / output.Height;
            uint hash = 2166136261;
            uint color = 0;
            fixed (byte* destination = rgba)
            {
                var target = (uint*)destination;
                for (int y = 0; y < output.Height; y++)
                {
                    var row = (uint*)((byte*)source + Math.Min(size.Height - 1, y * stepY + stepY / 2) * stride);
                    for (int x = 0; x < output.Width; x++)
                    {
                        uint bgra = row[x * stepX + stepX / 2];
                        *target++ = (bgra & 0x0000FF00u) | ((bgra & 0x00FF0000u) >> 16)
                            | ((bgra & 0x000000FFu) << 16) | 0xFF000000u;
                        color |= bgra;
                        hash = unchecked((hash ^ (bgra & 0x00FFFFFFu)) * 16777619);
                    }
                }
            }
            hasColor = (color & 0x00FFFFFFu) != 0;
            return hash;
        }

        static unsafe uint DownsampleThreeToTwo(IntPtr source, int stride, byte[] rgba, Size output, out bool hasColor)
        {
            uint hash = 2166136261;
            uint color = 0;
            fixed (byte* destination = rgba)
            {
                for (int y = 0; y < output.Height; y += 2)
                {
                    var top = (uint*)((byte*)source + y / 2 * 3 * stride);
                    var middle = (uint*)((byte*)top + stride);
                    var bottom = (uint*)((byte*)middle + stride);
                    var first = (uint*)destination + y * output.Width;
                    var second = first + output.Width;
                    for (int x = 0, input = 0; x < output.Width; x += 2, input += 3)
                    {
                        ulong center = Expand(middle[input + 1]);
                        ulong up = Expand(top[input + 1]);
                        ulong left = Expand(middle[input]);
                        ulong right = Expand(middle[input + 2]);
                        ulong down = Expand(bottom[input + 1]);

                        uint a = first[x] = Pack(9 * Expand(top[input]) + 3 * (up + left) + center);
                        uint b = first[x + 1] = Pack(9 * Expand(top[input + 2]) + 3 * (up + right) + center);
                        uint c = second[x] = Pack(9 * Expand(bottom[input]) + 3 * (down + left) + center);
                        uint d = second[x + 1] = Pack(9 * Expand(bottom[input + 2]) + 3 * (down + right) + center);
                        color |= a | b | c | d;
                        hash = unchecked((hash ^ a) * 16777619);
                        hash = unchecked((hash ^ b) * 16777619);
                        hash = unchecked((hash ^ c) * 16777619);
                        hash = unchecked((hash ^ d) * 16777619);
                    }
                }
            }
            hasColor = (color & 0x00FFFFFFu) != 0;
            return hash;
        }

        // The four bilinear weights sum to 16. Each color has its own 16-bit lane so no carry crosses channels.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Expand(uint bgra) =>
            ((bgra >> 16) & 0xFFu) | ((ulong)(bgra & 0xFF00u) << 8) | ((ulong)(bgra & 0xFFu) << 32);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Pack(ulong rgb)
        {
            rgb = (rgb + 0x000800080008UL) >> 4;
            return (uint)((rgb & 0xFFUL) | ((rgb >> 8) & 0xFF00UL) | ((rgb >> 16) & 0xFF0000UL))
                | 0xFF000000u;
        }

        public void Dispose()
        {
            if (previous != IntPtr.Zero && previous != InvalidHandle) SelectObject(device, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (device != IntPtr.Zero) DeleteDC(device);
            previous = bitmap = device = pixels = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BitmapInfoHeader
        {
            public uint Size;
            public int Width, Height;
            public ushort Planes, BitCount;
            public uint Compression, SizeImage;
            public int XPixelsPerMetre, YPixelsPerMetre;
            public uint ColorsUsed, ColorsImportant;
        }

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateCompatibleDC(IntPtr reference);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, uint usage,
            out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")]
        static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")]
        static extern bool DeleteDC(IntPtr dc);
        [DllImport("user32.dll")]
        static extern bool PrintWindow(IntPtr window, IntPtr destination, uint flags);
    }
}
