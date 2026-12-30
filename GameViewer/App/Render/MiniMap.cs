//***************************************************************************
// MiniMap.cs : 오른쪽 아래 미니맵. 바뀌지 않는 부분(지형, 장애물, 서식지, 관문, 테두리)은 비트맵에 한 번만 그려 두고 붙이고,
// 움직이는 부분(캐릭터, 몬스터, 보스, 목적지, 화면 범위, 글자 칩)만 프레임마다 그린다.
// 영역은 HudRenderer.MiniMapRect 와 같다(클릭 이동에 쓰므로 여기서 바꾸지 않는다).
//***************************************************************************
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using GameViewer.Core;
using GameViewer.Core.Data;
using GameViewer.Core.Logic;
using GameViewer.Core.World;

namespace GameViewer.App.Render
{
    public sealed class MiniMapView : IDisposable
    {
        private const float Pad = 8f;                       // 비트맵 가장자리 여백(그림자가 들어간다)
        private readonly Resources _res;
        private readonly StringFormat _left = new StringFormat();
        private readonly StringFormat _right = new StringFormat { Alignment = StringAlignment.Far };
        private readonly StringFormat _center = new StringFormat { Alignment = StringAlignment.Center };
        private readonly MapLabelLayout _labels = new MapLabelLayout();
        private readonly LocalUiLayerCache _chipTextRects = new();
        private readonly LocalUiLayerCache _chromeRects = new();
        internal long ChromeHits => _chromeRects.Hits;
        internal long ChromeBuilds => _chromeRects.Builds;
        internal long ChipTextHits => _chipTextRects.Hits;
        internal long ChipTextBuilds => _chipTextRects.Builds;
        private readonly Dictionary<(string Text, float Width, Font Font, GdiMetricState State), (string Text, float Width)> _chipLayouts = new();
        private string _weatherLabel = "", _weatherTime = "낮", _weatherKind = "맑음";
        private readonly PointF[] _destinationTip = new PointF[3];
        private readonly PointF[] _selfArrow = new PointF[4];
        private Bitmap _base;
        private GraphicsPath _drawClip;
        private RectangleF _drawClipRect;
        private (float X, float Y, float W, float H, uint Zone, int Theme, float Width, float Height, int Blocks, int Spawns, int Gates, bool Map) _key;
        private GameData _baseData;
        private Game.MapCore.MapFile _baseMap;

        // UC08CD16: reuse marker buckets instead of enumerating the world dictionary four times.
        private readonly List<Entity>[] _markerLayers =
        {
            new List<Entity>(32), new List<Entity>(32),
            new List<Entity>(128), new List<Entity>(32)
        };

        // UI12: share the visible map shape with mouse hit testing.
        public static bool IsRound(float w, float h) => w >= 40f && h >= 40f && Math.Abs(w - h) <= 0.5f;
        public static bool HitTerrain(RectangleF r, float x, float y)
        {
            if (!r.Contains(x, y)) return false;
            if (!IsRound(r.Width, r.Height)) return true;
            float dx = (x - r.X) / r.Width * 2f - 1f;
            float dy = (y - r.Y) / r.Height * 2f - 1f;
            return dx * dx + dy * dy <= 1f;
        }
        // UI19: shared world viewport for drawing and click conversion.
        public static RectangleF WorldViewport(GameData d, RectangleF r, Entity me, long now, int zoom)
        {
            float ww = d.WorldMaxX - d.WorldMinX, wh = d.WorldMaxY - d.WorldMinY;
            if (d.Map == null || me == null || me.Dead || !IsRound(r.Width, r.Height) || ww <= 0f || wh <= 0f)
                return new RectangleF(d.WorldMinX, d.WorldMinY, ww, wh);
            zoom = Math.Clamp(zoom, 1, 4);
            if (zoom == 1) return new RectangleF(d.WorldMinX, d.WorldMinY, ww, wh);
            float mx, my; me.PosAt(now, out mx, out my);
            float vw = ww / zoom, vh = wh / zoom;
            return new RectangleF(mx - vw * .5f, my - vh * .5f, vw, vh);
        }

        public static RectangleF ZoomButton(RectangleF r, int index)
        {
            if (!IsRound(r.Width, r.Height) || r.Width < 100f) return RectangleF.Empty;
            // Place controls in the otherwise clipped bottom corners.
            return new RectangleF(index == 0 ? r.Left + 2f : index == 1 ? r.Right - 24f : r.X + r.Width * .5f - 15f,
                index == 2 ? r.Bottom - 22f : r.Bottom - 24f, index == 2 ? 30f : 22f, 22f);
        }

        private static GraphicsPath MapShape(float x, float y, float w, float h, float inset = 0f)
        {
            if (!IsRound(w, h)) return P.RoundPath(x + inset, y + inset, w - 2f * inset, h - 2f * inset, 8f);
            var p = new GraphicsPath();
            p.AddEllipse(x + inset, y + inset, w - 2f * inset, h - 2f * inset);
            return p;
        }

        public MiniMapView(Resources res) { _res = res; }

        public void Dispose()
        {
            if (_base != null) _base.Dispose();
            _base = null;
            _chipLayouts.Clear(); _chipTextRects.Dispose(); _chromeRects.Dispose();
            _drawClip?.Dispose(); _drawClip = null;
            _left.Dispose();
            _right.Dispose();
            _center.Dispose();
        }

        // ------------------------------------------------------------------ 프레임마다

