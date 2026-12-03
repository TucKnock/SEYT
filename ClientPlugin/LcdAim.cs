using System;
using System.Collections.Generic;
using Sandbox.Game.Entities.Blocks;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace ELD.LcdYouTube
{
    internal sealed class LcdAim
    {
        // The emitting quad of each LOD0 mesh, in block-local metres.
        internal static Vector3D Surface(string subtype)
        {
            switch (subtype)
            {
                case "ELD_LcdCinema3x2": return new Vector3D(3.65625, 2.4375, -0.999755859375);
                case "ELD_LcdCinema4x2": return new Vector3D(4.875, 2.4375, -1.0);
                case "ELD_LcdCinema4x3": return new Vector3D(4.875, 3.65625, -1.0);
                case "ELD_LcdCinema5x3": return new Vector3D(6.09375, 3.65625, -1.0);
                default: return new Vector3D(2.484375, 1.234375, -1.0234375);
            }
        }
        public const double Reach = 7;
        readonly List<IHitInfo> hits = new List<IHitInfo>();

        internal static bool Project(IMyTextPanel panel, IMyCamera camera, out Vector2 uv, out double distance)
        {
            return Project(panel, camera.Position, camera.WorldMatrix.Forward, true, out uv, out distance);
        }

        internal static Vector2 ProjectPointer(IMyTextPanel panel, IMyCamera camera, Vector2 pixels)
        {
            var line = camera.WorldLineFromScreen(pixels - camera.ViewportOffset);
            return Project(panel, camera.Position, line.Direction, false, out Vector2 uv, out _) ?
                uv : new Vector2(float.NaN);
        }

        static bool Project(IMyTextPanel panel, Vector3D position, Vector3D forward, bool requireInside,
            out Vector2 uv, out double distance)
        {
            MatrixD inverse = MatrixD.Invert(panel.WorldMatrix);
            Vector3D start = Vector3D.Transform(position, inverse);
            Vector3D direction = Vector3D.TransformNormal(forward, inverse);
            uv = Vector2.Zero;
            distance = 0;
            Vector3D surface = Surface(panel.BlockDefinition.SubtypeId);
            if (direction.Z >= -0.001 || start.Z <= surface.Z) return false;
            distance = (surface.Z - start.Z) / direction.Z;
            if (distance > Reach + 8) return false;
            Vector3D intersection = start + direction * distance;
            if (requireInside && (Math.Abs(intersection.X) > surface.X || Math.Abs(intersection.Y) > surface.Y)) return false;
            float u = (float)((intersection.X + surface.X) / (2 * surface.X));
            float v = (float)((surface.Y - intersection.Y) / (2 * surface.Y));
            int rotation = panel is MyTextPanel block ? (int)Math.Round(block.RotationInRadians / (Math.PI / 2)) & 3 : 0;
            switch (rotation)
            {
                case 1: uv = new Vector2(v, 1 - u); break;
                case 2: uv = new Vector2(1 - u, 1 - v); break;
                case 3: uv = new Vector2(1 - v, u); break;
                default: uv = new Vector2(u, v); break;
            }
            return true;
        }

        internal bool IsClear(IMyTextPanel panel, IMyCharacter character, IMyCamera camera, double distance)
        {
            Vector3D point = camera.Position + camera.WorldMatrix.Forward * distance;
            Vector3D eye = character.GetHeadMatrix(true).Translation;
            return Vector3D.DistanceSquared(point, eye) <= Reach * Reach
                && ClearSegment(panel, character, camera.Position, point)
                && ClearSegment(panel, character, eye, point);
        }

        internal static bool IsWithinReach(IMyTextPanel panel, IMyCharacter character)
        {
            Vector3D eye = Vector3D.Transform(character.GetHeadMatrix(true).Translation, MatrixD.Invert(panel.WorldMatrix));
            Vector3D surface = Surface(panel.BlockDefinition.SubtypeId);
            double x = Math.Max(0, Math.Abs(eye.X) - surface.X);
            double y = Math.Max(0, Math.Abs(eye.Y) - surface.Y);
            double z = eye.Z - surface.Z;
            return z >= 0 && x * x + y * y + z * z <= Reach * Reach;
        }

        bool ClearSegment(IMyTextPanel panel, IMyCharacter character, Vector3D from, Vector3D point)
        {
            Vector3D toward = point - from;
            if (toward.LengthSquared() < 0.01) return true;
            Vector3D to = point + Vector3D.Normalize(toward) * 0.07;
            hits.Clear();
            MyAPIGateway.Physics.CastRay(from, to, hits);
            IHitInfo nearest = null;
            foreach (IHitInfo hit in hits)
            {
                if (hit.HitEntity == null || hit.HitEntity.EntityId == character.EntityId) continue;
                if (nearest == null || hit.Fraction < nearest.Fraction) nearest = hit;
            }
            if (nearest == null || nearest.HitEntity.EntityId == panel.EntityId) return true;
            var grid = panel.CubeGrid;
            if (nearest.HitEntity.EntityId != grid.EntityId) return false;
            Vector3I? cell = grid.RayCastBlocks(from, to);
            return cell.HasValue && grid.GetCubeBlock(cell.Value)?.FatBlock?.EntityId == panel.EntityId;
        }
    }
}
