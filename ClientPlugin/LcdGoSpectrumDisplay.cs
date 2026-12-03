using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace ELD.LcdYouTube
{
    internal sealed class LcdGoSpectrumDisplay
    {
        const long LocalDrawChannel = 0x454C4459544C4343L;
        const int Rows = 8;
        static readonly MyStringId Material = MyStringId.GetOrCompute("ELD_GoWovenLight");
        static readonly Cell[,] Cloth = MakeCells();
        static readonly Color[] Colors = {
            new Color(255,161,53), new Color(255,146,58), new Color(255,121,73),
            new Color(255,93,91), new Color(255,75,135), new Color(247,67,182),
            new Color(224,64,222), new Color(189,68,251), new Color(152,72,255),
            new Color(108,96,255), new Color(65,143,255), new Color(31,190,255), new Color(25,231,247)
        };
        public readonly Dictionary<long, IMyFunctionalBlock> Speakers = new Dictionary<long, IMyFunctionalBlock>();
        bool attached;
        LcdSurfaceBrowser browser;
        public int LastDrawnCells { get; private set; }

        struct Cell
        {
            public Vector3D Center, Normal, TopLeft, TopRight, BottomLeft, BottomRight;
            public Vector2 Utl, Utr, Ubl, Ubr;
        }

        static Cell[,] MakeCells()
        {
            var cells = new Cell[LcdBassWave.SpectrumBands, Rows];
            for (int band = 0; band < LcdBassWave.SpectrumBands; band++)
            for (int row = 0; row < Rows; row++)
            {
                double x = (6 - band) * .10, y = -.55 + row * .070;
                double r = .845 - .015 * Math.Abs(x) / .65;
                double z = -Math.Sqrt(r*r - (y+.37)*(y+.37));
                var radial = new Vector3D(0, (y+.37)/r, z/r);
                var normal = Vector3D.Normalize(radial + Vector3D.UnitX * (.015/.65*Math.Sign(x)));
                var center = new Vector3D(x,y,z-.0024);
                // Front-on from local -Z, image-right is -X; projection follows the woven cylinder.
                var up = new Vector3D(0, -radial.Z, radial.Y);
                var right = Vector3D.Normalize(Vector3D.Cross(normal, up)) * (-.076/2);
                up *= .062/2;
                float u = band/16f, v = row/8f;
                cells[band,row] = new Cell { Center=center, Normal=normal,
                    TopLeft=center-right+up, TopRight=center+right+up,
                    BottomLeft=center-right-up, BottomRight=center+right-up,
                    Utl=new Vector2(u,v), Utr=new Vector2(u+1/16f,v),
                    Ubl=new Vector2(u,v+1/8f), Ubr=new Vector2(u+1/16f,v+1/8f) };
            }
            return cells;
        }

        public void Follow(LcdSurfaceBrowser next)
        {
            if (Speakers.Count == 0 || !MyTransparentMaterials.ContainsMaterial(Material)) next = null;
            if (browser != next) { browser?.SetSpectrumRequested(false); browser = next; }
            next?.SetSpectrumRequested(true);
            bool needed = next != null;
            if (attached != needed)
            {
                // The engine caches its DrawSync list during world loading. The world mod already
                // participates in that list. Bind once per visible audio source, entirely locally.
                MyAPIGateway.Utilities.SendModMessage(LocalDrawChannel, needed ? (object)(Action)Draw : false);
                attached = needed;
                if (!needed) LastDrawnCells = 0;
            }
        }

        public void Close()
        {
            if (attached && MyAPIGateway.Utilities != null)
                MyAPIGateway.Utilities.SendModMessage(LocalDrawChannel, false);
            attached = false;
            LastDrawnCells = 0;
            browser?.SetSpectrumRequested(false);
            browser = null;
            Speakers.Clear();
        }

        void Draw()
        {
            LastDrawnCells = 0;
            var levels = browser?.Spectrum;
            var camera = MyAPIGateway.Session?.Camera;
            if (levels == null || camera == null) return;
            foreach (var speaker in Speakers.Values)
            {
                if (speaker.Closed || !speaker.IsWorking) continue;
                var bounds = speaker.WorldAABB;
                if (!camera.IsInFrustum(ref bounds)) continue;
                MatrixD world = speaker.WorldMatrix;
                var localEye = Vector3D.Transform(camera.Position, MatrixD.Invert(world));
                if (localEye.LengthSquared() > 30 * 30 || localEye.Z >= 0) continue;
                for (int band = 0; band < levels.Length; band++)
                {
                    // A small noise gate leaves dark fibres on very quiet passages.
                    float height = Math.Max(0, (levels[band] - 16) / 239f) * Rows;
                    for (int row = 0; row < height; row++)
                    {
                        Cell cell = Cloth[band,row];
                        if (Vector3D.Dot(localEye - cell.Center, cell.Normal) <= 0) continue;
                        Vector4 color = Colors[band].ToVector4();
                        color *= Math.Min(1, height-row);
                        DrawCell(ref cell, ref world, color);
                        LastDrawnCells++;
                    }
                }
            }
        }

        static void DrawCell(ref Cell c, ref MatrixD world, Vector4 color)
        {
            var center = Vector3D.Transform(c.Center,world);
            var n = (Vector3)Vector3D.TransformNormal(c.Normal,world);
            var tl = Vector3D.Transform(c.TopLeft,world);
            var tr = Vector3D.Transform(c.TopRight,world);
            var bl = Vector3D.Transform(c.BottomLeft,world);
            var br = Vector3D.Transform(c.BottomRight,world);
            // The moddable triangle overload takes explicit UVs; AdditiveBottom tests scene depth.
#pragma warning disable 618
            MyTransparentGeometry.AddTriangleBillboard(tl,bl,br,n,n,n,c.Utl,c.Ubl,c.Ubr,
                Material,uint.MaxValue,center,color,MyBillboard.BlendTypeEnum.AdditiveBottom);
            MyTransparentGeometry.AddTriangleBillboard(tl,br,tr,n,n,n,c.Utl,c.Ubr,c.Utr,
                Material,uint.MaxValue,center,color,MyBillboard.BlendTypeEnum.AdditiveBottom);
#pragma warning restore 618
        }
    }
}
