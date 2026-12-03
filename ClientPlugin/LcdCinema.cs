using System;
using System.Collections.Generic;
using Sandbox.Game.Entities.Blocks;
using Sandbox.ModAPI;
using VRage.Game.GUI.TextPanel;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace ELD.LcdYouTube
{
    internal sealed class LcdCinema
    {
        readonly HashSet<long> accessories = new HashSet<long>();
        readonly List<IMyTextPanel> sources = new List<IMyTextPanel>();
        readonly HashSet<long> nearby = new HashSet<long>();
        readonly Dictionary<long, MirrorDisplay> displays = new Dictionary<long, MirrorDisplay>();
        readonly LcdSpeakerCones cones = new LcdSpeakerCones();
        readonly LcdGoSpectrumDisplay lights = new LcdGoSpectrumDisplay();
        readonly List<long> removed = new List<long>();
        long lastRefresh, activeSource;
        bool hasSpeakers;
        double closestSpeakerSquared;

        sealed class MirrorDisplay
        {
            public IMyTextPanel Panel;
            public long Source, RenderedSource, Refresh;
            public bool CanDisplay;
            public LcdSurfaceBrowserView View;
            public int Revision = -1;
            public string IdleText;
        }

        public static bool IsSource(string subtype) => subtype == "ELD_YouTubeLCD" ||
            subtype == "ELD_LcdCinema3x2" || subtype == "ELD_LcdCinema4x2" || subtype == "ELD_LcdCinema4x3" ||
            subtype == "ELD_LcdCinema5x3";

        public static bool IsMirror(string subtype) => subtype == "ELD_LcdMirror2x1" ||
            subtype == "ELD_LcdMirror3x2" || subtype == "ELD_LcdMirror4x2" || subtype == "ELD_LcdMirror4x3" ||
            subtype == "ELD_LcdMirror5x3";

        public bool IsNear(long sourceId) => nearby.Contains(sourceId);
        public double SpeakerGain => hasSpeakers ? LcdSpeakerAudio.Gain(Math.Sqrt(closestSpeakerSquared)) : 1;

        public void Register(long id) { if (accessories.Add(id)) lastRefresh = 0; }
        public void Remove(long id)
        {
            accessories.Remove(id);
            displays.Remove(id);
            cones.Remove(id);
            lights.Speakers.Remove(id);
            lastRefresh = 0;
        }

        public void Reset()
        {
            accessories.Clear();
            displays.Clear();
            cones.Prune(-1);
            lights.Close();
            nearby.Clear();
            sources.Clear();
            lastRefresh = activeSource = 0;
            hasSpeakers = false;
        }

        public void Refresh(long now, HashSet<long> panelIds, long sourceId, long identity,
            Vector3D camera, Vector3D listener)
        {
            if (sourceId == activeSource && now >= lastRefresh && now - lastRefresh < TimeSpan.TicksPerSecond / 5) return;
            lastRefresh = now;
            activeSource = sourceId;
            nearby.Clear();
            hasSpeakers = false;
            closestSpeakerSquared = double.PositiveInfinity;
            lights.Speakers.Clear();
            if (accessories.Count == 0) return;
            sources.Clear();
            foreach (long id in panelIds)
                if (MyAPIGateway.Entities.TryGetEntityById(id, out IMyEntity entity) && entity is IMyTextPanel panel && !panel.Closed)
                    sources.Add(panel);
            foreach (long id in accessories)
            {
                if (!MyAPIGateway.Entities.TryGetEntityById(id, out IMyEntity entity) ||
                    !(entity is IMyFunctionalBlock device) || device.Closed) continue;
                var source = Resolve(device, sources);
                bool allowed = identity > 0 && device.IsWorking && device.HasPlayerAccess(identity);
                bool available = source != null && identity > 0 && source.IsWorking && source.HasPlayerAccess(identity);
                long binding = source?.EntityId ?? 0;
                if (device is IMyTextPanel mirror)
                {
                    if (Vector3D.DistanceSquared(camera, mirror.GetPosition()) > 120 * 120) continue;
                    if (!displays.TryGetValue(id, out var output))
                        displays.Add(id, output = new MirrorDisplay { Panel = mirror });
                    output.Refresh = now;
                    output.CanDisplay = allowed;
                    output.Source = allowed && available ? binding : 0;
                    if (output.Source != 0 && Vector3D.DistanceSquared(camera, mirror.GetPosition()) <= 35 * 35)
                        nearby.Add(binding);
                }
                else if (binding != 0)
                {
                    double squared = Vector3D.DistanceSquared(listener, device.GetPosition());
                    if (allowed && available && squared < LcdSpeakerAudio.Radius * LcdSpeakerAudio.Radius) nearby.Add(binding);
                    if (binding != sourceId) continue;
                    hasSpeakers = true;
                    if (allowed && available) closestSpeakerSquared = Math.Min(closestSpeakerSquared, squared);
                    if (allowed && available && squared < LcdSpeakerAudio.Radius * LcdSpeakerAudio.Radius)
                    {
                        cones.Track(device as VRage.Game.Entity.MyEntity, device.BlockDefinition.SubtypeId, now);
                        if (device.BlockDefinition.SubtypeId == "ELD_LcdSpeakerCompact")
                            lights.Speakers[id] = device;
                    }
                }
            }
            cones.Prune(now);
            removed.Clear();
            foreach (var item in displays)
                if (item.Value.Refresh != now)
                {
                    if (!item.Value.Panel.Closed && item.Value.View != null) DrawIdle(item.Value, "");
                    removed.Add(item.Key);
                }
            foreach (long id in removed) displays.Remove(id);
        }

        // A terminal rename or Custom Data edit is replicated by the game. Compare within the physical grid.
        internal static IMyTextPanel Resolve(IMyFunctionalBlock device, List<IMyTextPanel> candidates)
        {
            string requested = ReadOption(device.CustomData, "LCD.Source");
            IMyTextPanel best = null;
            double distance = double.PositiveInfinity;
            foreach (var panel in candidates)
            {
                if (panel.CubeGrid != device.CubeGrid || requested != null &&
                    !string.Equals(panel.CustomName, requested, StringComparison.OrdinalIgnoreCase)) continue;
                double d = Vector3D.DistanceSquared((Vector3D)panel.Position, (Vector3D)device.Position);
                if (d < distance || d == distance && (best == null || panel.EntityId < best.EntityId))
                {
                    distance = d;
                    best = panel;
                }
            }
            return best;
        }

        static string ReadOption(string data, string key)
        {
            if (string.IsNullOrEmpty(data) || data.IndexOf(key, StringComparison.OrdinalIgnoreCase) < 0) return null;
            foreach (string line in data.Split('\n'))
            {
                int equals = line.IndexOf('=');
                if (equals < 0 || !string.Equals(line.Substring(0, equals).Trim(), key, StringComparison.OrdinalIgnoreCase)) continue;
                string value = line.Substring(equals+1).Trim();
                return value.Length > 0 ? value : null;
            }
            return null;
        }

        public void Render(long sourceId, LcdSurfaceBrowserView view)
        {
            bool animate = sourceId != 0 && sourceId == activeSource && cones.Active;
            view?.Browser.SetBassRequested(animate);
            lights.Follow(animate ? view?.Browser : null);
            cones.Update(animate ? view?.Browser : null);
            foreach (var output in displays.Values)
            {
                var panel = output.Panel;
                if (panel.Closed) continue;
                if (!output.CanDisplay)
                {
                    if (output.View != null || !string.IsNullOrEmpty(output.IdleText)) DrawIdle(output, "");
                    continue;
                }
                if (output.Source == 0 || output.Source != sourceId || view?.FrameTexture == null)
                {
                    string idle = output.Source == 0
                        ? LcdText.Translate("Нет доступного источника", "No source available")
                        : LcdText.Translate("Ожидание трансляции", "Waiting for playback");
                    if (output.View != null || output.IdleText != idle) DrawIdle(output, idle);
                    continue;
                }
                if (output.View == view && output.RenderedSource == sourceId && output.Revision == view.TextureRevision) continue;
                Configure(panel);
                using (var draw = panel.DrawFrame())
                {
                    var background = MySprite.CreateSprite("SquareSimple", panel.TextureSize / 2, panel.SurfaceSize);
                    background.Color = Color.Black;
                    draw.Add(background);
                    draw.Add(MySprite.CreateSprite(view.FrameTexture, panel.TextureSize / 2, FitPage(panel.SurfaceSize)));
                    MarkFrame(draw, view.TextureRevision);
                }
                (panel as MyTextPanel)?.UpdateScreen();
                output.View = view;
                output.RenderedSource = sourceId;
                output.Revision = view.TextureRevision;
                output.IdleText = null;
            }
        }

        internal static Vector2 FitPage(Vector2 area)
        {
            float scale = Math.Min(area.X / LcdSurfaceBrowser.Width, area.Y / LcdSurfaceBrowser.Height);
            return new Vector2(LcdSurfaceBrowser.Width * scale, LcdSurfaceBrowser.Height * scale);
        }

        internal static void MarkFrame(MySpriteDrawFrame draw, int revision)
        {
            draw.Add(new MySprite(SpriteType.TEXTURE, "SquareSimple", new Vector2(-8 - (revision & 1023), -8),
                Vector2.One, Color.Transparent));
        }

        internal static void Configure(IMyTextPanel panel)
        {
            const string script = "ELD_YT_Surface";
            if (panel.ContentType == ContentType.SCRIPT && panel.Script == script) return;
            panel.ContentType = ContentType.SCRIPT;
            panel.Script = script;
            panel.ScriptBackgroundColor = Color.Black;
        }

        static void DrawIdle(MirrorDisplay output, string message)
        {
            var panel = output.Panel;
            if (message.Length != 0) Configure(panel);
            using (var draw = panel.DrawFrame())
            {
                var fill = MySprite.CreateSprite("SquareSimple", panel.TextureSize / 2, panel.SurfaceSize);
                fill.Color = Color.Black;
                draw.Add(fill);
                if (message.Length > 0)
                {
                    var text = MySprite.CreateText(message, "White", Color.Gray, .5f, TextAlignment.CENTER);
                    text.Position = panel.TextureSize / 2 - new Vector2(0, 10);
                    draw.Add(text);
                }
            }
            (panel as MyTextPanel)?.UpdateScreen();
            output.View = null;
            output.IdleText = message;
        }
    }
}
