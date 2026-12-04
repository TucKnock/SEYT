using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Sandbox.Game;
using Sandbox.Game.Gui;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Screens;
using Sandbox.Graphics.GUI;
using Sandbox.ModAPI;
using VRage;
using VRage.FileSystem;
using VRage.Game.GUI.TextPanel;
using VRage.Game.Localization;
using VRage.Game.ModAPI;
using VRage.Input;
using VRage.ModAPI;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;
using IMyInput = VRage.Input.IMyInput;

namespace ELD.LcdYouTube
{
    public sealed class YouTubePlugin : IHandleInputPlugin
    {
        const long StateChannel = 0x454C4459544C4341;
        const long RequestChannel = 0x454C4459544C4342;
        internal static string AudioScriptPath { get; private set; }
        internal static string BrowserExtensionsPath { get; private set; }
        enum BrowserKeyOrigin { None, Gameplay, Browser }

        readonly HashSet<long> panels = new HashSet<long>();
        readonly HashSet<long> idleViews = new HashSet<long>();
        readonly Dictionary<long, string> lastPages = new Dictionary<long, string>();
        readonly List<IMyPlayer> browserPlayers = new List<IMyPlayer>();
        readonly LcdAim aiming = new LcdAim();
        readonly LcdCinema cinema = new LcdCinema();
        LcdSharedViewing sharedViewing;
        IMyUtilities gateway;
        IMySession session;
        LcdRemoteGrip remoteGrip;
        IMyInput blockedUseInput, blockedPrimaryInput;
        LcdPlaybackPreferences preferences;
        LcdSurfaceBrowserView browser;
        LcdBrowserInputScreen browserInput;
        IMyTextPanel browserPanel;
        BrowserKeyOrigin browserKeyOrigin;
        string generation, loaderPath;
        long nextRequest, nextIdleView, nextError, nextBrowserOpen;
        ulong namedOwner;
        string ownerName;
        const double WatchRange = 35;
        readonly Dictionary<long,long> probes = new Dictionary<long,long>();
        int nextProbePanel;
        long offeredPanel, nextProbe;
        bool passiveBrowser;
        bool remoteBrowserInput;

        // Pulsar calls this with the paths resolved from the PluginHub manifest.
        public void LoadAssets(IReadOnlyDictionary<string, string> assets)
        {
            AudioScriptPath = assets.TryGetValue("AudioScript", out string audio) ? audio : null;
            BrowserExtensionsPath = assets.TryGetValue("BrowserExtensions", out string extensions) ? extensions : null;
        }

        public void Init(object gameInstance)
        {
            sharedViewing = new LcdSharedViewing(message => gateway?.SendModMessage(RequestChannel, message));
            string folder = Path.GetDirectoryName(typeof(YouTubePlugin).Assembly.Location);
            loaderPath = Path.Combine(folder, "WebView2Loader.dll");
            if (!File.Exists(loaderPath)) loaderPath = Path.Combine(folder, "runtimes", "win-x64", "native", "WebView2Loader.dll");
            Log("Pulsar LCD browser initialized.");
        }

        public void HandleInput()
        {
            ReleaseInputBlocks();
            if (session == null || session != MyAPIGateway.Session) return;
            var input = MyInput.Static;
            if (input == null) return;
            if (input.IsNewLeftMousePressed() && IsGameplay())
            {
                var engineer = ControlledEngineer();
                if (IsRemoteEquipped(engineer))
                {
                    BlockControl(input, MyControlsSpace.PRIMARY_TOOL_ACTION, ref blockedPrimaryInput);
                    TryUseRemote(engineer, session.Camera);
                    return;
                }
                // With empty hands, the game can route primary action to the panel's standard editor.
                if (NativeUseOwner(LocalEngineer()) is IMyTextPanel clicked &&
                    (CanOpen(clicked) || LcdCinema.IsMirror(clicked.BlockDefinition.SubtypeId)))
                    BlockControl(input, MyControlsSpace.PRIMARY_TOOL_ACTION, ref blockedPrimaryInput);
            }

            if (input.IsNewKeyPressed(MyKeys.F))
                browserKeyOrigin = browserInput != null ? BrowserKeyOrigin.Browser :
                    IsGameplay() ? BrowserKeyOrigin.Gameplay : BrowserKeyOrigin.None;
            if (!input.IsNewKeyReleased(MyKeys.F)) return;
            BrowserKeyOrigin origin = browserKeyOrigin;
            browserKeyOrigin = BrowserKeyOrigin.None;
            // USE also fires on release, even if Escape closed the browser during the key press.
            if (origin == BrowserKeyOrigin.Browser)
            {
                BlockControl(input, MyControlsSpace.USE, ref blockedUseInput);
                return;
            }
            if (origin != BrowserKeyOrigin.Gameplay || browserInput != null || !IsGameplay()) return;
            var character = LocalEngineer();
            var camera = session.Camera;
            if (character == null || camera == null) return;
            var nativeOwner = NativeUseOwner(character);
            var panel = nativeOwner == null ? FindAim(character, camera) : nativeOwner as IMyTextPanel;
            if (panel != null && LcdCinema.IsMirror(panel.BlockDefinition.SubtypeId))
            {
                BlockControl(input, MyControlsSpace.USE, ref blockedUseInput);
                return;
            }
            if (CanOpen(panel) && TryOpen(panel))
                BlockControl(input, MyControlsSpace.USE, ref blockedUseInput);
        }

