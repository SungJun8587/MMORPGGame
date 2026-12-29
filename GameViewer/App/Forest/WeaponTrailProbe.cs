using System;
using System.Drawing;
using System.Numerics;
using Core.Gfx;

namespace GameViewer.App.Forest
{
    // Two real weapon-mesh vertices, skinned with the exact palette used by the actor shader.
    // Discovery is bounded and happens on the model parser worker, not on the render thread.
    internal sealed class WeaponTrailProbe
    {
        private readonly int _a, _b;
        private WeaponTrailProbe(int a, int b) { _a = a; _b = b; }

        internal static WeaponTrailProbe Find(GltfModel m, float height)
        {
            if (m.Parts == null || m.Materials == null || m.PaletteCount == 0) return null;
            float[] rest = null;
            float best = height * height * 0.025f;
            WeaponTrailProbe result = null;
            int remaining = 4096;
            foreach (var part in m.Parts)
            {
                if (remaining < 2) break;
                if (part.Material < 0 || part.Material >= m.Materials.Length) continue;
                string name = m.Materials[part.Material]?.Name;
                if (name == null || !(name.Equals("weapon", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Warrior_Sword_Texture", StringComparison.OrdinalIgnoreCase))) continue;
                if (part.IndexStart < 0 || part.IndexCount < 2 || (long)part.IndexStart + part.IndexCount > m.Indices.Length) continue;
                if (rest == null) { rest = new float[m.PaletteCount * 16]; Skeleton.Palette(m, new Pose(m), rest); }
                int count = Math.Min(1024, Math.Min(part.IndexCount, remaining)); remaining -= count;
                int seed = (int)m.Indices[part.IndexStart];
                if (!Skin(m, rest, seed, out Vector3 origin)) continue;
                int a = Farthest(m, rest, part, count, origin, out Vector3 pa);
                if (a < 0) continue;
                int b = Farthest(m, rest, part, count, pa, out Vector3 pb);
                float dist = Vector3.DistanceSquared(pa, pb);
                if (b >= 0 && dist > best) { best = dist; result = new WeaponTrailProbe(a, b); }
            }
            return result;
        }

        private static int Farthest(GltfModel m, float[] palette, GltfModel.Part p, int count, Vector3 origin, out Vector3 far)
        {
            far = origin; float best = -1f; int index = -1;
            for (int i = 0; i < count; ++i)
            {
                int vertex = (int)m.Indices[p.IndexStart + (int)((long)i * (p.IndexCount - 1) / (count - 1))];
                if (!Skin(m, palette, vertex, out Vector3 pos)) continue;
                float d = Vector3.DistanceSquared(origin, pos);
                if (d > best) { best = d; far = pos; index = vertex; }
            }
            return index;
        }

        private static bool Skin(GltfModel m, float[] palette, int vertex, out Vector3 p)
        {
            p = default;
            if (vertex < 0 || vertex >= m.VertexCount) return false;
            int v = vertex * 3, j = vertex * 4;
            float x = m.Positions[v], y = m.Positions[v+1], z = m.Positions[v+2], sum = 0f;
            for (int k = 0; k < 4; ++k)
            {
                float w = m.Weights[j+k];
                if (w == 0f) continue;
                int bone = (int)(m.JointIds[j+k] + 0.5f);
                if (bone < 0 || bone >= palette.Length / 16) return false;
                int o = bone * 16;
                p.X += w * (palette[o]*x + palette[o+4]*y + palette[o+8]*z + palette[o+12]);
                p.Y += w * (palette[o+1]*x + palette[o+5]*y + palette[o+9]*z + palette[o+13]);
                p.Z += w * (palette[o+2]*x + palette[o+6]*y + palette[o+10]*z + palette[o+14]);
                sum += w;
            }
            return sum > 0.99f && sum < 1.01f && float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);
        }

        // Bounded real skinned-mesh motion analysis, performed once per model/clip on parser worker.
        // Not an authored contact marker: the early dominant sweep is a heuristic, and static clips opt out.
        internal float EstimateContact(GltfModel m, AnimClip clip, float height)
        {
            if (clip == null || !float.IsFinite(clip.Duration) || clip.Duration <= 0f || height <= 0f) return 0f;
            const int steps = 20;
            var pose = new Pose(m); var palette = new float[m.PaletteCount * 16];
            Vector3 lastA = default, lastB = default; float best = 0f, phase = 0f;
            for (int i = 0; i <= 13; ++i)
            {
                Skeleton.Sample(m, clip, clip.Duration * i / steps, pose);
                Skeleton.Palette(m, pose, palette);
                if (!Skin(m, palette, _a, out Vector3 a) || !Skin(m, palette, _b, out Vector3 b)) return 0f;
                if (i >= 4)
                {
                    float travel = Math.Max(Vector3.Distance(a, lastA), Vector3.Distance(b, lastB));
                    if (travel > best) { best = travel; phase = (i - 0.5f) / steps; }
                }
                lastA = a; lastB = b;
            }
            return best >= height * 0.035f ? phase : 0f;
        }

        private static PointF Screen(Vector3 p, float[] m)
        {
            return new PointF(0.5f + 0.5f*(m[0]*p.X + m[4]*p.Y + m[8]*p.Z + m[12]),
                              0.5f - 0.5f*(m[1]*p.X + m[5]*p.Y + m[9]*p.Z + m[13]));
        }

        internal bool Project(GltfModel m, float[] palette, float[] mvp, out PointF a, out PointF b)
        {
            a = b = default;
            if (!Skin(m, palette, _a, out Vector3 pa) || !Skin(m, palette, _b, out Vector3 pb)) return false;
            a = Screen(pa, mvp); b = Screen(pb, mvp);
            return Inside(a) && Inside(b);
        }
        private static bool Inside(PointF p) => p.X >= 0f && p.X <= 1f && p.Y >= 0f && p.Y <= 1f;
    }
}
