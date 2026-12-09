using System;
using System.IO;
using System.Text.Json;
using System.Collections.Generic;
namespace GameViewer.App.Render
{
    // Optional visual prototype only. Never authorizes movement.
    public sealed class ValleyWalkPreview
    {
        public sealed class Cell { public int X; public int Y; public string Sprite; }
        public bool Enabled { get; private set; }
        public IReadOnlyList<Cell> Cells { get; private set; } = Array.Empty<Cell>();
        private Game.Terrain.WalkHeightProfile _profile;
        public float MaxProjectedLift => (_profile?.MaxHeight ?? 0f)*.55f;
        public float SurfaceHeight(float x,float y) => _profile?.Sample(x,y) ?? 0f;
        public float ProjectedLift(float x,float y) => SurfaceHeight(x,y)*.55f;
        // Shared contact footprint projection for actors and NPCs.
        internal float ContactDepthScale(float x, float y, float radius)
        {
            if (!Enabled || !float.IsFinite(x) || !float.IsFinite(y) ||
                !float.IsFinite(radius) || radius <= 0f) return 1f;
            radius = Math.Clamp(radius, .15f, .8f);
            float north = ProjectedLift(x, y - radius);
            float south = ProjectedLift(x, y + radius);
            return Math.Clamp(1f - (south - north) / (2f * radius), .45f, 1.5f);
        }
        private ValleyTerrainMesh.Tile[] _mesh;
        internal ValleyTerrainMesh.Tile[] Mesh => _mesh ??= ValleyTerrainMesh.Build(this);
        private ValleyGeometry3D.Batch[] _batches;
        internal ValleyGeometry3D.Batch[] Geometry => _batches ??= ValleyGeometry3D.Build(Mesh);
        // Invert yScreenWorld = y - ProjectedLift(x,y) on each grid cell.
        // V4/V5 bilinear height is linear in y at fixed x within each cell.
        // If projected surfaces overlap, choose the southernmost raised surface.
        public float ResolveProjectedY(float x, float flatY)
        {
            if (!Enabled || !float.IsFinite(x) || !float.IsFinite(flatY)) return flatY;
            float best = flatY;
            foreach (var cell in Cells)
            {
                float left = cell.X * 2f, a = cell.Y * 2f, b = a + 2f;
                if (x < left || x > left + 2f || flatY < a - MaxProjectedLift || flatY > b) continue;
                float fa = a - ProjectedLift(x, a), fb = b - ProjectedLift(x, b);
                if (flatY < Math.Min(fa, fb) - .0001f || flatY > Math.Max(fa, fb) + .0001f) continue;
                float delta = fb - fa;
                float t = Math.Abs(delta) < .00001f ? 1f : Math.Clamp((flatY - fa) / delta, 0f, 1f);
                float y = a + (b - a) * t;
                if (Math.Abs(y - ProjectedLift(x, y) - flatY) <= .001f && y > best) best = y;
            }
            return best;
        }
        internal static ValleyWalkPreview Load(string dir,int zone)
        {
            var result=new ValleyWalkPreview();
            if(zone<=0) return result;
            try {
                string path=Path.Combine(dir,"zone"+zone+".walk-preview.json");
                if(!File.Exists(path)) return result;
                using var doc=Game.Terrain.WalkHeightProfile.Read(path);
                var root=doc.RootElement;
                var profile=Game.Terrain.WalkHeightProfile.Parse(root,(uint)zone);
                if(!profile.Enabled) return result;
                var cells=new List<Cell>();
                foreach(var cell in root.GetProperty("Cells").EnumerateArray())
                    cells.Add(new Cell{X=cell.GetProperty("X").GetInt32(),Y=cell.GetProperty("Y").GetInt32(),Sprite=cell.GetProperty("Sprite").GetString()});
                result._profile=profile;
                result.Cells=cells.AsReadOnly(); result.Enabled=true;
            } catch(Exception ex) { Console.Error.WriteLine("Valley walk preview disabled: "+ex.Message); }
            return result;
        }
    }
}