        public void Update()
        {
            long now = DateTime.UtcNow.Ticks;
            try
            {
                ReleaseInputBlocks();
                bool russian = MyLanguage.Instance.CurrentLanguage == MyLanguagesEnum.Russian;
                if (LcdText.Russian != russian)
                {
                    LcdText.Russian = russian;
                    idleViews.Clear();
                }
                var world = MyAPIGateway.Session;
                if (world != session)
                {
                    LcdRemoteGrip.UpdateAttachment(ref remoteGrip, null);
                    ResetPanels();
                    lastPages.Clear();
                    session = world;
                }
                var utilities = MyAPIGateway.Utilities;
                if (utilities != gateway)
                {
                    ResetPanels();
                    gateway?.UnregisterMessageHandler(StateChannel, Receive);
                    gateway = utilities;
                    gateway?.RegisterMessageHandler(StateChannel, Receive);
                }
                if (gateway == null || session == null || gateway.IsDedicated)
                {
                    LcdRemoteGrip.UpdateAttachment(ref remoteGrip, null);
                    return;
                }
                LcdRemoteGrip.UpdateAttachment(ref remoteGrip, ControlledEngineer() as MyCharacter);
                if (preferences == null)
                {
                    string profile = Profile();
                    preferences = new LcdPlaybackPreferences(Path.Combine(profile, "playback-preferences.cfg"));
                    aiming.LoadRemoteRange(Path.Combine(profile, "remote-range.txt"));
                }
                preferences.Save(now);
                UpdateCinema(now);
                if (panels.Count == 0 && now >= nextRequest)
                {
                    nextRequest = now + 2 * TimeSpan.TicksPerSecond;
                    gateway.SendModMessage(RequestChannel, new[] { "v1", "request" });
                }
                if (browser != null)
                {
                    if (sharedViewing.Unavailable || !CanOpen(browserPanel) || passiveBrowser && !NearDisplay(browserPanel)) StopBrowser();
                    else
                    {
                        if (browserInput != null)
                        {
                            var engineer = remoteBrowserInput ? ControlledEngineer() : LocalEngineer();
                            double reach = remoteBrowserInput ? aiming.RemoteRange : LcdAim.Reach;
                            if (engineer == null || session.Camera == null ||
                                remoteBrowserInput && !IsRemoteEquipped(engineer) ||
                                !LcdAim.IsWithinReach(browserPanel, engineer, reach))
                                ReleaseBrowserInput();
                        }
                        sharedViewing.Tick(browser, MyAPIGateway.Multiplayer?.MyId ?? 0,
                            SharedOwnerName, ReleaseBrowserInput, now);
                        browser.SetSpeakerGain(cinema.SpeakerGain);
                        browser.Render();
                    }
                }
                cinema.Render(browserPanel?.EntityId ?? 0, browser);
                sharedViewing.TickWithoutView();
                if (sharedViewing.Enabled && browser == null && session.Camera != null)
                {
                    if (offeredPanel != 0)
                    {
                        var panel = FindPanel(offeredPanel);
                        offeredPanel = 0;
                        if (NearDisplay(panel)) TryOpen(panel, true);
                    }
                    if (browser == null && now >= nextProbe)
                    {
                        nextProbe = now + 2 * TimeSpan.TicksPerSecond;
                        ProbeDisplays();
                    }
                }
                if (now >= nextIdleView && session.Camera != null)
                {
                    nextIdleView = now + TimeSpan.TicksPerSecond / 2;
                    foreach (long id in panels)
                    {
                        if (id == browserPanel?.EntityId || idleViews.Contains(id)) continue;
                        var panel = FindPanel(id);
                        if (CanOpen(panel) && Vector3D.DistanceSquared(panel.GetPosition(), session.Camera.Position) <= 100 * 100)
                            DrawIdle(panel);
                    }
                }
            }
            catch (Exception error)
            {
                if (now < nextError) return;
                nextError = now + 5 * TimeSpan.TicksPerSecond;
                Log("Client update failed: " + error);
            }
        }

