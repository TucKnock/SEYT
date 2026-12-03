using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Sandbox.Game.Entities.Blocks;
using Sandbox.ModAPI;
using VRage;
using VRage.Game.GUI.TextPanel;
using VRage.Game.ModAPI;
using VRage.Input;
using VRageMath;

namespace ELD.LcdYouTube
{
    internal sealed class LcdSurfaceBrowserView : IDisposable
    {
        const float Header = .104f, HeaderButtonHeight = .075f;
        const float HomeX = .95f, BackX = .05f, AddressScale = .50f, RoleX = .044f;
        const float ControlsHeight = .094f;
        const float VolumeStart = .49f, VolumeEnd = .665f, SharedSoundX = .76f, FullscreenStart = .83f;
        const float WatchLeft = .345f, WatchRight = .655f, WatchTop = .441f, WatchBottom = .559f;
        static readonly Color Chrome = new Color(19, 19, 20);
        static readonly Color Field = new Color(47, 48, 49);
        static readonly Color Accent = new Color(235, 220, 186);
        static readonly Color Muted = new Color(186, 187, 189);

        readonly LcdSurfaceBrowser browser;
        readonly IMyTextPanel panel;
        readonly Func<bool> toggleMute;
        readonly bool shared;
        readonly LcdPlaybackPreferences localPreferences;
        readonly StringBuilder edit = new StringBuilder();
        readonly StringBuilder labelMeasure = new StringBuilder();
        readonly HashSet<MyKeys> pageKeys = new HashSet<MyKeys>();
        IMyGeneratedTexture texture;
        Vector2 pointer = new Vector2(float.NaN);
        PendingPaste pendingPaste;
        string renderedAddress, renderedStatus;
        string measuredAddressSource, measuredAddress;
        string controllerName, measuredRole, volumeLabel;
        float measuredAddressWidth;
        bool measuredAddressTail;
        int frameRevision, focusRevision;
        bool editingAddress, selectAddress, pressingPage, fullscreen, muted, dirty = true;
        bool interacting, canControl, adjustingVolume, renderedWatch, renderedBack, renderedForward, renderedRussian;
        double volume;

        public LcdSurfaceBrowserView(IMyTextPanel panel, string dataPath, string loaderPath, Func<bool> toggleMute,
            string initialAddress, bool muted, bool shared = false, LcdPlaybackPreferences localPreferences = null)
        {
            this.panel = panel;
            this.toggleMute = toggleMute;
            this.muted = muted;
            this.shared = shared;
            this.localPreferences = localPreferences;
            browser = new LcdSurfaceBrowser(dataPath, loaderPath, initialAddress, muted, shared);
            if (shared || localPreferences != null) ApplyVolume(localPreferences?.Volume ?? (muted ? 0 : 1));
        }

        public string LastPage => browser.LastPage;
        public LcdSurfaceBrowser Browser => browser;
        public void SetSpeakerGain(double gain) => browser.SetSpeakerGain(gain);
        public string FrameTexture => texture?.Name;
        public int TextureRevision { get; private set; }

        public void SetSharedRole(bool canControl, bool interacting, string controllerName)
        {
            if (!shared) return;
            canControl &= interacting;
            if (this.canControl == canControl && this.interacting == interacting && this.controllerName == controllerName)
                return;
            if (this.canControl != canControl)
            {
                this.canControl = canControl;
                browser.SetSharedControl(canControl);
                if (!canControl) ResetPageInput();
            }
            if (!interacting)
            {
                adjustingVolume = false;
                pointer = new Vector2(-1);
            }
            this.interacting = interacting;
            this.controllerName = controllerName;
            measuredRole = null;
            dirty = true;
        }

        public void EndInteraction()
        {
            if (shared) SetSharedRole(false, false, controllerName);
            ResetPageInput();
            adjustingVolume = false;
            pointer = new Vector2(-1);
            dirty = true;
        }

        void ResetPageInput()
        {
            if (pressingPage) browser.SetButton(false);
            pressingPage = false;
            foreach (MyKeys key in pageKeys) browser.SendKey((int)key, false);
            pageKeys.Clear();
            focusRevision++;
            pendingPaste = null;
            editingAddress = selectAddress = false;
            edit.Clear();
        }

