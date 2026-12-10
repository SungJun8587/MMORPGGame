using System;
using System.Collections.Generic;
namespace GameViewer.App.Render
{
    // CPU geometry for a future GL backend. Y-up, Z = map Y.
    // Interleaved position/normal/UV (8 floats); one material per batch.
    internal static class ValleyGeometry3D
    {
        internal sealed class Batch
        {
            public string Sprite;
            public float[] Vertices;
            public int[] Indices;
        }
        internal static Batch[] Build(ValleyTerrainMesh.Tile[] tiles)
        {
            var result = new List<Batch>();
            foreach (var tile in tiles)
            {
                const int stride = ValleyTerrainMesh.Subdivisions + 1;
                var data = new float[tile.Vertices.Length * 8];
                for (int i = 0; i < tile.Vertices.Length; i++)
                {
                    var v = tile.Vertices[i];
                    int x = i % stride, y = i / stride;
                    var l = tile.Vertices[i - (x > 0 ? 1 : 0)];
                    var r = tile.Vertices[i + (x < stride - 1 ? 1 : 0)];
                    var n = tile.Vertices[i - (y > 0 ? stride : 0)];
                    var s = tile.Vertices[i + (y < stride - 1 ? stride : 0)];
                    float dx = (r.Height-l.Height)/(r.X-l.X);
                    float dz = (s.Height-n.Height)/(s.Y-n.Y);
                    float inv = 1f/(float)Math.Sqrt(1f+dx*dx+dz*dz);
                    int k = i*8;
                    data[k]=v.X; data[k+1]=v.Height; data[k+2]=v.Y;
                    data[k+3]=-dx*inv; data[k+4]=inv; data[k+5]=-dz*inv;
                    data[k+6]=v.U; data[k+7]=v.V;
                }
                var indices = (int[])tile.Indices.Clone();
                // X/Z plane requires reversed winding for upward-facing triangles.
                for(int i=0;i<indices.Length;i+=3)
                { int t=indices[i+1]; indices[i+1]=indices[i+2]; indices[i+2]=t; }
                result.Add(new Batch { Sprite=tile.Sprite, Vertices=data, Indices=indices });
            }
            return MergeBySprite(result);
        }
        // CPU material batching; indices remain local to each output batch.
        private static Batch[] MergeBySprite(List<Batch> source)
        {
            var groups = new Dictionary<string, List<Batch>>(StringComparer.Ordinal);
            foreach (var batch in source)
            {
                string key = batch.Sprite ?? string.Empty;
                if (!groups.TryGetValue(key, out var list))
                    groups.Add(key, list = new List<Batch>());
                list.Add(batch);
            }
            var result = new List<Batch>();
            foreach (var group in groups)
            {
                int nv = 0, ni = 0;
                foreach (var b in group.Value) { nv += b.Vertices.Length; ni += b.Indices.Length; }
                var vertices = new float[nv]; var indices = new int[ni];
                int v = 0, i = 0;
                foreach (var b in group.Value)
                {
                    Array.Copy(b.Vertices, 0, vertices, v, b.Vertices.Length);
                    foreach (int index in b.Indices) indices[i++] = index + v / 8;
                    v += b.Vertices.Length;
                }
                result.Add(new Batch { Sprite = group.Key, Vertices = vertices, Indices = indices });
            }
            return result.ToArray();
        }
        // South-facing exposed cliff only; never changes walk collision.
        internal static Batch SouthFace(string sprite, float x, float z, float width, float top, float bottom)
        {
            if (width <= 0f || top <= bottom) return null;
            return new Batch { Sprite=sprite, Vertices=new float[] {
                x,top,z,0,0,1,0,0, x,bottom,z,0,0,1,0,1,
                x+width,top,z,0,0,1,1,0, x+width,bottom,z,0,0,1,1,1 },
                Indices=new int[] {0,1,2,2,1,3} };
        }
    }
}