        void UpdateCinema(long now)
        {
            var camera = session.Camera;
            if (camera == null) return;
            var player = session.LocalHumanPlayer;
            Vector3D listener = player?.Character?.GetHeadMatrix(true).Translation ?? camera.Position;
            cinema.Refresh(now, panels, browserPanel?.EntityId ?? 0, player?.IdentityId ?? 0, camera.Position, listener);
        }

        bool NearDisplay(IMyTextPanel panel) => session?.Camera != null && CanOpen(panel) &&
            (Vector3D.DistanceSquared(panel.GetPosition(), session.Camera.Position) <= WatchRange * WatchRange || cinema.IsNear(panel.EntityId));

        void ProbeDisplays()
        {
            var nearby = new List<IMyTextPanel>();
            foreach (long id in panels)
            {
                var panel = FindPanel(id);
                if (NearDisplay(panel)) nearby.Add(panel);
            }
            nearby.Sort((a,b) => Vector3D.DistanceSquared(a.GetPosition(), session.Camera.Position)
                .CompareTo(Vector3D.DistanceSquared(b.GetPosition(), session.Camera.Position)));
            probes.Clear();
            if (nearby.Count == 0) return;
            for (int i = 0; i < Math.Min(4, nearby.Count); i++)
            {
                var panel = nearby[(nextProbePanel+i)%nearby.Count];
                long token = ++nextBrowserOpen;
                probes[panel.EntityId] = token;
                gateway.SendModMessage(RequestChannel, new[] { "share-v1", "probe",
                    panel.EntityId.ToString(CultureInfo.InvariantCulture), token.ToString(CultureInfo.InvariantCulture) });
            }
            nextProbePanel = (nextProbePanel+4)%nearby.Count;
        }

        bool TryOpen(IMyTextPanel panel, bool passive = false)
        {
            bool resume = browser != null && browserPanel == panel;
            bool shared = sharedViewing.Enabled;
            try
            {
                if (preferences == null) return false;
                lastPages.TryGetValue(panel.EntityId, out string address);
                LcdCinema.Configure(panel);
                if (!resume)
                {
                    StopBrowser();
                    string profile = shared ? "BrowserSurfaceShared" : "BrowserSurface";
                    browser = new LcdSurfaceBrowserView(panel, Path.Combine(Profile(), profile), loaderPath,
                        () =>
                        {
                            preferences.ToggleMute();
                            return preferences.Volume == 0;
                        }, shared ? null : address, preferences.Volume == 0, shared, preferences);
                    browserPanel = panel;
                }
                var view = browser;
                passiveBrowser = passive;
                if (passive)
                {
                    sharedViewing.Watch(panel.EntityId, ++nextBrowserOpen);
                    return true;
                }
                LcdBrowserInputScreen input = null;
                input = new LcdBrowserInputScreen(panel.EntityId, view.Move, view.Click, view.Scroll,
                    view.Text, view.Key, () => OnBrowserInputClosed(input), pixels =>
                    {
                        var camera = session?.Camera;
                        return camera != null && !panel.Closed ?
                            LcdAim.ProjectPointer(panel, camera, pixels, remoteBrowserInput) : new Vector2(float.NaN);
                    });
                browserInput = input;
                if (shared)
                {
                    view.SetSharedRole(false, true, null);
                    sharedViewing.Open(panel.EntityId, ++nextBrowserOpen);
                }
                MyGuiSandbox.AddScreen(input);
                Log("LCD " + panel.EntityId + (resume ? " resumed surface browser controls" :
                    " opened surface browser with " + (address == null ? "home" : "remembered page")));
                return true;
            }
            catch (Exception error)
            {
                if (resume) ReleaseBrowserInput();
                else StopBrowser();
                Log("Could not open LCD browser: " + error.Message);
                return false;
            }
        }

