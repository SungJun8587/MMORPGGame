using System;
namespace GameViewer.App.Render
{
    internal static class ValleyTerrainPick
    {
        // Projected orthographic ray: X fixed, Z - .55 * H fixed.
        // Intersect projected triangles with barycentric coordinates.
        internal static float Resolve(ValleyTerrainMesh.Tile[] tiles, float x, float y)
        {
            float best = y;
            foreach (var tile in tiles)
            {
                var vs = tile.Vertices;
                var first = vs[0]; var last = vs[vs.Length - 1];
                if (x < first.X || x > last.X || y < first.Y - tile.MaxLift || y > last.Y - tile.MinLift) continue;
                var ix = tile.Indices;
                for (int i = 0; i < ix.Length; i += 3)
                {
                    var a = vs[ix[i]]; var b = vs[ix[i+1]]; var c = vs[ix[i+2]];
                    double ax = a.X, ay = a.Y - a.Lift;
                    double bx = b.X - ax, by = b.Y - b.Lift - ay;
                    double cx = c.X - ax, cy = c.Y - c.Lift - ay;
                    double det = bx * cy - by * cx;
                    if (Math.Abs(det) < 1e-9) continue;
                    double u = ((x-ax)*cy - (y-ay)*cx)/det;
                    double v = (bx*(y-ay) - by*(x-ax))/det;
                    if (u < -1e-6 || v < -1e-6 || u+v > 1.000001) continue;
                    float hit = (float)(a.Y + u*(b.Y-a.Y) + v*(c.Y-a.Y));
                    if (hit > best) best = hit;
                }
            }
            return best;
        }
    }
}