        public void Draw(IGfx g, ViewerSession s, ViewState v, long now, RectangleF mr)
        {
            GameData d = s.Data;
            float x = mr.X, y = mr.Y, w = mr.Width, h = mr.Height;
            float wx0 = d.WorldMinX, wy0 = d.WorldMinY, ww = d.WorldMaxX - d.WorldMinX, wh = d.WorldMaxY - d.WorldMinY;
            if (ww <= 0f || wh <= 0f || w < 1f || h < 1f) return;
            if (_drawClip == null || _drawClipRect != mr)
            {
                _drawClip?.Dispose(); _drawClip = null;
                _drawClip = MapShape(x, y, w, h);
                _drawClipRect = mr;
            }
            GraphicsPath mapClip = _drawClip;
            Entity me = s.World.Self;
            RectangleF viewport = WorldViewport(d, mr, me, now, v.MiniMapZoom);
            bool follow = viewport.Width < ww;
            float k = w / viewport.Width;
            wx0 = viewport.X; wy0 = viewport.Y;
            MapColors pal = MapPalette.For(ZoneTheme.Current);

            _labels.Reset(new RectangleF(x, y, w, h));
            _labels.Reserve(new RectangleF(IsRound(w, h) ? x + w * .5f - 13f : x + 4f, y + 4f, 26f, 26f));
            // Typed identity avoids formatting/allocating a string every paint.
            var key = (d.WorldMinX, d.WorldMinY, ww, wh, ZoneTheme.CurrentZoneId, (int)ZoneTheme.Current,
                w, h, d.Blocks.Count, d.Spawns.Count, d.Gates.Count, d.Map != null);
            if (_base == null || key != _key || !ReferenceEquals(_baseData, d) || !ReferenceEquals(_baseMap, d.Map))
            {
                // Publish only a completed replacement. Never keep a disposed
                // bitmap in the CPU path or GPU layer key after a failed build.
                var next = BuildBase(d, pal, w, h, w / ww);
                var prior = _base;
                _base = next;
                prior?.Dispose();
                _key = key;
                _baseData = d;
                _baseMap = d.Map;
            }
            int baseX = (int)(x - Pad), baseY = (int)(y - Pad);
            if (!(g is GdiGfx gd && gd.StaticLayerConsumer != null &&
                gd.StaticLayerConsumer(_base, new RectangleF(baseX, baseY, _base.Width, _base.Height))))
                g.DrawImageUnscaled(_base, baseX, baseY);
            if (follow)
            {
                GfxState terrain = g.Save();
                {
                    g.SetClip(mapClip, CombineMode.Intersect);
                    g.FillPath(_res.Brush(255, 16, 24, 23), mapClip);
                    MapOverview.DrawPresentation(g, d, x - wx0 * k, y - wy0 * k,
                        x + (d.Map.WorldWidth - wx0) * k, y + (d.Map.WorldHeight - wy0) * k);
                    foreach (ZoneGate gate in d.Gates)
                    {
                        float gx, gy; ZoneGates.CenterOf(gate, d.WorldMinX, d.WorldMinY, d.WorldMaxX, d.WorldMaxY, out gx, out gy);
                        float sx = x + (gx - wx0) * k, sy = y + (gy - wy0) * k;
                        if (HitTerrain(mr, sx, sy)) MapMarks.Diamond(g, _res, sx, sy, 5f, Color.Gold, Color.FromArgb(255, 40, 28, 12));
                    }
                }
                g.Restore(terrain);
            }
            if (v.MapShowRegions && d.Map != null && d.Map.Regions.Count > 0)                                                    // 지역: 영역 + 아이콘 + 작은 이름(영역은 지도 안으로 자른다)
            {
                GfxState rs = g.Save();
                g.SetClip(mapClip, CombineMode.Intersect);
                foreach (Game.MapCore.MapRegion rg in d.Map.Regions)
                {
                    float rcx = x + (rg.X - wx0) * k, rcy = y + (rg.Y - wy0) * k, rrx = rg.Rx * k, rry = rg.Ry * k;
                    if (!HitTerrain(mr, rcx, rcy)) continue;
                    float isz = 12f;
                    MapMarks.Landmark(g, _res, rcx, rcy, isz * .5f);
                    _labels.Reserve(new RectangleF(rcx - 12f, rcy - 12f, 24f, 24f));
                    if (w >= 220f) _labels.Add(rg.Name, _res.Small, Color.FromArgb(255, 244, 252, 226), rcx, rcy, 1);
                }
                g.Restore(rs);
            }

            // NPC markers use the same role colors as the world nameplates.
            GfxState markers = g.Save();
            g.SetClip(mapClip, CombineMode.Intersect);
            foreach (NpcRow npc in d.Npcs)
            {
                if (!v.MapShowNpcs || npc.IsGate) continue; // already represented by the portal
                float nx = x + (npc.X - wx0) * k, ny = y + (npc.Y - wy0) * k;
                if (!HitTerrain(mr, nx, ny)) continue;
                Color nc = Color.FromArgb(npc.AccentArgb);
                _labels.Reserve(new RectangleF(nx - 7f, ny - 7f, 14f, 14f));
                if (w >= 220f && v.MiniMapZoom >= 2) _labels.Add(npc.Name, _res.Small, nc, nx, ny, 2);
                if (npc.IsShop || npc.IsPromote || npc.IsPetGift)
                    MapMarks.Diamond(g, _res, nx, ny, 4.8f, nc, Color.FromArgb(240, 15, 20, 25));
                else MapMarks.Npc(g, _res, nx, ny, 4.8f, nc);
            }
            // 아이템 -> 죽은 몬스터 -> 산 몬스터 -> 동료 순서를 유지한다.
            // UC08CD16: 엔티티 사전을 4번 순회하지 않고 한 번만 분류한다.
            for (int i = 0; i < _markerLayers.Length; ++i) _markerLayers[i].Clear();
            foreach (KeyValuePair<ulong, Entity> kv in s.World.Entities)
            {
                Entity e = kv.Value;
                if (e.Id == s.World.SelfId || (e.IsBoss && !e.Dead)) continue;
                int layer = e.IsItem ? 0 : (e.IsMonster ? (e.Dead ? 1 : 2) : 3);
                if (e.IsMonster && !v.MapShowMonsters) continue;
                _markerLayers[layer].Add(e);
            }
            for (int pass = 0; pass < _markerLayers.Length; ++pass)
            {
                foreach (Entity e in _markerLayers[pass])
                {
                    float ex, ey; e.PosAt(now, out ex, out ey);
                    float cx = x + (ex - wx0) * k, cy = y + (ey - wy0) * k;
                    // Clip-path still handles the exact circular boundary; this cheap
                    // rectangle test skips fully offscreen marker draw calls.
                    if (cx < x - 8f || cx > x + w + 8f || cy < y - 8f || cy > y + h + 8f) continue;
                    if (pass == 0) MapMarks.Diamond(g, _res, cx, cy, 2.3f, Color.FromArgb(235, 255, 214, 90), Color.FromArgb(200, 70, 46, 6));
                    else if (pass == 1) g.FillEllipse(_res.Brush(110, 130, 130, 136), cx - 1.6f, cy - 1.6f, 3.2f, 3.2f);
                    else MapMarks.Dot(g, _res, cx, cy, 2.3f, pass == 2 ? Color.FromArgb(255, 255, 84, 84) : Color.FromArgb(255, 112, 190, 255), pass == 2 ? Color.FromArgb(230, 70, 8, 8) : Color.FromArgb(230, 8, 30, 70));
                }
            }

            // 보스: 맥박처럼 퍼지는 고리 + 별 표시
            foreach (KeyValuePair<ulong, Entity> kv in s.World.Entities)
            {
                Entity be = kv.Value;
                if (!v.MapShowBosses || !be.IsBoss || be.Dead) continue;
                float bx, by; be.PosAt(now, out bx, out by);
                float cx = x + (bx - wx0) * k, cy = y + (by - wy0) * k;
                if (cx < x - 24f || cx > x + w + 24f || cy < y - 24f || cy > y + h + 24f) continue;
                _labels.Reserve(new RectangleF(cx - 10f, cy - 10f, 20f, 20f));
                float ph = (now % 1400) / 1400f;
                float pr = 5f + 13f * ph;
                g.DrawEllipse(_res.Pen((int)(210 * (1f - ph)), 255, 200, 60, 1.6f), cx - pr, cy - pr, pr * 2, pr * 2);
                g.FillEllipse(_res.Brush(70, 255, 190, 50), cx - 9f, cy - 9f, 18f, 18f);
                MapMarks.Boss(g, _res, cx, cy, 7f, true);
            }

            // UI34: show current-zone quest objectives without initiating movement.
            if (v.QuestSpots != null)
                foreach (var qs in v.QuestSpots)
                {
                    float qx = x + (qs.X - wx0) * k, qy = y + (qs.Y - wy0) * k;
                    Color qc = qs.State == GameViewer.Core.Ui.UiQuestState.Ready ? Color.LightGreen : Color.Gold;
                    float qr = qs.Radius * k;
                    if (float.IsFinite(qr) && qr > 0f) { g.FillEllipse(_res.Brush(28, qc.R, qc.G, qc.B), qx-qr, qy-qr, qr*2, qr*2); g.DrawEllipse(_res.Pen(150, qc.R, qc.G, qc.B, 1f), qx-qr, qy-qr, qr*2, qr*2); }
                    if (!HitTerrain(mr, qx, qy)) continue;
                    MapMarks.Quest(g, _res, qx, qy, 6f, qs.State == GameViewer.Core.Ui.UiQuestState.Ready);
                    _labels.Reserve(new RectangleF(qx - 6f, qy - 6f, 12f, 12f));
                }
            float routeDistance = 0f;
            bool hasRoute = false;
            if (me != null && !me.Dead)
            {
                float rx, ry; me.PosAt(now, out rx, out ry);
                hasRoute = MapMarks.Route(g, _res, v.Rush, rx, ry, x - wx0*k, y - wy0*k, k, out routeDistance);
            }
            // 내가 가는 곳(이동 목적지)
            if (me != null && !me.Dead && me.Moving && !hasRoute)
            {
                float dx = x + (me.DestX - wx0) * k, dy = y + (me.DestY - wy0) * k;
                float mx, my; me.PosAt(now, out mx, out my);
                float ox = x + (mx - wx0) * k, oy = y + (my - wy0) * k;
                g.DrawLine(_res.Pen(170, 0, 0, 0, 2.6f), ox, oy, dx, dy);
                using (Pen guide = new Pen(Color.FromArgb(230, 255, 238, 130), 1.4f))
                { guide.DashStyle = DashStyle.Dash; g.DrawLine(guide, ox, oy, dx, dy); }
                if (HitTerrain(mr, dx, dy))
                    MapMarks.Diamond(g, _res, dx, dy, 5f, Color.Gold, Color.FromArgb(255, 40, 28, 12));
                else if (IsRound(w, h))
                {
                    float cx = x + w * .5f, cy = y + h * .5f;
                    float fx = dx - cx, fy = dy - cy;
                    float len = (float)Math.Sqrt(fx * fx + fy * fy);
                    if (len > .001f && w > 40f)
                    {
                        fx /= len; fy /= len;
                        float ax = cx + fx * (w * .5f - 19f), ay = cy + fy * (h * .5f - 19f);
                        PointF[] tip = _destinationTip;
                        tip[0] = new PointF(ax + fx * 8f, ay + fy * 8f);
                        tip[1] = new PointF(ax - fx * 5f - fy * 5f, ay - fy * 5f + fx * 5f);
                        tip[2] = new PointF(ax - fx * 5f + fy * 5f, ay - fy * 5f - fx * 5f);
                        g.FillPolygon(_res.Brush(255, 255, 214, 90), tip);
                        g.DrawPolygon(_res.Pen(255, 40, 28, 12, 1.5f), tip);
                    }
                }
            }

            // 현재 화면 범위(미니맵 안으로 자른다)
            float vx0 = Math.Max(x, x + (v.ToWorldX(0) - wx0) * k), vy0 = Math.Max(y, y + (v.ToWorldY(0) - wy0) * k);
            float vx1 = Math.Min(x + w, x + (v.ToWorldX(v.Width) - wx0) * k), vy1 = Math.Min(y + h, y + (v.ToWorldY(v.Height) - wy0) * k);
            if (vx1 - vx0 > 3f && vy1 - vy0 > 3f)
            {
                g.DrawRectangle(_res.Pen(110, 0, 0, 0, 3f), vx0, vy0, vx1 - vx0, vy1 - vy0);
                g.DrawRectangle(_res.Pen(225, 255, 255, 255, 1.2f), vx0, vy0, vx1 - vx0, vy1 - vy0);
            }

            // 나: 이동/바라보는 방향을 가리키는 화살촉 + 번지는 빛
            if (me != null && !me.Dead)
            {
                float mx, my; me.PosAt(now, out mx, out my);
                float cx = x + (mx - wx0) * k, cy = y + (my - wy0) * k;
                float fx = me.Moving ? me.DestX - mx : me.FaceX, fy = me.Moving ? me.DestY - my : me.FaceY;
                float fl = (float)Math.Sqrt(fx * fx + fy * fy);
                if (fl < 0.0001f) { fx = 0f; fy = -1f; } else { fx /= fl; fy /= fl; }
                float px = -fy, py = fx;
                float glow = 8.5f + 1.4f * (float)Math.Sin(now / 300.0);
                g.FillEllipse(_res.Brush(70, 255, 232, 90), cx - glow, cy - glow, glow * 2, glow * 2);
                PointF[] arrow = _selfArrow;
                arrow[0] = new PointF(cx + fx * 8f, cy + fy * 8f);
                arrow[1] = new PointF(cx - fx * 4.2f + px * 4.4f, cy - fy * 4.2f + py * 4.4f);
                arrow[2] = new PointF(cx - fx * 1.8f, cy - fy * 1.8f);
                arrow[3] = new PointF(cx - fx * 4.2f - px * 4.4f, cy - fy * 4.2f - py * 4.4f);
                using (Pen o = new Pen(Color.FromArgb(235, 40, 26, 0), 2.6f) { LineJoin = LineJoin.Round }) g.DrawPolygon(o, arrow);
                g.FillPolygon(_res.Brush(255, 255, 240, 170), arrow);
                using (Pen hi = new Pen(Color.FromArgb(230, 255, 255, 220), 1f) { LineJoin = LineJoin.Round }) g.DrawPolygon(hi, arrow);
            }

            // 살아 있는 효과: 내 둘레로 퍼지는 레이더 파문 + 가끔 지도를 비스듬히 훑는 빛
            {
                GfxState fs = g.Save();
                g.SetClip(mapClip, CombineMode.Intersect);
                if (me != null && !me.Dead)
                {
                    float mx, my; me.PosAt(now, out mx, out my);
                    float pcx = x + (mx - wx0) * k, pcy = y + (my - wy0) * k;
                    {
                        float ph = (now % 2200) / 2200f, rr = 4f + 30f * ph;
                        g.DrawEllipse(_res.Pen((int)(150 * (1f - ph)), 255, 236, 120, 1.4f), pcx - rr, pcy - rr, rr * 2f, rr * 2f);
                    }
                }
                float st2 = (now % 7000) / 7000f;
                if (st2 < 0.3f && d.Map == null)
                {
                    float f = st2 / 0.3f, sw = w * 0.22f, sxp = x - sw + (w + sw * 2f) * f, al = (float)Math.Sin(f * Math.PI);
                    PointF[] band = { new PointF(sxp, y + h), new PointF(sxp + sw, y + h), new PointF(sxp + sw + h * 0.5f, y), new PointF(sxp + h * 0.5f, y) };
                    g.FillPolygon(_res.Brush((int)(46 * al), 200, 230, 255), band);
                }
                g.Restore(fs);
            }

            GfxState labelClip = g.Save();
            g.SetClip(mapClip, CombineMode.Intersect);
            try { _labels.Draw(g, _res); } finally { g.Restore(labelClip); }
            // Compact north compass; keep it inside the existing map hit rectangle.
            float compassX = IsRound(w, h) ? x + w * 0.5f : x + 17f, compassY = y + 17f;
            g.FillEllipse(_res.Brush(235, 18, 24, 24), compassX - 12f, compassY - 12f, 24f, 24f);
            g.DrawEllipse(_res.Pen(245, 212, 178, 112, 1.2f), compassX - 12f, compassY - 12f, 24f, 24f);
            PointF[] north = { new PointF(compassX, compassY - 9f), new PointF(compassX - 3f, compassY + 1f), new PointF(compassX + 3f, compassY + 1f) };
            g.FillPolygon(_res.Brush(255, 244, 208, 132), north);
            g.DrawString("N", _res.Small, _res.Brush(255, 245, 220, 165), new RectangleF(compassX - 9f, compassY + 1f, 18f, 11f), _res.Center);
            g.Restore(markers);
            if (follow)
                using (GraphicsPath rim = MapShape(x, y, w, h, 1f))
                    g.DrawPath(_res.Pen(245, 190, 153, 87, 2f), rim);

            if (IsRound(w, h)) MapUiArt.Draw(g, "minimap_ring", new RectangleF(x, y, w, h));
            // Draw controls after restoring the terrain clip.
            if (d.Map != null && me != null && !me.Dead && IsRound(w, h) && w >= 100f)
            {
                for (int i = 0; i < 3; i++)
                {
                    RectangleF b = ZoomButton(mr, i);
                    bool hot = b.Contains(v.MouseX, v.MouseY);
                    bool enabled = i == 0 ? v.MiniMapZoom > 1 : i == 1 ? v.MiniMapZoom < 4 : true;
                    using (GraphicsPath p = P.RoundPath(b.X, b.Y, b.Width, b.Height, 5f))
                    {
                        g.FillPath(_res.Brush(245, hot && enabled ? 79 : 24, hot && enabled ? 61 : 31, 24), p);
                        g.DrawPath(_res.Pen(enabled ? 245 : 110, 210, 175, 108, 1f), p);
                    }
                    g.DrawString(i == 0 ? "−" : i == 1 ? "+" : v.MiniMapZoom + "x", _res.Small,
                        _res.Brush(enabled ? 255 : 120, 245, 220, 165), b, _res.Center);
                }
            }
            // Distance chip stays clear of the bottom zoom controls.
            if (me != null && !me.Dead && (me.Moving || hasRoute) && w >= 100f && h >= 100f)
            {
                float mx, my; me.PosAt(now, out mx, out my);
                float ddx = me.DestX - mx, ddy = me.DestY - my;
                float distance = (float)Math.Sqrt(ddx * ddx + ddy * ddy);
                RectangleF chip = new RectangleF(x + w * .25f, y + h - 48f, w * .5f, 19f);
                DrawInfoBand(g, chip);
                g.DrawString((hasRoute ? "경로 " + routeDistance.ToString("0") : "직선 " + distance.ToString("0")), _res.Small, _res.Brush(255, 255, 225, 150), chip, _res.Center);
            }
            // Information lives outside the clickable terrain rectangle.
            RectangleF panel = HudRenderer.MiniMapPanelRect(mr);
            float row = HudRenderer.MiniMapHeader, right = panel.Right - 6f;
            DrawInfoBand(g, new RectangleF(panel.X, panel.Y, panel.Width, HudRenderer.MiniMapHeader));
            float titleX = panel.X + MapButton.Inset + MapButton.Size + 4f;
            // WeatherLabel is the existing scene's combined time/weather label.
            // Clear daytime is represented by null when weather is enabled.
            string label = v.WeatherLabel ?? "";
            if (!string.Equals(_weatherLabel, label, StringComparison.Ordinal))
            {
                _weatherLabel = label;
                _weatherTime = label.Contains("밤") ? "밤" : label.Contains("해질녘") ? "해질녘" : "낮";
                _weatherKind = label.Replace("해질녘", "").Replace("밤", "").Replace("·", "").Trim();
                if (_weatherKind.Length == 0) _weatherKind = "맑음";
            }
            string tod = _weatherTime, weather = _weatherKind;
            float coordRight = right;
            if (v.Settings.WeatherOn)
            {
                float cy = panel.Y + row * 0.5f;
                float textWidth = _res.MeasureStableText(g, weather, _res.Small).Width + 4f;
                bool showText = right - titleX >= textWidth + 100f;
                float wx = right - (showText ? textWidth : 0f) - 9f;
                float tx = wx - 23f;
                DrawStatusIcon(g, tx, cy, tod);
                DrawStatusIcon(g, wx, cy, weather);
                if (showText)
                    g.DrawString(weather, _res.Small, _res.Brush(Color.FromArgb(245, 218, 232, 238)), new RectangleF(wx + 10f, panel.Y, textWidth, row), _res.Center);
                coordRight = tx - 10f;
                if (v.MouseY >= panel.Y && v.MouseY < panel.Y + row && v.MouseX >= tx - 10f && v.MouseX <= right)
                {
                    string tip = tod + " · " + weather;
                    float tw = _res.MeasureStableText(g, tip, _res.Small).Width + 16f;
                    RectangleF tr = new RectangleF(Math.Max(0f, right - tw), Math.Max(0f, panel.Y - 27f), tw, 23f);
                    DrawInfoBand(g, tr);
                    g.DrawString(tip, _res.Small, _res.Brush(Color.FromArgb(245, 218, 232, 238)), tr, _res.Center);
                }
            }
            if (me != null)
            {
                float mx, my; me.PosAt(now, out mx, out my);
                Chip(g, ((int)mx).ToString() + ", " + ((int)my).ToString(), titleX, panel.Y, false, Color.FromArgb(245, 218, 232, 238), coordRight - titleX, row);
            }
        }