        void OnBrowserInputClosed(LcdBrowserInputScreen input)
        {
            if (browserInput != input) return;
            browserInput = null;
            remoteBrowserInput = false;
            sharedViewing.Close();
            browser.EndInteraction();
            Log("LCD " + input.PanelId + " released surface browser controls");
        }

        void ReleaseBrowserInput()
        {
            var input = browserInput;
            if (input == null) return;
            OnBrowserInputClosed(input);
            input.CloseScreen();
        }

        void StopBrowser()
        {
            var view = browser;
            if (view == null) return;
            var panel = browserPanel;
            if (!sharedViewing.Enabled && panel != null && view.LastPage is string address) lastPages[panel.EntityId] = address;
            try { ReleaseBrowserInput(); }
            finally
            {
                sharedViewing.Leave();
                browser = null;
                browserPanel = null;
                view.Dispose();
            }
            if (CanOpen(panel)) DrawIdle(panel);
        }

        IMyTextPanel FindAim(IMyCharacter character, IMyCamera camera)
        {
            IMyTextPanel nearest = null;
            double bestDistance = double.PositiveInfinity;
            foreach (long id in panels)
            {
                var panel = FindPanel(id);
                if (!CanOpen(panel) || Vector3D.DistanceSquared(panel.GetPosition(), camera.Position) > 18 * 18 ||
                    !LcdAim.Project(panel, camera, out _, out double distance) || distance >= bestDistance ||
                    !aiming.IsClear(panel, character, camera, distance)) continue;
                nearest = panel;
                bestDistance = distance;
            }
            return nearest;
        }

        bool TryUseRemote(IMyCharacter character, IMyCamera camera)
        {
            if (browserInput != null || camera == null || !IsRemoteEquipped(character)) return false;
            var panel = FindRemoteTarget(camera.Position, camera.WorldMatrix.Forward, character);
            if (panel == null || !TryOpen(panel)) return false;
            remoteBrowserInput = true;
            return true;
        }

        IMyTextPanel FindRemoteTarget(Vector3D from, Vector3D direction, IMyCharacter character)
        {
            IMyTextPanel nearest = null;
            double cameraOffset = Vector3D.Distance(from, character.GetHeadMatrix(true).Translation);
            double bestDistance = double.PositiveInfinity;
            foreach (long id in panels)
            {
                var panel = FindPanel(id);
                if (panel == null || panel.Closed || !LcdCinema.IsSource(panel.BlockDefinition.SubtypeId) ||
                    !aiming.ProjectRemote(panel, from, direction, cameraOffset, out double distance) || distance >= bestDistance) continue;
                nearest = panel;
                bestDistance = distance;
            }
            return CanOpen(nearest) && aiming.IsRemoteClear(nearest, character, from, from + direction * bestDistance)
                ? nearest : null;
        }

        static IMyTextPanel FindPanel(long id) => MyAPIGateway.Entities.TryGetEntityById(id, out IMyEntity entity)
            ? entity as IMyTextPanel : null;

        bool CanOpen(IMyTextPanel panel)
        {
            long identity = session?.LocalHumanPlayer?.IdentityId ?? 0;
            return identity > 0 && panel != null && !panel.Closed && panel.IsWorking &&
                LcdCinema.IsSource(panel.BlockDefinition.SubtypeId) && panels.Contains(panel.EntityId) && panel.HasPlayerAccess(identity);
        }

        void DrawIdle(IMyTextPanel panel)
        {
            LcdCinema.Configure(panel);
            Vector2 center = panel.TextureSize / 2;
            using (var draw = panel.DrawFrame())
            {
                draw.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple", center, panel.SurfaceSize, Color.Black));
                var label = MySprite.CreateText(LcdText.Translate("F — открыть браузер", "F — open browser"),
                    "White", Color.White, .6f, TextAlignment.CENTER);
                label.Position = center - new Vector2(0, 11);
                draw.Add(label);
            }
            (panel as MyTextPanel)?.UpdateScreen();
            idleViews.Add(panel.EntityId);
        }