        public void Move(float u, float v)
        {
            if (SamePointer(u, v)) return;
            pointer = new Vector2(u, v);
            dirty = true;
            if (adjustingVolume && VisiblePointer) SetVolumeFromPointer();
            UpdatePagePointer();
        }

        void UpdatePagePointer()
        {
            if (PagePointerAllowed && !adjustingVolume && (HitsPage || pressingPage))
            {
                Vector2 uv = PageCoordinates();
                browser.Point(MathHelper.Clamp(uv.X, 0, 1), MathHelper.Clamp(uv.Y, 0, 1));
            }
        }

        Vector2 PageSize(Vector2 surface)
        {
            var area = surface * new Vector2(1, 1 - PageTop);
            return panel == null || panel.BlockDefinition.SubtypeId == "ELD_YouTubeLCD" ? area : LcdCinema.FitPage(area);
        }

        Vector2 PageCoordinates()
        {
            var surface = panel?.SurfaceSize ?? Vector2.One;
            return new Vector2(.5f) + (pointer - new Vector2(.5f, (1+PageTop)/2)) * surface / PageSize(surface);
        }

        bool SamePointer(float u, float v) => (pointer.X == u || (float.IsNaN(pointer.X) && float.IsNaN(u)))
            && (pointer.Y == v || (float.IsNaN(pointer.Y) && float.IsNaN(v)));

        bool VisiblePointer => pointer.X >= 0 && pointer.X <= 1 && pointer.Y >= 0 && pointer.Y <= 1;
        bool PageInputAllowed => !shared || canControl;
        Vector2 Area => panel?.SurfaceSize ?? new Vector2(2, 1);
        float ButtonStep => .10f * Area.Y / Area.X;
        float ForwardX => BackX + ButtonStep;
        float SoundX => HomeX - ButtonStep;
        float AddressLeft => ForwardX + .60f * ButtonStep;
        float AddressTextX => AddressLeft + .024f;
        float AddressRight => !shared ? SoundX - .60f * ButtonStep : canControl ? HomeX - .60f * ButtonStep : .98f;
        bool LocalConsentPending => shared && browser.IsSharedLocalConsentPending;
        bool PagePointerAllowed => PageInputAllowed || interacting && LocalConsentPending;
        float PageTop => fullscreen ? 0 : Header + (shared ? ControlsHeight : 0);
        float ControlsTop => fullscreen ? 0 : Header;
        bool SharedControlsVisible => shared && (!fullscreen || interacting &&
            (adjustingVolume || VisiblePointer && pointer.Y < ControlsHeight));
        bool HitsSharedControls => SharedControlsVisible && VisiblePointer && pointer.Y >= ControlsTop &&
            pointer.Y < ControlsTop + ControlsHeight;
        bool WatchAvailable => shared && !LocalConsentPending && browser.IsSharedAutoplayBlocked;
        bool HitsWatch => WatchAvailable && pointer.X >= WatchLeft && pointer.X <= WatchRight &&
            pointer.Y >= WatchTop && pointer.Y <= WatchBottom;
        bool HitsCircle(float x, float y)
        {
            var offset = (pointer - new Vector2(x, y)) * Area;
            float radius = HeaderButtonHeight * Area.Y / 2;
            return offset.LengthSquared() <= radius * radius;
        }
        bool HitsPage
        {
            get
            {
                if (!VisiblePointer || pointer.Y < PageTop || HitsSharedControls || HitsWatch) return false;
                var uv = PageCoordinates();
                return uv.X >= 0 && uv.X <= 1 && uv.Y >= 0 && uv.Y <= 1;
            }
        }

