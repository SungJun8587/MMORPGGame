using System;
using System.Collections.Generic;
using System.Drawing;
using GameViewer.App.Forest;
using GameViewer.Core.World;

namespace GameViewer.App.Render
{
    // Bounded actor-relative trail history. No GL readback, new texture or per-frame brush.
    internal sealed class WeaponTrails
    {
        private const int Capacity = 64, Samples = 5, FadeMs = 125;
        private struct Sample { public PointF A, B; public long Stamp; }
        private sealed class History
        {
            public readonly Sample[] Data = new Sample[Samples];
            public int Count;
            public uint Sequence;
            public long Last;
        }
        private readonly Dictionary<ulong, History> _actors = new();
        private readonly PointF[] _quad = new PointF[4];
        private readonly Resources _res;
        internal WeaponTrails(Resources res) { _res = res; }
        internal void Clear() => _actors.Clear();
        internal void Draw(IGfx g, Entity e, long now, float left, float top, float side, bool enhanced)
        {
            if (!e.IsPlayer || e.Dead || e.Casting || e.AttackKind == 2 ||
                (e.TemplateId != 1 && e.TemplateId != 4)) { _actors.Remove(e.Id); return; }
            if (!MonsterGl.TryWeaponSample(e, now, out PointF a, out PointF b, out long stamp))
            {
                if (_actors.TryGetValue(e.Id,out History stale) && now-stale.Last>FadeMs) _actors.Remove(e.Id);
                return;
            }
            if (!float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(b.X) || !float.IsFinite(b.Y))
            { _actors.Remove(e.Id); return; }
            if (!_actors.TryGetValue(e.Id, out History h))
            {
                if (_actors.Count >= Capacity)
                {
                    ulong oldest = 0; long oldestStamp = long.MaxValue;
                    foreach (var pair in _actors)
                        if (pair.Value.Last < oldestStamp) { oldestStamp = pair.Value.Last; oldest = pair.Key; }
                    _actors.Remove(oldest);
                }
                _actors[e.Id] = h = new History();
            }
            if (h.Sequence != e.AttackVisualSequence || stamp < h.Last || stamp - h.Last > 100)
                h.Count = 0;
            h.Sequence = e.AttackVisualSequence;
            if (h.Count > 0 && (Distance(h.Data[h.Count-1].A, a) > 0.16f || Distance(h.Data[h.Count-1].B, b) > 0.16f)) h.Count = 0;
            if (h.Count == 0 || h.Last != stamp)
            {
                if (h.Count == Samples) { Array.Copy(h.Data, 1, h.Data, 0, Samples-1); --h.Count; }
                h.Data[h.Count++] = new Sample { A = a, B = b, Stamp = stamp };
                h.Last = stamp;
            }
            for (int i = 1; i < h.Count; ++i)
            {
                Sample p = h.Data[i-1], q = h.Data[i];
                long age = now - p.Stamp;
                if (age < 0 || age >= FadeMs || (Distance(p.A, q.A) + Distance(p.B, q.B)) < 0.00004f) continue;
                float opacity = 1f - age / (float)FadeMs;
                int alpha = ((int)(128f * opacity * opacity)) & ~15;
                if (alpha == 0) continue;
                _quad[0] = Scale(p.A, left, top, side); _quad[1] = Scale(p.B, left, top, side);
                _quad[2] = Scale(q.B, left, top, side); _quad[3] = Scale(q.A, left, top, side);
                g.FillPolygon(e.TemplateId == 4 ? _res.Brush(alpha, 120, 240, 245) : _res.Brush(alpha, 255, 207, 125), _quad);
                if (enhanced && alpha >= 32)
                {
                    // Narrow bright edge follows the sampled blade rather than inventing a new swing.
                    _quad[0]=Scale(Lerp(p.A,p.B,0.38f),left,top,side);
                    _quad[1]=Scale(Lerp(p.A,p.B,0.62f),left,top,side);
                    _quad[2]=Scale(Lerp(q.A,q.B,0.62f),left,top,side);
                    _quad[3]=Scale(Lerp(q.A,q.B,0.38f),left,top,side);
                    g.FillPolygon(_res.Brush(Math.Min(192,alpha+32),255,248,225),_quad);
                }
            }
        }
        private static PointF Lerp(PointF a,PointF b,float t) => new PointF(a.X+(b.X-a.X)*t,a.Y+(b.Y-a.Y)*t);
        private static float Distance(PointF a, PointF b) { float x = a.X-b.X, y = a.Y-b.Y; return x*x+y*y; }
        private static PointF Scale(PointF p, float x, float y, float s) => new PointF(x+p.X*s, y+p.Y*s);
    }
}