        private void DrawStatusIcon(IGfx g, float x, float y, string state)
        {
            var bounds = new RectangleF(x - 12f, y - 12f, 24f, 24f);
            if (_res.TextCacheOn && _chromeRects.TryDraw(g, ("status", state), bounds,
                target => DrawStatusIconVector(target, x, y, state))) return;
            DrawStatusIconVector(g, x, y, state);
        }

        private void DrawStatusIconVector(IGfx g, float x, float y, string state)
        {
            Color c = Color.FromArgb(245, 239, 198, 104);
            if (state == "밤")
            {
                g.FillEllipse(_res.Brush(Color.FromArgb(245, 184, 209, 245)), x - 7f, y - 7f, 14f, 14f);
                g.FillEllipse(_res.Brush(245, 22, 32, 42), x - 1f, y - 8f, 12f, 12f);
            }
            else if (state == "낮" || state == "맑음" || state == "해질녘")
            {
                if (state == "해질녘") c = Color.FromArgb(245, 255, 155, 91);
                g.FillEllipse(_res.Brush(c), x - 4f, y - 4f, 8f, 8f);
                for (int i = 0; i < 8; ++i)
                {
                    double a = i * Math.PI / 4;
                    float dx = (float)Math.Cos(a), dy = (float)Math.Sin(a);
                    g.DrawLine(_res.Pen(c, 1.2f), x + dx * 6f, y + dy * 6f, x + dx * 8f, y + dy * 8f);
                }
            }
            else
            {
                c = state.Contains("모래") ? Color.FromArgb(245, 218, 183, 125) : Color.FromArgb(245, 174, 205, 230);
                g.FillEllipse(_res.Brush(c), x - 8f, y - 4f, 10f, 7f);
                g.FillEllipse(_res.Brush(c), x - 3f, y - 7f, 10f, 10f);
                g.FillEllipse(_res.Brush(c), x + 1f, y - 3f, 8f, 6f);
                for (int i = -1; i <= 1; ++i)
                {
                    float px = x + i * 5f;
                    if (state.Contains("눈")) g.FillEllipse(_res.Brush(c), px - 1f, y + 5f, 2f, 2f);
                    else if (state == "비" || state == "폭풍") g.DrawLine(_res.Pen(c, 1.3f), px, y + 4f, px - 2f, y + 8f);
                    else g.DrawLine(_res.Pen(c, 1.2f), x - 7f, y + 5f + i * 2f, x + 7f, y + 5f + i * 2f);
                }
            }
        }