        public void Click(bool down)
        {
            if (!down)
            {
                if (pressingPage) browser.SetButton(false);
                pressingPage = false;
                adjustingVolume = false;
                dirty = true;
                return;
            }
            if (!VisiblePointer || shared && !interacting) return;
            if (HitsWatch)
            {
                browser.BeginWatching();
                return;
            }
            if (HitsSharedControls)
            {
                if (pointer.X >= FullscreenStart)
                {
                    if (canControl) browser.ToggleFullscreen();
                }
                else if (HitsCircle(SharedSoundX, ControlsTop + ControlsHeight / 2)) ToggleMute();
                else if (pointer.X >= VolumeStart - .02f && pointer.X <= VolumeEnd + .02f)
                {
                    adjustingVolume = true;
                    SetVolumeFromPointer();
                }
                return;
            }
            if (HitsPage)
            {
                if (!PagePointerAllowed) return;
                if (canControl && browser.ResumeSharedPage()) return;
                editingAddress = false;
                focusRevision++;
                dirty = true;
                pressingPage = true;
                UpdatePagePointer();
                browser.SetButton(true);
            }
            else if (!PageInputAllowed || fullscreen || pointer.Y >= Header) return;
            else if (HitsCircle(BackX, Header / 2)) History(false);
            else if (HitsCircle(ForwardX, Header / 2)) History(true);
            else if (HitsCircle(HomeX, Header / 2)) Navigate(LcdBrowserAddress.Home);
            else if (pointer.X >= AddressLeft && pointer.X <= AddressRight) FocusAddress();
            else if (!shared && HitsCircle(SoundX, Header / 2)) ToggleMute();
        }

        public void Scroll(int delta)
        {
            if (PagePointerAllowed && HitsPage) browser.Scroll(delta);
        }

        public void Text(string input)
        {
            if (!PageInputAllowed || string.IsNullOrEmpty(input)) return;
            if (!editingAddress)
            {
                browser.SendText(input);
                return;
            }
            if (selectAddress) edit.Clear();
            selectAddress = false;
            foreach (char character in input)
                if (edit.Length < LcdBrowserAddress.MaxInputLength && !char.IsControl(character)) edit.Append(character);
            dirty = true;
        }

        public void Key(MyKeys key, bool down)
        {
            if (!down)
            {
                if (pageKeys.Remove(key)) browser.SendKey((int)key, false);
                return;
            }
            if (shared && !interacting) return;
            if (shared && key == MyKeys.F11)
            {
                if (canControl) browser.ToggleFullscreen();
                return;
            }
            bool control = MyInput.Static.IsAnyCtrlKeyPressed();
            if (control && key == MyKeys.M)
            {
                ToggleMute();
                return;
            }
            if (!PageInputAllowed)
            {
                if (key == MyKeys.Enter && WatchAvailable) browser.BeginWatching();
                return;
            }
            if (MyInput.Static.IsAnyAltKeyPressed() && (key == MyKeys.Left || key == MyKeys.Right))
            {
                History(key == MyKeys.Right);
                return;
            }
            if (control && key == MyKeys.L)
            {
                FocusAddress();
                if (fullscreen)
                {
                    if (shared) browser.ToggleFullscreen();
                    else browser.ExitFullscreen();
                }
                return;
            }
            if (control && key == MyKeys.V)
            {
                ReadPastedText();
                return;
            }
            if (!editingAddress)
            {
                // The browser receives raw key events here. Text() inserts the actual typed characters.
                if (pageKeys.Add(key)) browser.SendKey((int)key, true);
                return;
            }
            if (key == MyKeys.Enter) RequestAddressSubmit();
            else if (control && key == MyKeys.A) selectAddress = true;
            else if (key == MyKeys.Back || key == MyKeys.Delete)
            {
                if (selectAddress) edit.Clear();
                else if (edit.Length > 0) edit.Length--;
                selectAddress = false;
            }
            dirty = true;
        }

        void ToggleMute()
        {
            muted = toggleMute();
            if (shared || localPreferences != null) ApplyVolume(localPreferences?.Volume ?? (muted ? 0 : 1));
            else browser.SetMuted(muted);
            dirty = true;
        }

        void SetVolumeFromPointer()
        {
            double value = Math.Round(MathHelper.Clamp((pointer.X - VolumeStart) / (VolumeEnd - VolumeStart), 0, 1) * 100) / 100;
            if (value == volume) return;
            localPreferences?.SetVolume(value);
            ApplyVolume(localPreferences?.Volume ?? value);
        }

