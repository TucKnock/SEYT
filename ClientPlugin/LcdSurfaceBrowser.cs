using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace ELD.LcdYouTube
{
    internal sealed class LcdSurfaceBrowser : IDisposable
    {
        internal const int Width = 1024;
        internal const int Height = 512;
        static readonly LcdText openingStatus = new LcdText("Открываю браузер…", "Opening browser…");
        internal static string OpeningStatus => openingStatus.Value;
        const int BufferLength = Width * Height * 4;
        const int MaximumCommands = 128;
        static readonly Size Viewport = new Size(Width, Height);

        readonly object gate = new object();
        readonly Queue<BrowserCommand> commands = new Queue<BrowserCommand>();
        readonly Stack<byte[]> buffers = new Stack<byte[]>(3);
        readonly string dataDirectory, loaderPath, initialAddress;
        int personalVolume, speakerGain = 1000;
        volatile bool bassRequested, spectrumRequested;
        volatile byte[] spectrum;
        volatile float bassLevel;
        volatile LcdBassWave studioBassWave;
        volatile float midLevel, trebleLevel;
        long lastBassUpdate;
        readonly LcdSharedBrowserMedia sharedMedia;
        readonly LcdBrowserPage pageAddress = new LcdBrowserPage();
        volatile bool disposed;
        byte[] latestFrame;
        string address;
        LcdText status = openingStatus;
        bool fullscreen;
        volatile bool canGoBack, canGoForward;
        int historyRole, historyIntent = -1;
        Point pointer = new Point(Width / 2, Height / 2);
        bool movePending;
        volatile bool pageControl, backgroundPublisher;
        string mediaAddress;
        LcdSharedPageFrame outgoingPage, incomingPage, decodedPage, restorePage;
        byte[] mirrorPixels;
        Rectangle remoteVideo, localVideo;
        bool mirrorDirty;
        long nextPage, restoreDeadline;
        bool workingPage;
        StaCaptureWake wake;

        // WebView2 and its capture objects are accessed only by the browser STA.
        BrowserHost host;
        CoreWebView2Controller controller;
        CoreWebView2 browser;
        LcdBrowserAudio outputAudio;
        WindowFrameCapture capture;
        MemoryStream preview;
        bool initialized, initializing, workingInput, workingPreview, workingShared, receivedFrame, buttonDown;
        int modifiers;
        uint frameDigest;
        long nextFrame, nextPreview, nextShared;

        public LcdSurfaceBrowser(string dataDirectory, string loaderPath, string initialAddress = null, bool muted = false,
            bool shared = false)
        {
            this.dataDirectory = dataDirectory;
            this.loaderPath = loaderPath;
            this.initialAddress = LcdBrowserAddress.Restore(initialAddress);
            personalVolume = muted ? 0 : 1000;
            if (shared) sharedMedia = new LcdSharedBrowserMedia();
            var thread = new Thread(Run) { IsBackground = true, Name = "ELD Surface Browser" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        public string Address => Volatile.Read(ref incomingPage)?.Address ?? Volatile.Read(ref address);
        public string LastPage => pageAddress.LastPage;
        public string Status => HasMirror ? (pageControl ? LcdText.Translate(
            "Нажмите на страницу, чтобы продолжить с этого места", "Click the page to continue from here") : null) :
            sharedMedia?.Status ?? Volatile.Read(ref status)?.Value;
        bool HasMirror => !string.IsNullOrEmpty(Volatile.Read(ref incomingPage)?.Payload);
        public bool IsFullscreen => !disposed && (HasMirror ? Volatile.Read(ref incomingPage)?.Fullscreen == true : Volatile.Read(ref fullscreen));
        public bool IsSharedAutoplayBlocked => !disposed && sharedMedia != null && sharedMedia.IsAutoplayBlocked;
        public bool IsSharedLocalConsentPending => !disposed && sharedMedia != null && sharedMedia.IsLocalConsentPending;
        bool HistoryAllowed => !disposed && (sharedMedia == null || pageControl && !HasMirror);
        public bool CanGoBack => HistoryAllowed && canGoBack;
        public bool CanGoForward => HistoryAllowed && canGoForward;

        public void GoHistory(bool forward)
        {
            if (forward ? CanGoForward : CanGoBack)
                Enqueue(new BrowserCommand(Command.History, down: forward, number: Volatile.Read(ref historyRole)));
        }

        public void Navigate(string addressOrSearch)
        {
            if (pageControl) SetSharedPage(null);
            Enqueue(new BrowserCommand(Command.Navigate, text: LcdBrowserAddress.Resolve(addressOrSearch)));
        }

        public bool ResumeSharedPage()
        {
            var page = Volatile.Read(ref incomingPage);
            if (!pageControl || page == null || string.IsNullOrEmpty(page.Payload)) return false;
            Navigate(page.Address);
            lock (gate) { restorePage = page; restoreDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 8; }
            return true;
        }

        public void ExitFullscreen() => Enqueue(new BrowserCommand(Command.ExitFullscreen));

        public void ToggleFullscreen() => Enqueue(new BrowserCommand(Command.ToggleFullscreen));

        public void BeginWatching() => Enqueue(new BrowserCommand(Command.Watch));

        public void SetVolume(double value)
        {
            if (!double.IsNaN(value))
                Volatile.Write(ref personalVolume, QuantizeGain(value));
        }

        public void SetSpeakerGain(double gain) => Volatile.Write(ref speakerGain, QuantizeGain(gain));

        public void SetBassRequested(bool value) => bassRequested = value;
        public void SetSpectrumRequested(bool value) => spectrumRequested = value;
        bool FreshAudio => !disposed && bassRequested && Volatile.Read(ref personalVolume) > 0 &&
            Stopwatch.GetTimestamp() - Volatile.Read(ref lastBassUpdate) < Stopwatch.Frequency / 4;
        public float BassLevel => FreshAudio ? bassLevel : 0;
        public float StudioBassLevel => FreshAudio ? studioBassWave?.StudioLevel ?? 0 : 0;
        public float StudioBassDisplacement => FreshAudio ? studioBassWave?.StudioDisplacement(Stopwatch.GetTimestamp()) ?? 0 : 0;
        public float MidLevel => FreshAudio ? midLevel : 0;
        public float TrebleLevel => FreshAudio ? trebleLevel : 0;
        public byte[] Spectrum => spectrumRequested && FreshAudio ? spectrum : null;

        static int QuantizeGain(double value) => double.IsNaN(value) ? 0 :
            (int)Math.Round(1000 * Math.Max(0, Math.Min(value, 1)));

        public void SetSharedControl(bool active)
        {
            if (active != pageControl) Interlocked.Increment(ref historyRole);
            pageControl = active;
            Interlocked.Exchange(ref outgoingPage, null);
            sharedMedia?.SetControl(active);
            Volatile.Read(ref wake)?.Signal();
        }

        public void ApplySharedMedia(string address, bool playing, double position, long revision, long sourceEpoch, bool reporter = false)
        {
            Volatile.Write(ref mediaAddress, address);
            sharedMedia?.Apply(address, playing, position, revision, sourceEpoch, reporter);
        }

        public void SetSharedPage(LcdSharedPageFrame page)
        {
            if (page != null && page.Payload.Length == 0) page = null;
            Volatile.Write(ref incomingPage, page);
        }

        public LcdSharedPageFrame TakeSharedPage() => Interlocked.Exchange(ref outgoingPage, null);
        public void SetBackgroundPublisher(bool enabled) => backgroundPublisher = enabled;
        public void SetAutoplayReporter(bool allowed, long revision, long epoch) =>
            sharedMedia?.SetAutoplayReporter(allowed, revision, epoch);

        public void ApplySharedFullscreen(bool enabled, long revision) => sharedMedia?.ApplyFullscreen(enabled, revision);

        public bool TryTakeSharedFullscreen(out bool enabled)
        {
            enabled = false;
            return !disposed && sharedMedia != null && sharedMedia.TryTakeFullscreen(out enabled);
        }

        public bool TryTakeSharedAction(out LcdSharedBrowserAction action)
        {
            action = default;
            return !disposed && sharedMedia != null && sharedMedia.TryTakeAction(out action);
        }

        public void SetMuted(bool value) => Volatile.Write(ref personalVolume, value ? 0 : 1000);

        public void Point(float u, float v)
        {
            if (float.IsNaN(u) || float.IsNaN(v)) return;
            var location = new Point((int)(Math.Max(0, Math.Min(1, u)) * (Width - 1)),
                (int)(Math.Max(0, Math.Min(1, v)) * (Height - 1)));
            lock (gate)
            {
                if (disposed || pointer == location) return;
                pointer = location;
                movePending = true;
            }
            Volatile.Read(ref wake)?.Signal();
        }

        public void SetButton(bool down) => Enqueue(new BrowserCommand(Command.Button, down: down));
        public void Scroll(int delta)
        {
            if (delta != 0) Enqueue(new BrowserCommand(Command.Scroll, number: Math.Max(-2400, Math.Min(2400, delta))));
        }

        public void SendText(string text)
        {
            if (!string.IsNullOrEmpty(text)) Enqueue(new BrowserCommand(Command.Text, text: text));
        }

        public void SendKey(int virtualKey, bool down)
        {
            if (virtualKey > 0 && virtualKey <= 255)
                Enqueue(new BrowserCommand(Command.Key, down: down, number: virtualKey));
        }

        public bool TryTakeFrame(out byte[] rgba)
        {
            lock (gate)
            {
                rgba = latestFrame;
                latestFrame = null;
                if (mirrorPixels != null && HasMirror && !IsSharedLocalConsentPending)
                {
                    if (!mirrorDirty && (rgba == null || remoteVideo.IsEmpty || localVideo.IsEmpty))
                    {
                        ReturnFrame(rgba);
                        rgba = null;
                        return false;
                    }
                    var composed = buffers.Count == 0 ? new byte[BufferLength] : buffers.Pop();
                    Buffer.BlockCopy(mirrorPixels, 0, composed, 0, BufferLength);
                    if (rgba != null) LcdSharedPageFrame.CopyVideo(rgba, localVideo, composed, remoteVideo);
                    ReturnFrame(rgba);
                    rgba = composed;
                    mirrorDirty = false;
                }
                return rgba != null;
            }
        }

        public void ReturnFrame(byte[] rgba)
        {
            if (rgba == null || rgba.Length != BufferLength) return;
            lock (gate)
                if (!disposed && buffers.Count < 3) buffers.Push(rgba);
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                commands.Clear();
                latestFrame = null;
                buffers.Clear();
            }
            Volatile.Read(ref wake)?.Signal();
        }

        void Enqueue(BrowserCommand command)
        {
            lock (gate)
            {
                if (disposed) return;
                if (commands.Count >= MaximumCommands) commands.Dequeue();
                command.Location = pointer;
                commands.Enqueue(command);
            }
            Volatile.Read(ref wake)?.Signal();
        }

        void Run()
        {
            try
            {
                using (var context = new ApplicationContext())
                {
                    SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                    using (var pulse = new StaCaptureWake(SynchronizationContext.Current, () => Tick(context)))
                    {
                        Volatile.Write(ref wake, pulse);
                        pulse.WakeEvery(35);
                        pulse.Signal();
                        Application.Run(context);
                    }
                }
            }
            catch (Exception error) { SetError("Окно браузера", "Browser window", error); }
            finally
            {
                Volatile.Write(ref wake, null);
                Volatile.Write(ref fullscreen, false);
                if (controller != null) CloseController(controller);
                capture?.Dispose();
                preview?.Dispose();
                host?.Dispose();
            }
        }

        void Tick(ApplicationContext context)
        {
            if (disposed)
            {
                if (!initializing && !workingInput && !workingPreview && !workingShared && !workingPage && outputAudio?.Busy != true)
                    context.ExitThread();
                return;
            }
            if (!initialized)
            {
                if (!initializing) Initialize();
                return;
            }
            if (browser == null) return;
            long now = Stopwatch.GetTimestamp();
            outputAudio.Update((Volatile.Read(ref personalVolume) * Volatile.Read(ref speakerGain) + 500) / 1000, now);
            outputAudio.SpectrumRequested = spectrumRequested;
            bassLevel = outputAudio.ReadBass(bassRequested, now);
            spectrum = outputAudio.Spectrum;
            studioBassWave = outputAudio.StudioBassWave;
            midLevel = outputAudio.MidLevel;
            trebleLevel = outputAudio.TrebleLevel;
            Volatile.Write(ref lastBassUpdate, now);
            if (sharedMedia != null && !workingPage && now >= nextPage)
            {
                nextPage = now + Stopwatch.Frequency / 2;
                UpdatePageAsync(now);
            }
            if (!workingInput && !workingShared)
            {
                if (sharedMedia != null && (now >= nextShared || sharedMedia.NeedsControlReset))
                {
                    nextShared = now + Stopwatch.Frequency / 8;
                    UpdateSharedMedia(now);
                }
                else RunCommands();
            }
            if (workingPreview || now < nextFrame) return;
            nextFrame = now + Stopwatch.Frequency / 29;
            CaptureFrame(now);
        }

        LcdSharedPageFrame lastSentPage;
        bool lastPageControl;
        long lastPageSend;
        uint lastCapturedDigest;
        async void UpdatePageAsync(long now)
        {
            workingPage = true;
            try
            {
                var remote = Volatile.Read(ref incomingPage);
                if (decodedPage != remote)
                {
                    Rectangle hole = Rectangle.Empty;
                    var pixels = remote?.Decode(out hole);
                    lock (gate)
                    {
                        mirrorPixels = pixels;
                        remoteVideo = hole;
                        mirrorDirty = true;
                    }
                    decodedPage = remote;
                    receivedFrame = false;
                }
                if (remote != null && !remoteVideo.IsEmpty &&
                    LcdSharedMediaSource.TryParse(browser.Source, out string local, out _) &&
                    local == Volatile.Read(ref mediaAddress))
                {
                    var rect = await LcdSharedPageFrame.LocalVideoAsync(browser);
                    lock (gate) localVideo = rect;
                }
                else lock (gate) localVideo = Rectangle.Empty;
                if (pageControl != lastPageControl)
                {
                    lastPageControl = pageControl;
                    lastSentPage = null;
                }
                if (!(pageControl || backgroundPublisher) || remote != null) return;
                LcdSharedPageFrame restore;
                lock (gate) restore = restorePage;
                if (restore != null)
                {
                    if (restore.Address == browser.Source && await browser.ExecuteScriptAsync("document.readyState!=='loading'") == "true")
                    {
                        await browser.ExecuteScriptAsync("window.scrollTo(" + restore.ScrollX.ToString(CultureInfo.InvariantCulture) + "," +
                            restore.ScrollY.ToString(CultureInfo.InvariantCulture) + ")");
                        lock (gate) if (restorePage == restore) restorePage = null;
                    }
                    else if (now < restoreDeadline) return;
                    else lock (gate) if (restorePage == restore) restorePage = null;
                }
                string timeline = Volatile.Read(ref mediaAddress);
                uint digest = frameDigest;
                if (lastSentPage != null && lastSentPage.Timeline == timeline && lastSentPage.Address == browser.Source &&
                    lastSentPage.Fullscreen == browser.ContainsFullScreenElement && lastCapturedDigest == digest &&
                    now-lastPageSend < 8*Stopwatch.Frequency) return;
                var page = await LcdSharedPageFrame.CaptureAsync(browser, timeline);
                lastCapturedDigest = digest;
                if (page != null && (pageControl || backgroundPublisher) && !disposed && timeline == Volatile.Read(ref mediaAddress) &&
                    Volatile.Read(ref incomingPage) == null && (!page.SameAs(lastSentPage) || now-lastPageSend > 8*Stopwatch.Frequency))
                {
                    Volatile.Write(ref outgoingPage, page);
                    lastSentPage = page;
                    lastPageSend = now;
                }
            }
            catch (Exception error) { if (!disposed) Debug.WriteLine("LCD shared page: " + error.Message); }
            finally { workingPage = false; }
        }

        async void Initialize()
        {
            initializing = true;
            try
            {
                BrowserHost.ConfigureLoader(loaderPath);
                Directory.CreateDirectory(dataDirectory);
                var options = new CoreWebView2EnvironmentOptions
                {
                    AreBrowserExtensionsEnabled = true,
                    AdditionalBrowserArguments = "--disable-background-timer-throttling " +
                        "--disable-renderer-backgrounding --disable-backgrounding-occluded-windows"
                };
                var environment = await CoreWebView2Environment.CreateAsync(null, dataDirectory, options);
                if (disposed) return;
                host = new BrowserHost(Viewport);
                var created = await environment.CreateCoreWebView2ControllerAsync(host.Handle);
                if (disposed)
                {
                    CloseController(created);
                    return;
                }
                controller = created;
                controller.ShouldDetectMonitorScaleChanges = false;
                controller.RasterizationScale = 1;
                controller.ZoomFactor = 1;
                controller.Bounds = new Rectangle(System.Drawing.Point.Empty, Viewport);
                controller.IsVisible = true;
                browser = controller.CoreWebView2;
                browser.IsMuted = true;
                outputAudio = new LcdBrowserAudio(browser);
                await outputAudio.InstallAsync();
                browser.Settings.AreHostObjectsAllowed = false;
                browser.Settings.IsWebMessageEnabled = false;
                browser.Settings.AreDefaultContextMenusEnabled = false;
                browser.Settings.AreDefaultScriptDialogsEnabled = false;
                browser.ContainsFullScreenElementChanged += (_, __) =>
                {
                    if (!disposed) UpdateFullscreen(browser.ContainsFullScreenElement);
                };
                browser.NavigationStarting += (_, args) =>
                {
                    sharedMedia?.NavigationStarting(args);
                    if (args.Cancel || !pageAddress.NavigationStarting(args)) return;
                    Volatile.Write(ref status, openingStatus);
                };
                browser.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
                browser.DownloadStarting += (_, args) => args.Cancel = true;
                browser.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
                browser.NewWindowRequested += (_, args) =>
                {
                    args.Handled = true;
                    if (args.IsUserInitiated && LcdBrowserAddress.TryWebAddress(args.Uri, out var url))
                        Navigate(url.AbsoluteUri);
                };
                browser.SourceChanged += (sender, args) =>
                {
                    string source = browser.Source;
                    if (args.IsNewDocument) sharedMedia?.DocumentChanged();
                    pageAddress.SourceChanged(args, source);
                    Volatile.Write(ref address, source);
                };
                browser.HistoryChanged += (_, __) =>
                {
                    if (disposed) return;
                    canGoBack = browser.CanGoBack;
                    canGoForward = browser.CanGoForward;
                    if (historyIntent == Volatile.Read(ref historyRole) && pageControl && !HasMirror)
                        sharedMedia?.UserNavigation(browser.Source);
                    historyIntent = -1;
                };
                browser.ContentLoading += (_, args) => pageAddress.ContentLoading(args);
                browser.DOMContentLoaded += (_, args) => pageAddress.DomContentLoaded(args, browser.Source);
                browser.NavigationCompleted += async (_, args) =>
                {
                    if (disposed) return;
                    string source = browser.Source;
                    bool nativeVideo = false;
                    if (!args.IsSuccess && args.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted &&
                        args.HttpStatusCode >= 200 && args.HttpStatusCode < 300)
                    {
                        // WebView2 can render a native video document after aborting the initial HTTP load.
                        try
                        {
                            string result = await browser.ExecuteScriptAsync(
                                "document.contentType.startsWith('video/') && document.querySelector('video') !== null");
                            nativeVideo = !disposed && result == "true" &&
                                string.Equals(source, browser.Source, StringComparison.Ordinal);
                        }
                        catch (Exception error)
                        {
                            if (!disposed) Debug.WriteLine("LCD direct video: " + error.Message);
                        }
                    }
                    if (disposed || !pageAddress.NavigationCompleted(args, source, nativeVideo)) return;
                    UpdateFullscreen(browser.ContainsFullScreenElement);
                    Volatile.Write(ref status, args.IsSuccess || nativeVideo ||
                        args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled
                        ? null : new LcdText("Страница не загрузилась", "Page failed to load", args.WebErrorStatus.ToString()));
                };
                browser.ProcessFailed += (_, args) =>
                {
                    if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                        args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                    {
                        pageAddress.ResetDocument();
                        canGoBack = canGoForward = false;
                        historyIntent = -1;
                        sharedMedia?.DocumentChanged();
                        UpdateFullscreen(false);
                    }
                    Volatile.Write(ref status, new LcdText("Сбой браузера", "Browser error", args.ProcessFailedKind.ToString()));
                };
                if (sharedMedia != null) await sharedMedia.AttachAsync(browser);
                await LcdBrowserExtensions.InstallAsync(browser.Profile, dataDirectory, sharedMedia != null);
                if (disposed) return;
                capture = new WindowFrameCapture(Viewport);
                preview = new MemoryStream();
                // WebView2 needs controller focus to honor fullscreen from forwarded mouse clicks.
                controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
                browser.Navigate(initialAddress);
            }
            catch (Exception error)
            {
                SetError("Запуск WebView2", "Starting WebView2", error);
                Volatile.Write(ref fullscreen, false);
                browser = null;
            }
            finally
            {
                initialized = true;
                initializing = false;
            }
        }

        async void UpdateSharedMedia(long now)
        {
            workingShared = true;
            try { await sharedMedia.SynchronizeAsync(now); }
            catch (Exception error) { if (!disposed) Debug.WriteLine("LCD shared playback: " + error.Message); }
            finally { workingShared = false; }
        }

        void UpdateFullscreen(bool active)
        {
            if (disposed || fullscreen == active) return;
            Volatile.Write(ref fullscreen, active);
            nextFrame = 0;
            Volatile.Read(ref wake)?.Signal();
            YouTubePlugin.Log("LCD surface browser fullscreen " + (active ? "entered." : "exited."));
        }

        async void RunCommands()
        {
            workingInput = true;
            try
            {
                for (int i = 0; i < 16 && !disposed && TakeCommand(out var command); i++)
                {
                    switch (command.Type)
                    {
                        case Command.Navigate:
                            historyIntent = -1;
                            string navigation = sharedMedia == null ? command.Text : sharedMedia.UserNavigation(command.Text);
                            if (navigation != null) browser.Navigate(navigation);
                            break;
                        case Command.History:
                            if (!HistoryAllowed || command.Number != Volatile.Read(ref historyRole) ||
                                !(command.Down ? browser.CanGoForward : browser.CanGoBack)) break;
                            historyIntent = command.Number;
                            if (command.Down) browser.GoForward(); else browser.GoBack();
                            break;
                        case Command.ExitFullscreen:
                            await browser.ExecuteScriptAsync("if (document.fullscreenElement) document.exitFullscreen();");
                            break;
                        case Command.ToggleFullscreen:
                            if (sharedMedia != null) await sharedMedia.ToggleFullscreenAsync();
                            break;
                        case Command.Watch:
                            sharedMedia?.BeginWatching();
                            nextShared = 0;
                            break;
                        case Command.Key:
                            if (sharedMedia != null && !sharedMedia.CanSendPageInput && command.Down) break;
                            if (sharedMedia != null && command.Down)
                                await sharedMedia.ArmAsync(-1, -1, Quote(BrowserKeyName(command.Number)));
                            await SendBrowserKey(command.Number, command.Down);
                            break;
                        case Command.Text:
                            if (sharedMedia == null || sharedMedia.CanSendPageInput)
                                await browser.CallDevToolsProtocolMethodAsync("Input.insertText", "{\"text\":" + Quote(command.Text) + "}");
                            break;
                        default:
                            if (sharedMedia != null && !sharedMedia.CanSendPageInput &&
                                !(command.Type == Command.Button && !command.Down && buttonDown)) break;
                            if (sharedMedia != null && command.Type == Command.Button)
                                await sharedMedia.ArmAsync(command.Location.X, command.Location.Y, "''");
                            await SendBrowserPointer(command);
                            break;
                    }
                }
            }
            catch (Exception error)
            {
                // A page change can end the outstanding input target for the previous document.
                if (!disposed) Debug.WriteLine("LCD surface input: " + error.Message);
            }
            finally { workingInput = false; }
        }

        bool TakeCommand(out BrowserCommand command)
        {
            lock (gate)
            {
                if (commands.Count > 0) { command = commands.Dequeue(); return true; }
                command = new BrowserCommand(Command.Move) { Location = pointer };
                bool updated = movePending;
                movePending = false;
                return updated;
            }
        }

        Task<string> SendBrowserPointer(BrowserCommand command)
        {
            string type = "mouseMoved";
            string extra = "";
            if (command.Type == Command.Button)
            {
                buttonDown = command.Down;
                type = buttonDown ? "mousePressed" : "mouseReleased";
                extra = ",\"button\":\"left\",\"clickCount\":1";
            }
            else if (command.Type == Command.Scroll)
            {
                type = "mouseWheel";
                extra = ",\"deltaX\":0,\"deltaY\":" + (-command.Number).ToString(CultureInfo.InvariantCulture);
            }
            string args = string.Format(CultureInfo.InvariantCulture,
                "{{\"type\":\"{0}\",\"x\":{1},\"y\":{2},\"buttons\":{3},\"modifiers\":{4}{5}}}",
                type, command.Location.X, command.Location.Y, buttonDown ? 1 : 0, modifiers, extra);
            return browser.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", args);
        }

        Task<string> SendBrowserKey(int code, bool down)
        {
            string key = BrowserKeyName(code);
            switch (key)
            {
                case "Alt": SetModifier(1, down); break;
                case "Control": SetModifier(2, down); break;
                case "Meta": SetModifier(4, down); break;
                case "Shift": SetModifier(8, down); break;
            }
            string type = down ? (code == 13 ? "keyDown" : "rawKeyDown") : "keyUp";
            string text = down && code == 13 ? ",\"text\":\"\\r\",\"unmodifiedText\":\"\\r\"" : "";
            string args = string.Format(CultureInfo.InvariantCulture,
                "{{\"type\":\"{0}\",\"key\":{1},\"windowsVirtualKeyCode\":{2},\"nativeVirtualKeyCode\":{2},\"modifiers\":{3}{4}}}",
                type, Quote(key), code, modifiers, text);
            return browser.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", args);
        }

        void SetModifier(int modifier, bool down)
        {
            if (down) modifiers |= modifier;
            else modifiers &= ~modifier;
        }

        static string BrowserKeyName(int code)
        {
            switch (code)
            {
                case 8: return "Backspace";
                case 9: return "Tab";
                case 13: return "Enter";
                case 16: case 160: case 161: return "Shift";
                case 17: case 162: case 163: return "Control";
                case 18: case 164: case 165: return "Alt";
                case 27: return "Escape";
                case 32: return " ";
                case 33: return "PageUp";
                case 34: return "PageDown";
                case 35: return "End";
                case 36: return "Home";
                case 37: return "ArrowLeft";
                case 38: return "ArrowUp";
                case 39: return "ArrowRight";
                case 40: return "ArrowDown";
                case 45: return "Insert";
                case 46: return "Delete";
                case 91: case 92: return "Meta";
            }
            if (code >= 'A' && code <= 'Z') return ((char)(code - 'A' + 'a')).ToString();
            return code >= '0' && code <= '9' ? ((char)code).ToString() : "Unidentified";
        }

        static string Quote(string value)
        {
            var json = new StringBuilder(value.Length + 2).Append('"');
            foreach (char character in value)
            {
                if (character == '"' || character == '\\') json.Append('\\').Append(character);
                else if (character < ' ' || char.IsSurrogate(character))
                    json.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                else json.Append(character);
            }
            return json.Append('"').ToString();
        }

        void CaptureFrame(long now)
        {
            byte[] pixels = RentBuffer();
            try
            {
                if (capture.TryCapture(host.Handle, pixels, Viewport, out uint digest, out bool hasColor) &&
                    (hasColor || receivedFrame))
                {
                    if (PublishFrame(pixels, digest)) pixels = null;
                }
                else if (now >= nextPreview)
                {
                    nextPreview = now + Stopwatch.Frequency / 2;
                    CapturePreview();
                }
            }
            catch (Exception error) { SetError("Снимок страницы", "Page capture", error); }
            finally { ReturnFrame(pixels); }
        }

        async void CapturePreview()
        {
            workingPreview = true;
            byte[] pixels = null;
            try
            {
                preview.SetLength(0);
                await browser.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, preview);
                if (disposed) return;
                preview.Position = 0;
                pixels = RentBuffer();
                using (var image = new Bitmap(preview))
                {
                    uint digest = WindowFrameCapture.DecodeBitmap(image, pixels, Viewport, out _);
                    if (PublishFrame(pixels, digest)) pixels = null;
                }
            }
            catch (Exception error) { if (!disposed) Debug.WriteLine("LCD surface preview: " + error.Message); }
            finally
            {
                ReturnFrame(pixels);
                workingPreview = false;
            }
        }

        byte[] RentBuffer()
        {
            lock (gate)
                if (buffers.Count > 0) return buffers.Pop();
            return new byte[BufferLength];
        }

        bool PublishFrame(byte[] pixels, uint digest)
        {
            if (receivedFrame && frameDigest == digest) return false;
            lock (gate)
            {
                if (disposed) return false;
                if (latestFrame != null && buffers.Count < 3) buffers.Push(latestFrame);
                latestFrame = pixels;
            }
            receivedFrame = true;
            frameDigest = digest;
            return true;
        }

        void SetError(string russian, string english, Exception error)
        {
            Volatile.Write(ref status, new LcdText(russian, english, error.Message));
            YouTubePlugin.Log("LCD surface browser " + english + ": " + error.Message);
        }

        static void CloseController(CoreWebView2Controller closing)
        {
            try { closing.Close(); }
            catch (InvalidOperationException) { /* The native window already closed. */ }
            catch (COMException) { /* The runtime process disconnected. */ }
        }

        enum Command { Navigate, History, ExitFullscreen, ToggleFullscreen, Watch, Move, Button, Scroll, Text, Key }

        struct BrowserCommand
        {
            public readonly Command Type;
            public readonly bool Down;
            public readonly int Number;
            public readonly string Text;
            public Point Location;

            public BrowserCommand(Command type, bool down = false, int number = 0, string text = null)
            {
                Type = type;
                Down = down;
                Number = number;
                Text = text;
                Location = System.Drawing.Point.Empty;
            }
        }
    }
}