        private void DrawInfoBand(IGfx g, RectangleF r)
        {
            if (_res.TextCacheOn && _chromeRects.TryDraw(g, "infoBand", r,
                target => DrawInfoBandVector(target, r))) return;
            DrawInfoBandVector(g, r);
        }

        private void DrawInfoBandVector(IGfx g, RectangleF r)
        {
            using (GraphicsPath p = P.RoundPath(r.X, r.Y, r.Width, r.Height, 5f))
            {
                g.FillPath(_res.Brush(248, 20, 24, 25), p);
                g.DrawPath(_res.Pen(220, 181, 153, 103, 1f), p);
            }
        }

        private void Chip(IGfx g, string text, float x, float y, bool right, Color textColor, float maxWidth, float ch)
        {
            if (string.IsNullOrEmpty(text) || maxWidth < 20f) return;
            GdiMetricState state = default;
            bool cacheable = _res.TextCacheOn && text.Length <= 160 && g is GdiGfx gdi && gdi.TryGetMetricState(out state);
            var key = (text, maxWidth, _res.Small, state);
            float cw;
            if (cacheable && _chipLayouts.TryGetValue(key, out var layout))
            {
                text = layout.Text; cw = layout.Width;
            }
            else
            {
                float available = maxWidth - 12f;
                if (_res.MeasureStableText(g, text, _res.Small).Width > available)
                {
                    string suffix = "…";
                    if (_res.MeasureStableText(g, suffix, _res.Small).Width > available) return;
                    int length = text.Length;
                    while (length > 0 && _res.MeasureStableText(g, text.Substring(0, length) + suffix, _res.Small).Width > available) --length;
                    if (length > 0 && char.IsHighSurrogate(text[length - 1])) --length;
                    text = text.Substring(0, length) + suffix;
                }
                cw = Math.Min(maxWidth, _res.MeasureStableText(g, text, _res.Small).Width + 12f);
                if (cacheable)
                {
                    if (_chipLayouts.Count >= 128) _chipLayouts.Clear();
                    _chipLayouts[key] = (text, cw);
                }
            }
            float cx = right ? x - cw : x;
            var rect = new RectangleF(cx, y, cw, ch);
            if (_res.TextCacheOn && _chipTextRects.TryDraw(g, (text, textColor.ToArgb(), _res.Small), rect,
                target => target.DrawString(text, _res.Small, _res.Brush(textColor), rect, _res.Center))) return;
            g.DrawString(text, _res.Small, _res.Brush(textColor), rect, _res.Center);
        }

