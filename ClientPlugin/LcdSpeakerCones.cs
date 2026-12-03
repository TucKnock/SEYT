using System;
using System.Collections.Generic;
using System.Diagnostics;
using VRage.Game.Entity;
using VRageMath;

namespace ELD.LcdYouTube
{
    // Game-thread-only visual state. Each attached cone keeps its authored rest pose.
    internal sealed class LcdSpeakerCones
    {
        enum Driver { Woofer, Midrange, Tweeter }
        const float BassTravel = .050f, PassiveInwardTravel = .090f;
        const float MidOutwardTravel = .042f, MidInwardTravel = .070f, TweeterTravel = .0018f;

        // A camera sees neither a 1 kHz cone cycle nor an 8 kHz dome cycle.
        // Visualize signed changes of measured band energy. A steady tone
        // settles back to center rather than producing a fictitious slow carrier.
        struct EnvelopeMotion
        {
            double fast, average;
            public float Update(float rms, double dt, double response, double settle)
            {
                fast += (rms - fast) * (1 - Math.Exp(-dt / response));
                average += (fast - average) * (1 - Math.Exp(-dt / settle));
                double change = fast - average;
                double motion = 3 * change / (2 + Math.Abs(change));
                return Math.Abs(motion) < .001 ? 0 : (float)motion;
            }
        }

        sealed class Cone
        {
            public MyEntity Part;
            public Matrix Rest;
            public long Owner, Seen;
            public Vector3 Travel;
            public float InwardScale;
            public float Stroke;
            public Driver Band;

            public void Set(float stroke)
            {
                if (Part.Closed || Part.MarkedForClose || stroke == Stroke) return;
                if (stroke != 0 && Math.Abs(Stroke - stroke) < .001f) return;
                var pose = Rest;
                pose.Translation += Travel * (stroke < 0 ? stroke * InwardScale : stroke);
                bool applied = Part.PositionComp.SetLocalMatrix(ref pose);
                if (!applied && Part.Parent != null)
                {
                    // SetLocalMatrix ignores translations below 0.1 mm. All drivers must
                    // reach exact rest, including the smallest moving dome.
                    var world = (MatrixD)pose * Part.Parent.WorldMatrix;
                    Part.PositionComp.SetWorldMatrix(ref world, Part.Parent, forceUpdate: true);
                }
                Stroke = stroke;
            }
        }

        readonly Dictionary<MyEntity, Cone> cones = new Dictionary<MyEntity, Cone>();
        readonly List<MyEntity> stale = new List<MyEntity>();
        long lastUpdate;
        LcdSurfaceBrowser previousBrowser;
        EnvelopeMotion midrange, tweeter;
        public bool Active => cones.Count > 0;

        public void Track(MyEntity block, string subtype, long stamp)
        {
            if (block?.Subparts == null) return;
            if (subtype == "ELD_LcdSpeakerTower")
            {
                Bind(block, "BassCone", Driver.Woofer, Vector3.Backward * BassTravel, stamp);
                Bind(block, "MidCone", Driver.Midrange, Vector3.Backward * MidOutwardTravel, stamp, MidInwardTravel / MidOutwardTravel);
                Bind(block, "TweeterDome", Driver.Tweeter, Vector3.Backward * TweeterTravel, stamp);
            }
            else if (subtype == "ELD_LcdSpeakerConsole")
            {
                Bind(block, "BassCone1", Driver.Woofer, Vector3.Forward * BassTravel, stamp);
                Bind(block, "BassCone2", Driver.Midrange, Vector3.Forward * MidOutwardTravel, stamp, MidInwardTravel / MidOutwardTravel);
                Bind(block, "BassCone3", Driver.Midrange, Vector3.Forward * MidOutwardTravel, stamp, MidInwardTravel / MidOutwardTravel);
                Bind(block, "BassCone4", Driver.Woofer, Vector3.Forward * BassTravel, stamp);
            }
            else if (subtype == "ELD_LcdSpeakerCompact")
            {
                Bind(block, "PassiveLeft", Driver.Woofer, Vector3.Left * BassTravel, stamp, PassiveInwardTravel / BassTravel);
                Bind(block, "PassiveRight", Driver.Woofer, Vector3.Right * BassTravel, stamp, PassiveInwardTravel / BassTravel);
            }
        }

        // Travel is in parent block coordinates; the two Go radiators face opposite ways.
        void Bind(MyEntity block, string name, Driver band, Vector3 travel, long stamp, float inwardScale = 1)
        {
            if (!block.Subparts.TryGetValue(name, out var part) || part.Closed || part.MarkedForClose) return;
            if (!cones.TryGetValue(part, out var cone))
            {
                cone = new Cone {
                    Part = part, Owner = block.EntityId, Rest = part.PositionComp.LocalMatrixRef,
                    Travel = travel, InwardScale = inwardScale, Band = band
                };
                cones.Add(part, cone);
            }
            cone.Seen = stamp;
        }

        public void Prune(long stamp)
        {
            stale.Clear();
            foreach (var item in cones)
                if (item.Value.Seen != stamp) stale.Add(item.Key);
            ClearStale();
        }

        public void Remove(long id)
        {
            stale.Clear();
            foreach (var item in cones)
                if (item.Value.Owner == id) stale.Add(item.Key);
            ClearStale();
        }

        void ClearStale()
        {
            foreach (var part in stale)
            {
                cones[part].Set(0);
                cones.Remove(part);
            }
        }

        // Emphasize quieter movement without changing the source level or flattening loud peaks.
        // Close gently across the bottom few measurement steps; silence remains exactly at rest.
        static float StudioMotion(float motion)
        {
            float magnitude = Math.Abs(motion);
            if (magnitude <= .003f) return 0;
            float gate = Math.Min(1, (magnitude - .003f) / .009f);
            return (2 * motion / (1 + magnitude)) * (gate * (2 - gate));
        }

        static float MidrangeMotion(float energyChange)
        {
            // Modest mid-band attacks on music should move visibly, with headroom at the stops.
            float mid = StudioMotion(energyChange);
            return 1.5f * mid / (1 + .5f * Math.Abs(mid));
        }

        public void Update(LcdSurfaceBrowser browser)
        {
            if (previousBrowser != browser)
            {
                midrange = default;
                tweeter = default;
                previousBrowser = browser;
            }
            if (!Active) return;
            long now = Stopwatch.GetTimestamp();
            double dt = Math.Min(.1, (now - lastUpdate) / (double)Stopwatch.Frequency);
            lastUpdate = now;
            float woofer = StudioMotion(browser?.StudioBassDisplacement ?? 0);
            float mid = MidrangeMotion(midrange.Update(browser?.MidLevel ?? 0, dt, .018, .15));
            float high = StudioMotion(tweeter.Update(browser?.TrebleLevel ?? 0, dt, .009, .080));
            foreach (var cone in cones.Values)
            {
                float move;
                switch (cone.Band)
                {
                    case Driver.Woofer: move = woofer; break;
                    case Driver.Midrange: move = mid; break;
                    default: move = high; break;
                }
                cone.Set(move);
            }
        }
    }
}