        void Receive(object message)
        {
            if (!(message is string[] parts) || parts.Length < 3) return;
            if (parts[0] == "share-v1")
            {
                if (parts[1] == "available" && parts.Length == 4 && browser == null && offeredPanel == 0 &&
                    long.TryParse(parts[2], out long offer) && long.TryParse(parts[3], out long token) &&
                    probes.TryGetValue(offer, out long waiting) && token == waiting) offeredPanel = offer;
                sharedViewing.Receive(parts);
                return;
            }
            if (parts[0] != "v1" || string.IsNullOrEmpty(parts[2])) return;
            if (parts[1] == "reset" && parts.Length == 3)
            {
                if (generation == parts[2]) return;
                ResetPanels();
                generation = parts[2];
                return;
            }
            if (generation != parts[2] || parts.Length < 5 || parts[4] != "0" ||
                !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0) return;
            if (parts[1] == "screen" && parts.Length == 8) panels.Add(id);
            if (parts[1] == "accessory" && parts.Length == 5) cinema.Register(id);
            if (parts[1] == "remove" && parts.Length == 5)
            {
                panels.Remove(id);
                cinema.Remove(id);
                idleViews.Remove(id);
                if (browserPanel?.EntityId == id) StopBrowser();
            }
        }

        string SharedOwnerName(ulong player)
        {
            if (namedOwner != player)
            {
                browserPlayers.Clear();
                MyAPIGateway.Players?.GetPlayers(browserPlayers, candidate => candidate.SteamUserId == player);
                namedOwner = player;
                ownerName = browserPlayers.Count > 0 ? browserPlayers[0].DisplayName : null;
                browserPlayers.Clear();
            }
            return ownerName ?? LcdText.Translate("Другой игрок", "Another player");
        }

        static IMyEntity NativeUseOwner(IMyCharacter character) =>
            (character as MyCharacter)?.GetDetectorComponent()?.UseObject?.Owner;

        IMyCharacter LocalEngineer()
        {
            var character = ControlledEngineer();
            return character?.EquippedTool == null ? character : null;
        }

        IMyCharacter ControlledEngineer()
        {
            var character = session.Player?.Character;
            return character != null && !character.IsDead &&
                character.UsingEntity == null && session.ControlledObject == character ? character : null;
        }

        static bool IsRemoteEquipped(IMyCharacter character) =>
            character is MyCharacter engineer && engineer.EquippedTool != null &&
            engineer.HandItemDefinition?.Id.SubtypeName == "ELD_LcdRemote";

        static bool IsGameplay()
        {
            var gui = MyAPIGateway.Gui;
            return gui != null && MyAPIGateway.CubeBuilder?.IsActivated != true && !gui.IsCursorVisible && !gui.ChatEntryVisible &&
                MyGuiScreenGamePlay.Static != null && MyScreenManager.GetScreenWithFocus() == MyGuiScreenGamePlay.Static;
        }

        static void BlockControl(IMyInput input, MyStringId control, ref IMyInput owner)
        {
            if (input.IsControlBlocked(control)) return;
            input.SetControlBlock(control, true);
            owner = input;
        }

        void ReleaseInputBlocks()
        {
            blockedUseInput?.SetControlBlock(MyControlsSpace.USE, false);
            blockedPrimaryInput?.SetControlBlock(MyControlsSpace.PRIMARY_TOOL_ACTION, false);
            blockedUseInput = null;
            blockedPrimaryInput = null;
        }

        void ResetPanels()
        {
            ReleaseInputBlocks();
            browserKeyOrigin = BrowserKeyOrigin.None;
            panels.Clear();
            idleViews.Clear();
            cinema.Reset();
            StopBrowser();
            sharedViewing?.Reset();
            namedOwner = 0;
            ownerName = null;
            generation = null;
            nextRequest = nextIdleView = 0;
            nextProbe = offeredPanel = 0;
            probes.Clear();
        }

        public void Dispose()
        {
            LcdRemoteGrip.UpdateAttachment(ref remoteGrip, null);
            preferences?.Save(long.MaxValue);
            gateway?.UnregisterMessageHandler(StateChannel, Receive);
            ResetPanels();
            lastPages.Clear();
            gateway = null;
            session = null;
        }

        static string Profile() => Path.Combine(MyFileSystem.UserDataPath, "ELD.YouTubeLCD");

        internal static void Log(string message) => MyLog.Default.WriteLineAndConsole("[ELD.YouTubeLCD] " + message);
    }
}
