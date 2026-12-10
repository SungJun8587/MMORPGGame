using System;
using System.Collections.Generic;
namespace GameViewer.App.Render
{
    internal sealed class ValleyTerrainMesh
    {
        internal const int Subdivisions = 4;
        internal struct Vertex { public float X, Y, Height, Lift, U, V; }
        internal sealed class Tile
        {
            public string Sprite;
            public Vertex[] Vertices;
            public int[] Indices;
            public float MinLift, MaxLift;
        }
        internal static Tile[] Build(ValleyWalkPreview profile)
        {
            if (profile == null || !profile.Enabled) return Array.Empty<Tile>();
            var tiles = new List<Tile>();
            const int n = Subdivisions, stride = n + 1;
            foreach (var cell in profile.Cells)
            {
                var tile = new Tile { Sprite = cell.Sprite, Vertices = new Vertex[stride * stride], Indices = new int[n*n*6] };
                for (int y=0; y<=n; y++) for (int x=0; x<=n; x++)
                {
                    float u=x/(float)n, v=y/(float)n;
                    float wx=cell.X*2f+2f*u, wy=cell.Y*2f+2f*v;
                    float height = profile.SurfaceHeight(wx,wy);
                    tile.Vertices[y*stride+x]=new Vertex { X=wx,Y=wy,Height=height,Lift=height*.55f,U=u,V=v };
                }
                tile.MinLift = float.MaxValue;
                tile.MaxLift = float.MinValue;
                foreach (var vertex in tile.Vertices)
                {
                    tile.MinLift = Math.Min(tile.MinLift, vertex.Lift);
                    tile.MaxLift = Math.Max(tile.MaxLift, vertex.Lift);
                }
                int k=0;
                for(int y=0;y<n;y++) for(int x=0;x<n;x++)
                {
                    int i=y*stride+x;
                    tile.Indices[k++]=i; tile.Indices[k++]=i+1; tile.Indices[k++]=i+stride;
                    tile.Indices[k++]=i+1; tile.Indices[k++]=i+stride+1; tile.Indices[k++]=i+stride;
                }
                tiles.Add(tile);
            }
            return tiles.ToArray();
        }
    }
}