        void ApplyVolume(double value)
        {
            volume = value;
            muted = value == 0;
            volumeLabel = (int)Math.Round(value * 100) + "%";
            browser.SetVolume(value);
            dirty = true;
        }

        void FocusAddress()
        {
            focusRevision++;
            edit.Clear();
            edit.Append(browser.Address);
            editingAddress = selectAddress = dirty = true;
        }

        void Navigate(string address)
        {
            browser.Navigate(address);
            pendingPaste = null;
            editingAddress = false;
            focusRevision++;
            dirty = true;
        }

        void History(bool forward)
        {
            if (!(forward ? browser.CanGoForward : browser.CanGoBack)) return;
            ResetPageInput();
            browser.GoHistory(forward);
            dirty = true;
        }

        void RequestAddressSubmit()
        {
            if (pendingPaste?.FocusRevision == focusRevision) pendingPaste.Submit = true;
            else Navigate(edit.ToString());
        }

        void ReadPastedText()
        {
            var paste = new PendingPaste(focusRevision, editingAddress ? null : browser.Address);
            pendingPaste = paste;
            var clipboardThread = new Thread(paste.ReadClipboard) { IsBackground = true };
            clipboardThread.SetApartmentState(ApartmentState.STA);
            clipboardThread.Start();
        }

        void ApplyPastedText()
        {
            var paste = pendingPaste;
            if (paste == null || !Volatile.Read(ref paste.Ready)) return;
            pendingPaste = null;
            if (paste.FocusRevision != focusRevision || (!editingAddress && paste.Page != browser.Address)) return;
            Text(paste.Text);
            if (paste.Submit) Navigate(edit.ToString());
        }