        // ------------------------------------------------------------------ 한 번만 그리는 바탕

        private static void VGrad(IGfx g, RectangleF r, Color a, Color b, float angle)
        {
            using (LinearGradientBrush br = GfxBrush.Linear(r, a, b, angle)) g.FillRectangle(br, r.X, r.Y, r.Width, r.Height);
        }

        private Bitmap BuildBase(GameData d, MapColors pal, float w, float h, float k)
        {
            int bw = (int)Math.Ceiling(w + Pad * 2), bh = (int)Math.Ceiling(h + Pad * 2);
            Bitmap bmp = new Bitmap(bw, bh, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (GdiGfx g = GdiGfx.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Paint(g, d, pal, w, h, k);
            }
            return bmp;
        }

        private void Paint(IGfx g, GameData d, MapColors pal, float w, float h, float k)
        {
            float x = Pad, y = Pad;
            float wx0 = d.WorldMinX, wy0 = d.WorldMinY;

            // 부드러운 그림자
            for (int i = 0; i < 4; ++i)
                using (GraphicsPath sp = MapShape(x + 1f, y + 3f, w, h, -i))
                    g.FillPath(_res.Brush(26, 0, 0, 0), sp);

            using (GraphicsPath mp = MapShape(x, y, w, h))
            {
                GfxState st = g.Save();
                g.SetClip(mp, CombineMode.Intersect);

                // 바탕: 왼쪽 위가 밝고 오른쪽 아래가 어두운 그라데이션
                using (LinearGradientBrush bg = GfxBrush.Linear(new RectangleF(x, y, w, h + 1f), Col.Light(pal.Bg, 0.12f), Col.Dark(pal.Bg, 0.28f), LinearGradientMode.ForwardDiagonal))
                    g.FillPath(bg, mp);
                bool illustrated = false;
                if (d.Map != null)
                    illustrated = MapOverview.DrawPresentation(g, d, x - wx0 * k, y - wy0 * k, x + (d.Map.WorldWidth - wx0) * k, y + (d.Map.WorldHeight - wy0) * k);

                // 격자(100 단위)
                float gx = (float)Math.Ceiling(wx0 / 50f) * 50f;
                for (; gx < d.WorldMaxX; gx += 50f)
                    g.DrawLine(_res.Pen(illustrated ? 8 : 20, 255, 255, 255, 1f), x + (gx - wx0) * k, y, x + (gx - wx0) * k, y + h);
                float gy = (float)Math.Ceiling(wy0 / 50f) * 50f;
                for (; gy < d.WorldMaxY; gy += 50f)
                    g.DrawLine(_res.Pen(illustrated ? 8 : 20, 255, 255, 255, 1f), x, y + (gy - wy0) * k, x + w, y + (gy - wy0) * k);

                // 몬스터 서식지: 가운데가 진하고 가장자리로 옅어지는 붉은 빛
                for (int i = 0; i < d.Spawns.Count; ++i)
                {
                    SpawnRow sp = d.Spawns[i];
                    float r = Math.Max(3.5f, sp.Radius * k) + 2f;
                    float cx = x + (sp.X - wx0) * k, cy = y + (sp.Y - wy0) * k;
                    using (GraphicsPath ep = P.EllipsePath(cx, cy, r, r))
                    using (PathGradientBrush pb = new PathGradientBrush(ep))
                    {
                        pb.CenterColor = Color.FromArgb(78, 236, 92, 80);
                        pb.SurroundColors = new Color[] { Color.FromArgb(0, 236, 92, 80) };
                        g.FillPath(pb, ep);
                    }
                }

                // 장애물
                for (int i = 0; !illustrated && i < d.Blocks.Count; ++i)
                {
                    BlockRow b = d.Blocks[i];
                    if (b.IsCircle)
                    {
                        float r = Math.Max(d.Map != null ? 0.45f : 1.8f, b.R * k);
                        float cx = x + (b.X - wx0) * k, cy = y + (b.Y - wy0) * k;
                        if (d.Map == null) g.FillEllipse(_res.Brush(70, 0, 0, 0), cx - r + 0.8f, cy - r + 1.2f, r * 2, r * 2);
                        g.FillEllipse(_res.Brush(Color.FromArgb(d.Map != null ? 110 : 255, pal.Tree)), cx - r, cy - r, r * 2, r * 2);
                        if (d.Map == null) g.FillEllipse(_res.Brush(Color.FromArgb(110, Col.Light(pal.Tree, 0.6f))), cx - r * 0.62f, cy - r * 0.7f, r * 1.0f, r * 0.85f);
                        if (d.Map == null) g.DrawEllipse(_res.Pen(Color.FromArgb(150, Col.Dark(pal.Tree, 0.55f)), 1f), cx - r, cy - r, r * 2, r * 2);
                    }
                    else
                    {
                        float rx = x + (b.X - wx0) * k, ry = y + (b.Y - wy0) * k, rw = Math.Max(2f, b.W * k), rh = Math.Max(2f, b.H * k);
                        bool pool = ZoneTheme.IsPool(ZoneTheme.CurrentZoneId, b.X, b.Y, b.W, b.H);
                        Color c = pool ? pal.Pool : pal.Rock;
                        float rad = Math.Min(2.5f, Math.Min(rw, rh) / 3f);
                        if (!pool)
                            using (GraphicsPath sh = P.RoundPath(rx + 0.8f, ry + 1.2f, rw, rh, rad))
                                g.FillPath(_res.Brush(70, 0, 0, 0), sh);
                        using (GraphicsPath rp = P.RoundPath(rx, ry, rw, rh, rad))
                        {
                            using (LinearGradientBrush rb = GfxBrush.Linear(new RectangleF(rx, ry, rw, rh + 1f), Col.Light(c, pool ? 0.22f : 0.3f), Col.Dark(c, 0.22f), LinearGradientMode.Vertical))
                                g.FillPath(rb, rp);
                            g.DrawPath(_res.Pen(Color.FromArgb(pool ? 120 : 160, Col.Dark(c, 0.6f)), 1f), rp);
                        }
                        if (pool && rw > 6f && rh > 6f)      // 물/용암: 안쪽에 밝은 결
                            g.DrawLine(_res.Pen(Color.FromArgb(120, Col.Light(c, 0.7f)), 1f), rx + rw * 0.2f, ry + rh * 0.38f, rx + rw * 0.62f, ry + rh * 0.38f);
                    }
                }

                // 가장자리를 어둡게(비네트): 가운데로 시선이 모인다
                using (GraphicsPath vp = new GraphicsPath())
                {
                    vp.AddRectangle(new RectangleF(x, y, w, h));
                    using (PathGradientBrush pb = new PathGradientBrush(vp))
                    {
                        pb.CenterColor = Color.FromArgb(0, 0, 0, 0);
                        pb.SurroundColors = new Color[] { Color.FromArgb(28, 0, 0, 0) };
                        g.FillPath(pb, vp);
                    }
                }

                // 관문: 가장자리의 밝은 띠, 바깥을 가리키는 화살표, 건너편 존 이름
                for (int i = 0; i < d.Gates.Count; ++i)
                    PaintGate(g, d, d.Gates[i], x, y, w, h, k);

                // 가장자리 어둠(비네트)과 위쪽 유리빛: 지도가 안쪽으로 모여 보이고 판이 입체적으로 보인다
                const float Vg = 30f;
                VGrad(g, new RectangleF(x, y, w, Vg), Color.FromArgb(76, 0, 6, 14), Color.FromArgb(0, 0, 6, 14), 90f);
                VGrad(g, new RectangleF(x, y + h - Vg, w, Vg), Color.FromArgb(0, 0, 6, 14), Color.FromArgb(76, 0, 6, 14), 90f);
                VGrad(g, new RectangleF(x, y, Vg, h), Color.FromArgb(60, 0, 6, 14), Color.FromArgb(0, 0, 6, 14), 0f);
                VGrad(g, new RectangleF(x + w - Vg, y, Vg, h), Color.FromArgb(0, 0, 6, 14), Color.FromArgb(60, 0, 6, 14), 0f);
                VGrad(g, new RectangleF(x, y, w, h * 0.38f), Color.FromArgb(12, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f);
                g.Restore(st);
            }

            // UI11: layered metal bezel, baked into the existing static map bitmap.
            if (w >= 40f && h >= 40f)
            {
                using (GraphicsPath outer = MapShape(x, y, w, h, -4f))
                using (GraphicsPath middle = MapShape(x, y, w, h, -2f))
                using (GraphicsPath inner = MapShape(x, y, w, h, 1f))
                using (LinearGradientBrush metal = GfxBrush.Linear(new RectangleF(x, y - 4f, w, h + 8f), Color.FromArgb(255, 255, 232, 177), Color.FromArgb(255, 110, 73, 34), LinearGradientMode.Vertical))
                using (Pen gold = new Pen(metal, 3f))
                {
                    g.DrawPath(_res.Pen(255, 36, 25, 17, 3f), outer);
                    g.DrawPath(gold, middle);
                    g.DrawPath(_res.Pen(235, 35, 27, 18, 2f), inner);
                    foreach (float cx in new[] { x + (IsRound(w, h) ? w * 0.15f : 7f), x + w - (IsRound(w, h) ? w * 0.15f : 7f) })
                    foreach (float cy in new[] { y + (IsRound(w, h) ? h * 0.15f : 7f), y + h - (IsRound(w, h) ? h * 0.15f : 7f) })
                    {
                        PointF[] jewel = { new PointF(cx, cy - 5f), new PointF(cx + 5f, cy), new PointF(cx, cy + 5f), new PointF(cx - 5f, cy) };
                        g.FillPolygon(_res.Brush(255, 55, 39, 24), jewel);
                        g.DrawPolygon(_res.Pen(255, 223, 185, 109, 1f), jewel);
                        g.FillEllipse(_res.Brush(255, 102, 194, 199), cx - 1.6f, cy - 1.6f, 3.2f, 3.2f);
                    }
                }
            }

        }

        private void PaintGate(IGfx g, GameData d, ZoneGate gt, float x, float y, float w, float h, float k)
        {
            float cx, cy; ZoneGates.CenterOf(gt, d.WorldMinX, d.WorldMinY, d.WorldMaxX, d.WorldMaxY, out cx, out cy);
            float gx = x + (cx - d.WorldMinX) * k, gy = y + (cy - d.WorldMinY) * k;
            float half = Math.Max(5f, gt.Width * k * 0.5f);
            float ox = 0f, oy = 0f;                                  // 바깥 방향
            switch (gt.Edge) { case 'W': ox = -1f; break; case 'E': ox = 1f; break; case 'N': oy = -1f; break; default: oy = 1f; break; }
            float ax = Math.Abs(oy), ay = Math.Abs(ox);              // 가장자리를 따라가는 방향
            Color ac = MapPalette.For(ZoneTheme.For(gt.TargetZone)).Accent;
            Color lit = Color.FromArgb(255, Math.Min(255, ac.R + 40), Math.Min(255, ac.G + 40), Math.Min(255, ac.B + 40));

            // 가장자리 띠(안쪽으로 번지는 빛 + 밝은 선)
            g.DrawLine(_res.Pen(Color.FromArgb(70, ac), 7f), gx - ax * half, gy - ay * half, gx + ax * half, gy + ay * half);
            g.DrawLine(_res.Pen(Color.FromArgb(150, 0, 0, 0), 3.6f), gx - ax * half, gy - ay * half, gx + ax * half, gy + ay * half);
            g.DrawLine(_res.Pen(lit, 2f), gx - ax * half, gy - ay * half, gx + ax * half, gy + ay * half);

            // 바깥을 가리키는 화살표(가장자리에서 안쪽으로 6px 들어온 곳)
            MapMarks.Portal(g, _res, gx - ox * 7f, gy - oy * 7f, 8f, ay > 0.5f ? false : true, ac, lit, Environment.TickCount);         // 차원의 문 아이콘

            // 건너편 존 이름
            string name = "존 " + gt.TargetZone;
            if (string.IsNullOrEmpty(name)) return;
            float tx = gx - ox * 14f, ty = gy - oy * 14f;
            StringFormat f = _center;
            if (gt.Edge == 'W') { tx = x + 15f; ty = gy - 7f; f = _left; }
            else if (gt.Edge == 'E') { tx = x + w - 15f; ty = gy - 7f; f = _right; }
            else if (gt.Edge == 'N') { ty = y + 14f; tx = Math.Max(x + 34f, Math.Min(x + w - 34f, gx)); }
            else { ty = y + h - 28f; tx = Math.Max(x + 34f, Math.Min(x + w - 34f, gx)); }
            _res.OutlinedTextDirect(g, name, _res.Small, Color.FromArgb(235, lit), tx, ty, f);
        }
    }
}
