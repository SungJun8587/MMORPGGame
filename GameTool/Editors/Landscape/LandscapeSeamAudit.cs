using System;
using System.IO;
using System.Drawing;
using System.Text.Json;
using System.Collections.Generic;
using Game.MapCore;

namespace Game.Tool;

internal static class LandscapeSeamAudit
{
    public sealed record Edge(string Level, int First, int Second, string Direction,
        double MeanColorJump, double MeanAlphaJump, double LargeJumpFraction, bool Review);
    public sealed record Report(List<Edge> Edges, List<string> Errors);
    public static Report Inspect(string folder)
    {
        var region = LandscapeRegion.Load(folder);
        region.Validate();
        var report = new Report(new(), new());
        foreach (string level in new[] { "Full", "LOD" })
        {
            string dir = level == "Full" ? folder : Path.Combine(folder, "LOD");
            var valid = new bool[region.Count];
            for (int i = 0; i < region.Count; i++)
            {
                string path = region.ChunkPath(dir, i);
                if (region.IsEmptyChunk(i))
                {
                    if (File.Exists(path)) report.Errors.Add("Unexpected empty chunk file: " + path);
                    continue;
                }
                try
                {
                    using var b = new Bitmap(path);
                    int w = Math.Min(LandscapeLayout.ChunkPixels, region.Width * region.PixelsPerUnit - i % region.Columns * LandscapeLayout.ChunkPixels);
                    int h = Math.Min(LandscapeLayout.ChunkPixels, region.Height * region.PixelsPerUnit - i / region.Columns * LandscapeLayout.ChunkPixels);
                    if (level == "LOD") { w = (w + 3) / 4; h = (h + 3) / 4; }
                    if (b.Width != w || b.Height != h) throw new InvalidDataException("Unexpected dimensions");
                    valid[i] = true;
                }
                catch (Exception ex) { report.Errors.Add(path + ": " + ex.Message); }
            }
            for (int i = 0; i < region.Count; i++)
            {
                if (i % region.Columns + 1 < region.Columns && i + 1 < region.Count) Compare(i, i + 1, true);
                if (i + region.Columns < region.Count) Compare(i, i + region.Columns, false);
            }
            void Compare(int a, int b, bool horizontal)
            {
                if ((!valid[a] && !region.IsEmptyChunk(a)) || (!valid[b] && !region.IsEmptyChunk(b))) return;
                if (!valid[a] && !valid[b]) return;
                using var first = valid[a] ? new Bitmap(region.ChunkPath(dir, a)) : null;
                using var second = valid[b] ? new Bitmap(region.ChunkPath(dir, b)) : null;
                var sample = first ?? second!;
                int n = horizontal ? sample.Height : sample.Width;
                double color = 0, alpha = 0; int large = 0;
                for (int k = 0; k < n; k++)
                {
                    Color p = first == null ? Color.Transparent : first.GetPixel(horizontal ? first.Width - 1 : k, horizontal ? k : first.Height - 1);
                    Color q = second == null ? Color.Transparent : second.GetPixel(horizontal ? 0 : k, horizontal ? k : 0);
                    double d = (Math.Abs(p.R*p.A-q.R*q.A)+Math.Abs(p.G*p.A-q.G*q.A)+Math.Abs(p.B*p.A-q.B*q.A))/765.0;
                    int ad = Math.Abs(p.A-q.A); color += d; alpha += ad;
                    if (d >= 48 || ad >= 48) large++;
                }
                double fraction = (double)large/n;
                report.Edges.Add(new Edge(level,a,b,horizontal ? "Right" : "Down",color/n,alpha/n,fraction,fraction >= 0.2));
            }
        }
        return report;
    }
    public static void Save(string path, Report report) => File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
}