        public void Render()
        {
            if (renderedRussian != LcdText.Russian)
            {
                renderedRussian = LcdText.Russian;
                measuredRole = null;
                dirty = true;
            }
            bool fullscreenNow = browser.IsFullscreen;
            if (fullscreen != fullscreenNow)
            {
                fullscreen = fullscreenNow;
                if (fullscreen && editingAddress)
                {
                    editingAddress = false;
                    focusRevision++;
                }
                UpdatePagePointer();
                dirty = true;
            }
            ApplyPastedText();
            if (browser.TryTakeFrame(out var frame))
            {
                try
                {
                    var textures = MyAPIGateway.GeneratedTextures;
                    if (texture == null && textures?.IsSupported == true)
                        texture = textures.Create("ELD_Browser", new Vector2I(LcdSurfaceBrowser.Width, LcdSurfaceBrowser.Height));
                    var target = texture?.ByteCount == frame.Length ? texture.BeginUpdate() : null;
                    if (target != null)
                    {
                        Buffer.BlockCopy(frame, 0, target, 0, target.Length);
                        texture.EndUpdate(target);
                        TextureRevision++;
                        dirty = true;
                    }
                }
                finally { browser.ReturnFrame(frame); }
            }
            string address = browser.Address;
            string status = browser.Status;
            bool watch = WatchAvailable;
            bool back = PageInputAllowed && browser.CanGoBack, forward = PageInputAllowed && browser.CanGoForward;
            if (!dirty && renderedAddress == address && renderedStatus == status && renderedWatch == watch &&
                renderedBack == back && renderedForward == forward) return;
            renderedAddress = address;
            renderedStatus = status;
            renderedWatch = watch;
            renderedBack = back;
            renderedForward = forward;
            dirty = false;

            using (var draw = panel.DrawFrame())
            {
                Box(draw, .5f, .5f, 1, 1, Color.Black);
                if (texture != null)
                {
                    draw.Add(MySprite.CreateSprite(texture.Name, Point(.5f, (1 + PageTop) / 2),
                        PageSize(panel.SurfaceSize)));
                    if (!string.IsNullOrEmpty(status) && status != LcdSurfaceBrowser.OpeningStatus)
                    {
                        Box(draw, .5f, .945f, .94f, .072f, Chrome);
                        Label(draw, FitStatus(status), .5f, .921f, .49f, Color.White, TextAlignment.CENTER);
                    }
                }
                else Label(draw, string.IsNullOrEmpty(status) ? LcdSurfaceBrowser.OpeningStatus : FitStatus(status),
                    .5f, .49f, .54f, Muted, TextAlignment.CENTER);

                if (!fullscreen) DrawHeader(draw, address);
                if (SharedControlsVisible) DrawSharedControls(draw);
                if (watch) DrawWatch(draw);
                if (VisiblePointer)
                {
                    Vector2 position = Point(pointer.X, pointer.Y);
                    draw.Add(new MySprite(SpriteType.TEXTURE, "CircleHollow", position, new Vector2(19), Color.Black));
                    draw.Add(new MySprite(SpriteType.TEXTURE, "CircleHollow", position, new Vector2(15), Color.White));
                }
                // The engine repaints its LCD target only after the sprite list changes.
                draw.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple",
                    new Vector2(-8 - (++frameRevision & 1023), -8), Vector2.One, Color.Transparent));
            }
            (panel as MyTextPanel)?.UpdateScreen();
        }

        void DrawHeader(MySpriteDrawFrame draw, string address)
        {
            Box(draw, .5f, Header / 2, 1, Header, Chrome);
            DrawArrow(draw, BackX, -1, renderedBack);
            DrawArrow(draw, ForwardX, 1, renderedForward);
            Color addressColor = editingAddress ? new Color(79, 77, 70) : Field;
            Capsule(draw, (AddressLeft + AddressRight) / 2, AddressRight - AddressLeft, addressColor);
            string display = editingAddress ? edit.ToString() : address;
            if (string.IsNullOrEmpty(display))
                display = LcdText.Translate("Адрес или поиск Google", "Address or Google search");
            HeaderLabel(draw, FitAddress(display), AddressTextX, AddressScale, Color.White, TextAlignment.LEFT);
            if (PageInputAllowed) DrawHome(draw);
            if (!shared) DrawSound(draw, SoundX, Header / 2);
        }

        Color IconDisk(MySpriteDrawFrame draw, float x, float y, bool enabled)
        {
            bool hover = enabled && (interacting || !shared) && VisiblePointer && HitsCircle(x, y);
            Color fill = hover ? Color.White : enabled ? Accent : Field;
            draw.Add(new MySprite(SpriteType.TEXTURE, "Circle", Point(x, y),
                new Vector2(HeaderButtonHeight * Area.Y), fill));
            return fill;
        }

        void Stroke(MySpriteDrawFrame draw, Vector2 center, float x1, float y1, float x2, float y2, Color color, float weight = .047f)
        {
            float size = HeaderButtonHeight * Area.Y;
            var delta = new Vector2(x2 - x1, y2 - y1);
            draw.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple",
                center + size * new Vector2((x1 + x2) / 2, (y1 + y2) / 2),
                size * new Vector2(delta.Length() + weight / 2, weight), color,
                rotation: (float)Math.Atan2(delta.Y, delta.X)));
        }

        void DrawArrow(MySpriteDrawFrame draw, float x, int sign, bool enabled)
        {
            IconDisk(draw, x, Header / 2, enabled);
            Vector2 c = Point(x, Header / 2);
            Color ink = enabled ? Chrome : new Color(132, 134, 136);
            Stroke(draw, c, -.20f * sign, 0, .185f * sign, 0, ink);
            Stroke(draw, c, .02f * sign, -.17f, .19f * sign, 0, ink);
            Stroke(draw, c, .02f * sign, .17f, .19f * sign, 0, ink);
        }

        void DrawSound(MySpriteDrawFrame draw, float x, float y)
        {
            Color fill = IconDisk(draw, x, y, true);
            var c = Point(x, y);
            float size = HeaderButtonHeight * Area.Y;
            // Filled speaker silhouette, flared from the magnet on the left to the mouth.
            draw.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple", c + size * new Vector2(-.126f,0),
                size * new Vector2(.15f,.155f),Chrome));
            draw.Add(new MySprite(SpriteType.TEXTURE, "Triangle", c + size * new Vector2(-.071f,0),
                size * new Vector2(.40f,.24f),Chrome, rotation: -MathHelper.PiOver2));
            if (muted)
            {
                Stroke(draw,c,-.19f,-.218f,.205f,.218f,fill,.108f);
                Stroke(draw,c,-.19f,-.218f,.205f,.218f,Chrome,.055f);
            }
            else
            {
                Stroke(draw,c,.09f,-.09f,.14f,0,Chrome);
                Stroke(draw,c,.14f,0,.09f,.09f,Chrome);
                Stroke(draw,c,.16f,-.153f,.223f,-.075f,Chrome);
                Stroke(draw,c,.223f,-.075f,.236f,0,Chrome);
                Stroke(draw,c,.236f,0,.223f,.075f,Chrome);
                Stroke(draw,c,.223f,.075f,.16f,.153f,Chrome);
            }
        }

        void DrawHome(MySpriteDrawFrame draw)
        {
            Vector2 center = Point(HomeX, Header / 2);
            float diameter = HeaderButtonHeight * panel.SurfaceSize.Y;
            Color fill = IconDisk(draw, HomeX, Header/2, true);
            const float roofAngle = .64f;
            // A house built from native LCD sprites keeps the icon crisp at every screen size.
            draw.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple", center + diameter * new Vector2(-.087f, -.115f),
                diameter * new Vector2(.248f, .054f), Chrome, rotation: -roofAngle));
            draw.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple", center + diameter * new Vector2(.087f, -.115f),
                diameter * new Vector2(.248f, .054f), Chrome, rotation: roofAngle));
            draw.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple", center + diameter * new Vector2(0, .068f),
                diameter * new Vector2(.298f, .248f), Chrome));
            draw.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple", center + diameter * new Vector2(0, .12f),
                diameter * new Vector2(.087f, .148f), fill));
        }

        void DrawSharedControls(MySpriteDrawFrame draw)
        {
            const float roleScale = .46f;
            float y = ControlsTop + ControlsHeight / 2;
            Box(draw, .5f, y, 1, ControlsHeight, Chrome);
            if (measuredRole == null)
            {
                string role = canControl ? LcdText.Translate("Вы ведущий", "You are the host")
                    : string.IsNullOrWhiteSpace(controllerName) ? LcdText.Translate("Общий просмотр", "Shared viewing")
                    : LcdText.Translate("Ведущий · ", "Host · ") + controllerName.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
                measuredRole = FitLabel(role, (.455f - RoleX) * panel.SurfaceSize.X, roleScale, false);
            }
            RowLabel(draw, measuredRole, RoleX, y, roleScale, canControl ? Accent : Muted, TextAlignment.LEFT);

            float thumb = MathHelper.Lerp(VolumeStart, VolumeEnd, (float)volume);
            Box(draw, (VolumeStart + VolumeEnd) / 2, y, VolumeEnd - VolumeStart, .009f, Muted);
            if (thumb > VolumeStart) Box(draw, (VolumeStart + thumb) / 2, y, thumb - VolumeStart, .009f, Accent);
            draw.Add(new MySprite(SpriteType.TEXTURE, "Circle", Point(thumb, y),
                new Vector2(.034f * panel.SurfaceSize.Y), Accent));
            RowLabel(draw, volumeLabel, .704f, y, .40f, Color.White, TextAlignment.CENTER);
            DrawSound(draw, SharedSoundX, y);
            if (canControl)
            {
                Pill(draw, .907f, y, .146f, .065f, Field);
                string label = fullscreen ? LcdText.Translate("Свернуть", "Exit full screen")
                    : LcdText.Translate("На весь LCD", "Full screen");
                RowLabel(draw, label, .907f, y, .43f, Color.White, TextAlignment.CENTER);
            }
        }

        void DrawWatch(MySpriteDrawFrame draw)
        {
            const float y = (WatchTop + WatchBottom) / 2;
            Pill(draw, .5f, y, WatchRight - WatchLeft, WatchBottom - WatchTop, Accent);
            string label = LcdText.Translate("Смотреть", "Watch");
            RowLabel(draw, interacting ? label : "F · " + label, .5f, y, .63f, Chrome, TextAlignment.CENTER);
        }

        static string FitStatus(string status) => status.Length > 90 ? status.Substring(0, 89) + "…" : status;

        Vector2 Point(float x, float y) =>
            panel.TextureSize / 2 + new Vector2(x - .5f, y - .5f) * panel.SurfaceSize;

        void Box(MySpriteDrawFrame draw, float x, float y, float width, float height, Color color) =>
            draw.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple", Point(x, y),
                new Vector2(width, height) * panel.SurfaceSize, color));

        void Capsule(MySpriteDrawFrame draw, float x, float width, Color color) =>
            Pill(draw, x, Header / 2, width, HeaderButtonHeight, color);

        void Pill(MySpriteDrawFrame draw, float x, float y, float width, float height, Color color)
        {
            Vector2 diameter = new Vector2(height * panel.SurfaceSize.Y);
            float middle = width - diameter.X / panel.SurfaceSize.X;
            Box(draw, x, y, middle, height, color);
            draw.Add(new MySprite(SpriteType.TEXTURE, "Circle", Point(x - middle / 2, y), diameter, color));
            draw.Add(new MySprite(SpriteType.TEXTURE, "Circle", Point(x + middle / 2, y), diameter, color));
        }

        void Label(MySpriteDrawFrame draw, string text, float x, float y, float scale, Color color,
            TextAlignment alignment = TextAlignment.LEFT)
        {
            var sprite = MySprite.CreateText(text, "White", color, scale, alignment);
            sprite.Position = Point(x, y);
            draw.Add(sprite);
        }

        void HeaderLabel(MySpriteDrawFrame draw, string text, float x, float scale, Color color,
            TextAlignment alignment) => RowLabel(draw, text, x, Header / 2, scale, color, alignment);

        void RowLabel(MySpriteDrawFrame draw, string text, float x, float centerY, float scale, Color color,
            TextAlignment alignment)
        {
            float lineHeight = MeasureLabel(text, scale).Y;
            Label(draw, text, x, centerY - lineHeight / (2 * panel.SurfaceSize.Y), scale, color, alignment);
        }

        Vector2 MeasureLabel(string text, float scale)
        {
            labelMeasure.Clear();
            labelMeasure.Append(text);
            return panel.MeasureStringInPixels(labelMeasure, "White", scale);
        }

        string FitAddress(string address)
        {
            float right = AddressRight - .025f;
            float width = (right - AddressTextX) * panel.SurfaceSize.X;
            if (measuredAddressSource == address && measuredAddressWidth == width && measuredAddressTail == editingAddress)
                return measuredAddress;

            measuredAddressSource = address;
            measuredAddressWidth = width;
            measuredAddressTail = editingAddress;
            return measuredAddress = FitLabel(address, width, AddressScale, editingAddress);
        }

        string FitLabel(string text, float width, float scale, bool showTail)
        {
            if (MeasureLabel(text, scale).X <= width) return text;
            string fitted = "…";
            int low = 1, high = text.Length - 1;
            while (low <= high)
            {
                int length = (low + high) / 2;
                int boundary = showTail ? text.Length - length : length;
                if (char.IsLowSurrogate(text[boundary])) boundary += showTail ? 1 : -1;
                string candidate = showTail ? "…" + text.Substring(boundary) : text.Substring(0, boundary) + "…";
                if (MeasureLabel(candidate, scale).X <= width)
                {
                    fitted = candidate;
                    low = length + 1;
                }
                else high = length - 1;
            }
            return fitted;
        }

        public void Dispose()
        {
            try { texture?.Dispose(); }
            finally { browser.Dispose(); }
        }

        sealed class PendingPaste
        {
            public readonly int FocusRevision;
            public readonly string Page;
            public bool Ready, Submit;
            public string Text;

            public PendingPaste(int focusRevision, string page)
            {
                FocusRevision = focusRevision;
                Page = page;
            }

            public void ReadClipboard()
            {
                try { Text = MyVRage.Platform.System.Clipboard; }
                catch (System.Runtime.InteropServices.ExternalException) { }
                finally { Volatile.Write(ref Ready, true); }
            }
        }
    }
}
