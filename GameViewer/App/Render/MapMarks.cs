//***************************************************************************
// MapMarks.cs : 미니맵과 월드맵 창이 같이 쓰는 작은 표식(점, 마름모, 별). 펜/브러시는 Resources 의 캐시를 쓰므로 마커마다 GDI 객체를 새로 만들지 않는다.
// 한 스레드(그리는 스레드)에서만 부른다.
//***************************************************************************
using System;
using System.Drawing;

namespace GameViewer.App.Render
{
    public static class MapMarks
    {
        private static readonly PointF[] Diamond4 = new PointF[4], Star10 = new PointF[10];

        /// <summary>외곽선 + 안쪽 색 + 왼쪽 위 하이라이트가 있는 동그란 점.</summary>
        public static void Dot(IGfx g, Resources res, float cx, float cy, float r, Color fill, Color outline)
        {
            g.FillEllipse(res.Brush(outline), cx - r - 1f, cy - r - 1f, (r + 1f) * 2, (r + 1f) * 2);
            g.FillEllipse(res.Brush(fill), cx - r, cy - r, r * 2, r * 2);
            g.FillEllipse(res.Brush(110, 255, 255, 255), cx - r * 0.55f, cy - r * 0.6f, r * 0.8f, r * 0.7f);
        }

        public static void Diamond(IGfx g, Resources res, float cx, float cy, float r, Color fill, Color outline)
        {
            PointF[] p = Diamond4;
            p[0] = new PointF(cx, cy - r); p[1] = new PointF(cx + r, cy); p[2] = new PointF(cx, cy + r); p[3] = new PointF(cx - r, cy);
            g.DrawPolygon(res.Pen(outline, 1.6f), p);
            g.FillPolygon(res.Brush(fill), p);
        }

        /// <summary>
        /// 차원의 문: 가장자리를 따라 세운 타원 고리(세로로 선 문). 바깥 빛 번짐 + 어두운 테두리 + 밝은 고리 + 안쪽 소용돌이 호 두 개(천천히 돈다) + 가운데 빛.
        /// horizontal 이면 문이 가로로 누운(N/S 가장자리) 모양이다. r 은 긴 반지름.
        /// </summary>
        public static void Portal(IGfx g, Resources res, float cx, float cy, float r, bool horizontal, Color accent, Color lit, long nowMs)
        {
            float rl = r, rs = r * 0.62f, w = horizontal ? rl : rs, h = horizontal ? rs : rl;
            g.FillEllipse(res.Brush(Color.FromArgb(46, accent)), cx - w - 4f, cy - h - 4f, 2 * w + 8f, 2 * h + 8f);
            g.FillEllipse(res.Brush(Color.FromArgb(120, 6, 8, 20)), cx - w, cy - h, 2 * w, 2 * h);
            g.FillEllipse(res.Brush(Color.FromArgb(150, accent)), cx - w * 0.62f, cy - h * 0.62f, w * 1.24f, h * 1.24f);
            g.FillEllipse(res.Brush(Color.FromArgb(190, 255, 255, 255)), cx - w * 0.26f, cy - h * 0.26f, w * 0.52f, h * 0.52f);
            float a0 = (float)((nowMs % 3000) / 3000.0) * 360f;
            g.DrawArc(res.Pen(Color.FromArgb(230, lit), 1.6f), cx - w * 0.6f, cy - h * 0.6f, w * 1.2f, h * 1.2f, a0, 120f);
            g.DrawArc(res.Pen(Color.FromArgb(230, lit), 1.6f), cx - w * 0.6f, cy - h * 0.6f, w * 1.2f, h * 1.2f, a0 + 180f, 120f);
            g.DrawEllipse(res.Pen(Color.FromArgb(230, 0, 0, 0), 4.2f), cx - w, cy - h, 2 * w, 2 * h);
            g.DrawEllipse(res.Pen(lit, 2.4f), cx - w, cy - h, 2 * w, 2 * h);
        }

