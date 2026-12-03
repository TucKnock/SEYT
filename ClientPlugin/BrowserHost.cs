using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace ELD.LcdYouTube
{
    internal sealed class BrowserHost : NativeWindow, IDisposable
    {
        static readonly object LoaderLock = new object();
        static bool loaderConfigured;
        readonly NativeWindow owner = new NativeWindow();

        public BrowserHost(Size size)
        {
            // An owned window kept off-screen gives WebView2 a native render target without taking game focus.
            owner.CreateHandle(new CreateParams { Style = unchecked((int)0x80000000) });
            try
            {
                Rectangle desktop = SystemInformation.VirtualScreen;
                CreateHandle(new CreateParams
                {
                    Caption = "ELD LCD browser viewport",
                    Parent = owner.Handle,
                    X = desktop.Left - size.Width - 64,
                    Y = desktop.Top,
                    Width = size.Width,
                    Height = size.Height,
                    Style = unchecked((int)0x90000000), // WS_POPUP | WS_VISIBLE
                    ExStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                });
            }
            catch { owner.DestroyHandle(); throw; }
        }

        public static void ConfigureLoader(string loaderPath)
        {
            lock (LoaderLock)
            {
                if (loaderConfigured) return;
                string folder = Path.GetDirectoryName(loaderPath);
                if (folder == null || !File.Exists(loaderPath))
                    throw new FileNotFoundException("The bundled x64 WebView2Loader.dll is missing.");
                try { CoreWebView2Environment.SetLoaderDllFolderPath(folder); }
                catch (InvalidOperationException) { /* Another WebView2 consumer initialized the loader. */ }
                loaderConfigured = true;
            }
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
            if (owner.Handle != IntPtr.Zero) owner.DestroyHandle();
        }
    }
}