        // UI33: consume the existing verified planner waypoints; never plan in rendering.
        public static bool Route(IGfx g, Resources res, GameViewer.Core.Logic.BossRush rush,
            float mx, float my, float originX, float originY, float scale, out float distance)
        {
            distance = 0f;
            if (rush == null || !rush.Active || rush.WaypointCount <= 0 || !float.IsFinite(mx) || !float.IsFinite(my) || !float.IsFinite(scale) || scale <= 0f) return false;
            int count = rush.WaypointCount;
            for (int i = 0; i < count; ++i)
            {
                var p = rush.Waypoint(i);
                if (!float.IsFinite(p.X) || !float.IsFinite(p.Y)) return false;
            }
            float px = mx, py = my;
            for (int i = 0; i < count; ++i)
            {
                var pt = rush.Waypoint(i);
                float dx = pt.X - px, dy = pt.Y - py;
                distance += (float)Math.Sqrt(dx * dx + dy * dy);
                float ax = originX + px * scale, ay = originY + py * scale;
                float bx = originX + pt.X * scale, by = originY + pt.Y * scale;
                g.DrawLine(res.Pen(210, 12, 30, 26, 3.5f), ax, ay, bx, by);
                g.DrawLine(res.Pen(245, 110, 235, 190, 1.6f), ax, ay, bx, by);
                px = pt.X; py = pt.Y;
            }
            Diamond(g, res, originX + px * scale, originY + py * scale, 5f,
                Color.FromArgb(110, 235, 190), Color.FromArgb(20, 45, 35));
            return true;
        }

        private static bool Icon(IGfx g, string name, float x, float y, float r)
        {
            if (MapUiArt.Get(name) == null) return false;
            MapUiArt.Draw(g, name, new RectangleF(x-r, y-r, r*2, r*2));
            return true;
        }
        public static void Boss(IGfx g, Resources res, float x, float y, float r, bool live)
        {
            if (!Icon(g, live ? "boss" : "boss_spawn", x, y, r))
                Star(g, res, x, y, r, Color.Gold, Color.FromArgb(90,44,0));
        }
        public static void Quest(IGfx g, Resources res, float x, float y, float r, bool ready)
        {
            if (!Icon(g, ready ? "quest_ready" : "quest", x, y, r))
                Diamond(g, res, x, y, r, ready ? Color.LightGreen : Color.Gold, Color.FromArgb(30,25,15));
        }
        public static void Landmark(IGfx g, Resources res, float x, float y, float r)
        {
            if (!Icon(g, "landmark", x, y, r)) Diamond(g,res,x,y,r,Color.LightGreen,Color.DarkGreen);
        }

        public static void Npc(IGfx g, Resources res, float x, float y, float r, Color accent)
        {
            Dot(g, res, x, y, r, accent, Color.FromArgb(20, 25, 25));
            if (Icon(g, "npc", x, y, r*.85f)) return;
            g.FillEllipse(res.Brush(255, 255, 245, 210), x-r*.27f, y-r*.55f, r*.54f, r*.54f);
            g.DrawLine(res.Pen(255, 255, 245, 210, 1.5f), x-r*.45f, y+r*.38f, x+r*.45f, y+r*.38f);
        }

        public static void Star(IGfx g, Resources res, float cx, float cy, float r, Color fill, Color outline)
        {
            PointF[] p = Star10;
            for (int i = 0; i < 10; ++i)
            {
                double a = -Math.PI / 2 + i * Math.PI / 5;
                float rr = (i % 2 == 0) ? r : r * 0.45f;
                p[i] = new PointF(cx + (float)Math.Cos(a) * rr, cy + (float)Math.Sin(a) * rr);
            }
            g.DrawPolygon(res.Pen(outline, 2.2f), p);
            g.FillPolygon(res.Brush(fill), p);
        }
    }
}
