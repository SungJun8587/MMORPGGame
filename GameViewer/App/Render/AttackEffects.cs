//***************************************************************************
// AttackEffects.cs : 기본 공격 연출. 무기(검/활/지팡이/창/발톱)마다 다른 궤적과, 모든 타격에 붙는 충격 연출을 그린다.
//   MeleeSlash  근접 기본 공격: 검 = 겹친 초승달 궤적, 창 = 꿰뚫는 찌르기 줄기와 속도선, 발톱 = 세 줄 할퀴기
//   Tracer      원거리 기본 공격: 활 = 날아가는 화살, 지팡이 = 마력 구슬
//   Hit         타격 충격: 섬광, 별빛, 충격 고리, 방향성 파편 선, 중력 불꽃. 큰 피해는 고리와 먼지가 한 겹 더 붙는다.
// 파티클은 상태를 두지 않고 "연출 시작 시각 + 해시 난수" 로 매 프레임 같은 궤적을 계산한다(스냅샷이 항상 같다).
//***************************************************************************
using System;
using System.Drawing;
using GameViewer.Core;
using GameViewer.Core.World;
using GameViewer.Core.Logic;
using Core.Gfx;

namespace GameViewer.App.Render
{
    public sealed class AttackEffects
    {
        private enum Weapon { Generic, Sword, Bow, Staff, Lance, Claw }

        private readonly Resources _res;
        private readonly EffectRenderer _fx;
        private readonly MaterialFx _mat;
        private const float TwoPi = 6.2831853f;
        // Draw calls consume these immediately; the renderer owns the scratch arrays.
        private readonly PointF[] _ribbon = new PointF[22];
        private readonly PointF[] _wedge = new PointF[4];

        public AttackEffects(Resources res, EffectRenderer fx) { _res = res; _fx = fx; _mat = new MaterialFx(res, fx); }

        // ------------------------------------------------------------------ 도구

        private static Color Cc(int rgb, int a) { return Color.FromArgb(a < 0 ? 0 : (a > 255 ? 255 : (a & 0xF0) | (a >> 4)), (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }
        private static int QA(int a) { return Math.Max(0, Math.Min(255, (a + 8) & ~15)); }      // 알파를 16 단계로 묶어 펜/붓 캐시가 불어나지 않게 한다
        private Pen Pn(int rgb, int a, float width) { return _res.Pen(Cc(rgb, QA(a)), (float)Math.Round(Math.Max(0.5f, width) * 2f) / 2f); }
        private SolidBrush Br(int rgb, int a) { return _res.Brush(Cc(rgb, QA(a))); }
        private static float Ease(float p) { return Mx.Ease(p); }
        private static float Clamp01(float v) { return Mx.Clamp01(v); }
        private static int Mix(int a, int b, float t) { return Mx.MixRgb(a, b, t); }
        private static float Rn(ViewEffect fx, int i) { return Noise.Hash01(i * 7 + (int)(fx.StartMs & 0x7FFF), (int)(fx.EntityId & 0xFF) + i * 3, 0x3Bu); }
        private void Glow(IGfx g, int rgb, float cx, float cy, float r, float k) { _fx.Glow(g, Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255), cx, cy, r, r, k); }

        private void Star(IGfx g, int rgb, int a, float cx, float cy, float r, float rot, float w)
        {
            float c = (float)Math.Cos(rot), s = (float)Math.Sin(rot);
            Pen p = Pn(rgb, a, w);
            g.DrawLine(p, cx - c * r, cy - s * r, cx + c * r, cy + s * r);
            g.DrawLine(p, cx + s * r, cy - c * r, cx - s * r, cy + c * r);
            float d = r * 0.55f, c2 = (float)Math.Cos(rot + 0.785f), s2 = (float)Math.Sin(rot + 0.785f);
            Pen q = Pn(rgb, a / 2, Math.Max(0.5f, w - 1f));
            g.DrawLine(q, cx - c2 * d, cy - s2 * d, cx + c2 * d, cy + s2 * d);
            g.DrawLine(q, cx + s2 * d, cy - c2 * d, cx - s2 * d, cy + c2 * d);
        }

        private static Weapon WeaponOf(Entity e)
        {
            if (e == null) return Weapon.Generic;
            if (e.IsMonster) return Weapon.Claw;
            if (!e.IsPlayer) return Weapon.Generic;
            switch (e.TemplateId)
            {
                case 1: return Weapon.Sword;
                case 2: return Weapon.Bow;
                case 3: return Weapon.Staff;
                case 4: return Weapon.Lance;
            }
            return Weapon.Generic;
        }

        /// <summary>무기별 색 (주색, 밝은 보조색).</summary>
        private static void Palette(Weapon w, out int c1, out int c2)
        {
            switch (w)
            {
                case Weapon.Sword: c1 = 0xFFA83C; c2 = 0xFFF0C0; break;
                case Weapon.Bow: c1 = 0x6CD8FF; c2 = 0xF2FDFF; break;
                case Weapon.Staff: c1 = 0xB07CFF; c2 = 0xF4E8FF; break;
                case Weapon.Lance: c1 = 0x34D4E0; c2 = 0xE8FFFF; break;
                case Weapon.Claw: c1 = 0xFF4638; c2 = 0xFFE0D8; break;
                default: c1 = 0xFFC060; c2 = 0xFFFFF0; break;
            }
        }

        // ------------------------------------------------------------------ 근접

        /// <summary>근접 기본 공격. 무기에 맞는 그림이 있으면 그리고 true (false 면 기존 베기를 쓴다).</summary>
        public bool MeleeSlash(IGfx g, WorldModel w, ViewEffect fx, ViewState v, long now)
        {
            Entity c = w.Find(fx.EntityId);
            Weapon wp = WeaponOf(c);
            if (wp == Weapon.Generic || wp == Weapon.Bow || wp == Weapon.Staff) wp = c != null && c.IsPlayer ? Weapon.Sword : wp;
            if (wp == Weapon.Generic) return false;
            float p = fx.Progress(now);
            float cx = fx.X, cy = fx.Y;
            if (fx.HasAttackOrigin) { cx = fx.AttackOriginX; cy = fx.AttackOriginY; }
            else if (c != null) c.PosAt(now, out cx, out cy);
            int c1, c2; Palette(wp, out c1, out c2);
            switch (wp)
            {
                case Weapon.Lance: Thrust(g, fx, v, p, cx, cy, c1, c2, 1f); return true;
                case Weapon.Claw: DrawMonsterContact(g, c, fx, v, p, cx, cy, c1, c2); return true;
                default: DrawSword(g, fx, v, p, cx, cy, c1, c2); return true;
            }
        }

        /// <summary>검: 시전자 앞을 가르는 겹친 초승달 궤적과 끝에 맺히는 빛.</summary>
        private void DrawSword(IGfx g, ViewEffect fx, ViewState v, float p, float cx, float cy, int c1, int c2)
        {
            float sx = v.ToScreenX(cx), sy = v.ToScreenY(cy);
            float dx = v.ToScreenX(fx.X) - sx, dy = v.ToScreenY(fx.Y) - sy;
            float ang = (float)Math.Atan2(dy, dx);
            float deg = ang * 57.29578f;
            float rr = Math.Min(150f, v.Px(2.25f));
            if (rr < 2f) return;
            float ox = sx + (float)Math.Cos(ang) * v.Px(0.55f);
            float oy = sy - v.Px(1.25f) + (float)Math.Sin(ang) * v.Px(0.3f);
            float sweep = Ease(Clamp01(p / 0.44f));
            float fade = 1f - Ease(Clamp01((p - 0.15f) / 0.85f));
            float sign = fx.AlternateBasicAttack ? -1f : 1f;
            float head = deg + sign * (-86f + 172f * sweep);
            float extent = Math.Max(12f, Math.Min(108f, 172f * sweep + 16f));
            float tail = head - sign * extent;
            // Filled, tapered ribbon with a luminous edge, rather than parallel thick strokes.
            Ribbon(g, ox, oy, rr, tail, head, 0.31f, c1, (int)(115f * fade));
            Ribbon(g, ox, oy, rr, tail + (head - tail) * 0.18f, head, 0.125f, c2, (int)(230f * fade));
            float edgeStart = Math.Min(head, head - sign * Math.Min(extent, 55f));
            g.DrawArc(Pn(0xFFFFFF, (int)(245f * fade), Math.Clamp(rr * 0.035f, 1f, 3f)),
                ox - rr, oy - rr * 0.82f, rr * 2f, rr * 1.64f, edgeStart, Math.Min(extent, 55f));
            double ha = head * Math.PI / 180.0;
            float hx = ox + (float)Math.Cos(ha) * rr, hy = oy + (float)Math.Sin(ha) * rr * 0.82f;
            Glow(g, c2, hx, hy, Math.Min(42f, rr * 0.42f), 0.85f * fade);
            int n = v.Settings.Quality == GfxQuality.Low ? 2 : 4+CombatVisualPolicy.ExtraAccents(fx.SkillChainDepth);
            for (int k = 0; k < n; ++k)
            {
                double a = (head - sign * (10f + k * 17f)) * Math.PI / 180.0;
                float d = rr * (1f + 0.20f * p + 0.12f * Rn(fx, k));
                float tx = ox + (float)Math.Cos(a) * d, ty = oy + (float)Math.Sin(a) * d * 0.82f;
                g.DrawLine(Pn(c2, (int)(180f * fade), 1.5f), tx, ty,
                    tx + (float)Math.Cos(a) * rr * 0.12f, ty + (float)Math.Sin(a) * rr * 0.10f);
            }
        }

        /// <summary>
        /// 창: 손에서 대상 너머까지 꿰뚫는 찌르기. 뒤로 흩어지는 속도선과 창끝 번쩍임, 퍼지는 고리.
        /// power 1 은 기본 공격, 1.5 이상은 스킬(줄기가 굵고 고리와 방사선이 한 겹 더 붙는다).
        /// </summary>
        public void Thrust(IGfx g, ViewEffect fx, ViewState v, float p, float cx, float cy, int c1, int c2, float power)
        {
            float ax = v.ToScreenX(cx), ay = v.ToScreenY(cy) - v.Px(1.3f);
            float hx = v.ToScreenX(fx.X), hy = v.ToScreenY(fx.Y) - v.Px(1.1f);
            float dx = hx - ax, dy = hy - ay, dist = (float)Math.Sqrt(dx * dx + dy * dy);
            if (dist < 1f) { dx = 1f; dy = 0f; dist = 1f; }
            float ux = dx / dist, uy = dy / dist, nx = -uy, ny = ux;
            // 창 자체는 몸과 따로 그린 그림이므로 잔광은 창끝 앞(손에서 창 길이만큼 앞)에서 시작해 창을 가리지 않는다
            float lead = Math.Min(v.Px(1.9f), dist * 0.6f);
            ax += ux * lead; ay += uy * lead; dist -= lead;
            float total = dist + v.Px(1.1f);
            float t = Ease(Clamp01(p / 0.32f));
            float fade = 1f - Clamp01((p - 0.3f) / 0.7f);
            float tipD = total * t, tailD = total * Clamp01(t - 0.62f - 0.3f * Clamp01((p - 0.32f) / 0.4f));
            float w0 = v.Px(0.42f * power);
            PointF tip = new PointF(ax + ux * tipD, ay + uy * tipD), tail = new PointF(ax + ux * tailD, ay + uy * tailD);
            for (int k = 0; k < 3; ++k)
            {
                float wk = w0 * (1.55f - k * 0.5f);
                int col = k == 0 ? c1 : (k == 1 ? Mix(c1, c2, 0.55f) : 0xFFFFFF);
                int al = k == 0 ? 90 : (k == 1 ? 175 : 255);
                g.FillPolygon(Br(col, (int)(al * fade)), new PointF[] { tip, new PointF(tail.X + nx * wk, tail.Y + ny * wk), new PointF(tail.X - nx * wk, tail.Y - ny * wk) });
            }
            // 속도선: 창 줄기 뒤쪽으로 빠르게 늘어나는 가는 선
            for (int k = 0; k < 6; ++k)
            {
                float off = (k - 2.5f) * v.Px(0.17f) + (Rn(fx, k) - 0.5f) * v.Px(0.1f);
                float s0 = tipD * (0.25f + 0.35f * Rn(fx, k + 10)), s1 = tipD * (0.7f + 0.3f * Rn(fx, k + 20));
                g.DrawLine(Pn(c2, (int)(170 * fade), 1.5f), ax + ux * s0 + nx * off, ay + uy * s0 + ny * off, ax + ux * s1 + nx * off, ay + uy * s1 + ny * off);
            }
            Glow(g, c1, tip.X, tip.Y, v.Px(1.0f), 0.95f * fade);
            FxSprites.DrawA(g, FxSprites.Spear(), tip.X - ux * v.Px(0.5f * power), tip.Y - uy * v.Px(0.5f * power), v.Px(1.5f * power), (float)(Math.Atan2(uy, ux) * 180.0 / Math.PI), fade);
            Glow(g, 0xFFFFFF, tip.X, tip.Y, v.Px(0.5f), 1f * fade);
            // 맞는 순간: 대상에서 퍼지는 고리와 별빛
            float q = Clamp01((p - 0.22f) / 0.78f);
            if (q > 0f)
            {
                float rx = v.Px(0.5f + 1.5f * Ease(q));
                g.DrawEllipse(Pn(c2, (int)(230 * (1f - q)), 3f * (1f - q) + 1f), hx - rx, hy - rx * 0.7f, rx * 2, rx * 1.4f);
                Star(g, 0xFFFFFF, (int)(240 * (1f - q)), hx, hy, v.Px(1.0f * power) * (0.4f + 0.6f * Ease(q)), 0.4f, 2.5f);
                if (power > 1.2f)
                {
                    float q2 = Clamp01((p - 0.38f) / 0.62f);
                    if (q2 > 0f)
                    {
                        float r2 = v.Px(0.4f + 2.4f * Ease(q2));
                        g.DrawEllipse(Pn(c1, (int)(200 * (1f - q2)), 4f * (1f - q2) + 1f), hx - r2, hy - r2 * 0.7f, r2 * 2, r2 * 1.4f);
                    }
                    for (int k = 0; k < 10; ++k)
                    {
                        float a = Rn(fx, k + 150) * TwoPi, d0 = v.Px(0.4f) * (0.3f + q), d1 = v.Px(0.8f + 1.6f * Rn(fx, k + 160)) * Ease(q);
                        g.DrawLine(Pn(k % 2 == 0 ? c2 : c1, (int)(230 * (1f - q)), 2f), hx + (float)Math.Cos(a) * d0, hy + (float)Math.Sin(a) * d0 * 0.8f, hx + (float)Math.Cos(a) * (d0 + d1), hy + (float)Math.Sin(a) * (d0 + d1) * 0.8f);
                    }
                }
            }
        }

        private void Ribbon(IGfx g, float x, float y, float r, float tail, float head, float thickness, int color, int alpha)
        {
            if (alpha < 16) return;
            for (int i = 0; i <= 10; ++i)
            {
                float u = i / 10f;
                double a = (tail + (head - tail) * u) * Math.PI / 180.0;
                float cs = (float)Math.Cos(a), sn = (float)Math.Sin(a);
                float w = r * thickness * (float)Math.Sin(Math.PI * u) * (0.35f + 0.65f * u);
                _ribbon[i] = new PointF(x + cs * r, y + sn * r * 0.82f);
                _ribbon[21 - i] = new PointF(x + cs * (r - w), y + sn * (r - w) * 0.82f);
            }
            g.FillPolygon(Br(color, alpha), _ribbon);
        }

        /// <summary>Monster contact uses its attack style. Species-specific actor FX remain in MonsterFx.</summary>
        private void DrawMonsterContact(IGfx g, Entity c, ViewEffect fx, ViewState v, float p, float cx, float cy, int c1, int c2)
        {
            if (c != null && MonsterFx.Has(c)) return; // confirmed Hit still renders at the victim
            float hx = v.ToScreenX(fx.X), hy = v.ToScreenY(fx.Y) - v.Px(1.0f);
            float len = Math.Min(110f, v.Px(1.7f)), fade = 1f - Ease(Clamp01((p - 0.15f) / 0.85f));
            if (len < 2f) return;
            AttackStyle style = c == null ? AttackStyle.Lunge : AttackPose.StyleOf(c);
            if (style != AttackStyle.Lunge)
            {
                int col = style == AttackStyle.Hop ? 0xB5E995 : 0xFFB46B;
                float r = len * (0.35f + 0.95f * Ease(p));
                g.DrawEllipse(Pn(col, (int)(195f * fade), 2.5f), hx - r, hy - r * 0.44f, r * 2f, r * 0.88f);
                Glow(g, col, hx, hy, r * 0.85f, 0.7f * fade);
                return;
            }
            float direction = (float)Math.Atan2(hy + v.Px(1f) - v.ToScreenY(cy), hx - v.ToScreenX(cx));
            float a = direction + 0.65f, ux = (float)Math.Cos(a), uy = (float)Math.Sin(a);
            float nx = -uy, ny = ux;
            for (int k = 0; k < 3; ++k)
            {
                float q = Ease(Clamp01((p + 0.12f - k * 0.045f) / 0.27f));
                if (q <= 0f) continue;
                float off = (k - 1) * len * 0.23f;
                float x0 = hx - ux * len * 0.55f + nx * off, y0 = hy - uy * len * 0.55f + ny * off;
                float x1 = x0 + ux * len * q, y1 = y0 + uy * len * q;
                float ww = Math.Max(1f, len * 0.105f) * fade;
                _wedge[0] = new PointF(x0, y0);
                _wedge[1] = new PointF(x0 + ux * len * q * 0.58f + nx * ww, y0 + uy * len * q * 0.58f + ny * ww);
                _wedge[2] = new PointF(x1, y1);
                _wedge[3] = new PointF(x0 + ux * len * q * 0.58f - nx * ww, y0 + uy * len * q * 0.58f - ny * ww);
                g.FillPolygon(Br(c1, (int)(155f * fade)), _wedge);
                g.DrawLine(Pn(c2, (int)(235f * fade), 2f), x0, y0, x1, y1);
            }
        }

        // Compact, non-AOE attack tell for actual server basic windups, not a predicted hit zone.
        public void MonsterWindup(IGfx g, Entity e, ViewState v, Look look, float x, float y, long now)
        {
            if (!e.IsMonster || e.IsBoss || e.Dead || !e.Casting || e.CastSkillId < WorldModel.BasicAttackSkillIdBase ||
                e.CastTimeMs == 0 || now < e.CastStartMs || now - e.CastStartMs >= e.CastTimeMs) return;
            float p = AttackPose.CastProgress(e, now);
            if (p < 0f) return;
            float dx = e.FaceX, dy = e.FaceY * v.Ky;
            float ang = (float)(Math.Atan2(dy, dx) * 180.0 / Math.PI);
            float r = Math.Clamp(v.Px(look.HalfW * 0.8f + 0.25f), 4f, 50f);
            float fade = Ease(Clamp01(p * 2f));
            int col = AttackPose.StyleOf(e) == AttackStyle.Hop ? 0xD8C96F : 0xFF7050;
            g.DrawArc(Pn(col, (int)(185f * fade), 2f), x - r, y - r * 0.42f, r * 2f, r * 0.84f, ang - 55f, 110f);
            g.DrawArc(Pn(0xFFE7B6, (int)(235f * fade), 1.5f), x - r, y - r * 0.42f, r * 2f, r * 0.84f, ang - 55f, Math.Max(1f, 110f * p));
            if (v.Settings.Quality != GfxQuality.Low && p > 0.65f)
            {
                float ready=Ease((p-0.65f)/0.35f);
                Glow(g,col,x,y-v.Px(look.H*0.43f),r*0.76f,0.45f*ready);
                // Two inward ticks at the actual caster's feet, not an extra danger zone.
                for (int i=-1;i<=1;i+=2)
                {
                    float a=(ang+i*38f)*0.0174532925f;
                    float ux=MathF.Cos(a),uy=MathF.Sin(a)*0.42f;
                    float outer=r*(0.96f-0.18f*ready);
                    g.DrawLine(Pn(col,(int)(180f*ready),2f),x+ux*outer,y+uy*outer,x+ux*outer*0.72f,y+uy*outer*0.72f);
                }
            }
        }

        // ------------------------------------------------------------------ 원거리

        /// <summary>원거리 기본 공격. 활은 화살, 지팡이는 마력 구슬. 그 밖에는 false (기존 선을 쓴다).</summary>
        public bool Tracer(IGfx g, WorldModel w, ViewEffect fx, ViewState v, long now)
        {
            Entity c = w.Find(fx.EntityId);
            Weapon wp = WeaponOf(c);
            if (c != null && c.IsMonster)
            {
                MonsterTracer(g, c, fx, v, now);
                return true;
            }
            if (wp != Weapon.Bow && wp != Weapon.Staff) return false;
            float p = fx.Progress(now);
            float cx, cy;
            if (fx.HasAttackOrigin) { cx = fx.AttackOriginX; cy = fx.AttackOriginY; }
            else c.PosAt(now, out cx, out cy);
            float x0 = v.ToScreenX(cx), y0 = v.ToScreenY(cy) - v.Px(1.5f);
            float x1 = v.ToScreenX(fx.X), y1 = v.ToScreenY(fx.Y) - v.Px(1.1f);
            int c1, c2; Palette(wp, out c1, out c2);
            float t = 1f - (1f - Clamp01(p / 0.68f)) * (1f - Clamp01(p / 0.68f));
            float fade = 1f - Ease(Clamp01((p - 0.55f) / 0.45f));
            float hx = x0 + (x1 - x0) * t, hy = y0 + (y1 - y0) * t;
            // 발사 순간 시전자 손에서 번쩍
            if (p < 0.4f)
            {
                float m = 1f - p / 0.4f;
                Glow(g, c1, x0, y0, v.Px(wp == Weapon.Staff ? 1.1f : 0.8f) * (0.6f + 0.6f * (1f - m)), 0.9f * m);
                if (wp == Weapon.Staff) Star(g, c2, (int)(230 * m), x0, y0, v.Px(0.9f) * (0.5f + 0.5f * (1f - m)), p * 6f, 2f);
            }
            float tt = Math.Max(0f, t - (wp == Weapon.Bow ? 0.3f : 0.4f));
            float tx = x0 + (x1 - x0) * tt, ty = y0 + (y1 - y0) * tt;
            if (wp == Weapon.Bow)
            {
                g.DrawLine(Pn(c1, (int)(70 * fade), 8f), tx, ty, hx, hy);
                g.DrawLine(Pn(c1, (int)(150 * fade), 4f), tx, ty, hx, hy);
                g.DrawLine(Pn(0xFFFFFF, (int)(255 * fade), 1.5f), tx, ty, hx, hy);
                float dx = hx - tx, dy = hy - ty, l = (float)Math.Sqrt(dx * dx + dy * dy);
                if (l > 0.5f)
                {
                    dx /= l; dy /= l;
                    g.FillPolygon(Br(0xFFFFFF, (int)(255 * fade)), new PointF[] { new PointF(hx + dx * 7, hy + dy * 7), new PointF(hx - dy * 3.5f - dx * 3, hy + dx * 3.5f - dy * 3), new PointF(hx + dy * 3.5f - dx * 3, hy - dx * 3.5f - dy * 3) });
                }
                Glow(g, c1, hx, hy, v.Px(0.6f), 0.9f * fade);
                return true;
            }
            float r = v.Px(0.3f) * (0.9f + 0.15f * (float)Math.Sin(now / 50.0));
            for (int k = 6; k >= 1; --k)
            {
                float tk = Math.Max(0f, t - k * 0.05f);
                float kx = x0 + (x1 - x0) * tk + (Rn(fx, k + 200) - 0.5f) * r * 1.2f;
                float ky = y0 + (y1 - y0) * tk + (Rn(fx, k + 210) - 0.5f) * r * 1.2f;
                Glow(g, Mix(c1, 0x3A1C7A, k / 7f), kx, ky, r * (2.4f - k * 0.2f), 0.8f * fade * (1f - k * 0.1f));
            }
            Glow(g, c1, hx, hy, r * 3.2f, 0.95f * fade);
            Glow(g, c2, hx, hy, r * 1.8f, fade);
            g.FillEllipse(Br(0xFFFFFF, (int)(255 * fade)), hx - r * 0.6f, hy - r * 0.6f, r * 1.2f, r * 1.2f);
            for (int k = 0; k < 4; ++k)
            {
                double a = now / 70.0 + k * 1.5708;
                Glow(g, c2, hx + (float)Math.Cos(a) * r * 1.6f, hy + (float)Math.Sin(a) * r * 1.3f, r * 0.55f, 0.9f * fade);
            }
            return true;
        }

        // Enemy ranged basic attacks have a readable, species-influenced pulse
        // rather than the old generic golden line. Skill projectiles are unchanged.
        private void MonsterTracer(IGfx g, Entity c, ViewEffect fx, ViewState v, long now)
        {
            float cx, cy;
            if (fx.HasAttackOrigin) { cx = fx.AttackOriginX; cy = fx.AttackOriginY; }
            else c.PosAt(now, out cx, out cy);
            float x0 = v.ToScreenX(cx), y0 = v.ToScreenY(cy) - v.Px(1.1f);
            float x1 = v.ToScreenX(fx.X), y1 = v.ToScreenY(fx.Y) - v.Px(1.1f);
            float p = fx.Progress(now), t = Ease(Clamp01(p / 0.76f));
            float fade = 1f - Ease(Clamp01((p - 0.55f) / 0.45f));
            float hx = x0 + (x1 - x0) * t, hy = y0 + (y1 - y0) * t;
            float tx = x0 + (x1 - x0) * Math.Max(0f, t - 0.28f);
            float ty = y0 + (y1 - y0) * Math.Max(0f, t - 0.28f);
            string kind = MonsterFx.FxOf(c);
            int col = kind == "sonic" || kind == "bossbat" ? 0xC298FF :
                kind == "spores" || kind == "bossvenom" ? 0xB6E573 : 0xFF8C65;
            float r = Math.Clamp(v.Px(0.30f), 2f, 18f);
            g.DrawLine(Pn(col, (int)(90f * fade), Math.Min(7f, r)), tx, ty, hx, hy);
            g.DrawLine(Pn(Mix(col, 0xFFFFFF, 0.65f), (int)(220f * fade), 1.5f), tx, ty, hx, hy);
            Glow(g, col, hx, hy, r * 2.2f, 0.85f * fade);
            g.FillEllipse(Br(0xFFF3DF, (int)(220f * fade)), hx - r * 0.5f, hy - r * 0.5f, r, r);
        }

        // ------------------------------------------------------------------ 타격 충격

        /// <summary>타격 충격. 모든 피해에 붙는다. Value = 피해량, Variant 1 = 큰 피해, TargetId = 공격자.</summary>
        private readonly System.Collections.Generic.List<CombatParticle> _impactParticles = new(40);
        private readonly System.Collections.Generic.List<CombatParticle> _frameParticles = new(GameViewer.App.Forest.CombatParticleBatch.MaxParticles);
        private bool _frameParticleLayer, _frameDiscLayer, _frameGlowLayer;
        private float _frameDx,_frameDy;
        private int _frameWidth,_frameHeight;

        // Only the existing optional GPU path opts into an air-particle layer.
        // CPU-only configurations keep their original interleaved painter order.
        internal void BeginImpactFrame(IGfx g,int width,int height)
        {
            _frameParticles.Clear(); _impactParticles.Clear();
            _frameWidth=width; _frameHeight=height; _frameDx=_frameDy=0;
            _frameParticleLayer=g is GdiGfx gd && gd.CombatParticleConsumer!=null &&
                gd.CombatParticleLayerAllowed?.Invoke()==true && gd.TryGetWorldPrefixOffset(out _frameDx,out _frameDy);
            _frameDiscLayer=_frameParticleLayer && (g as GdiGfx)?.CombatParticleLaneAllowed?.Invoke(false)==true;
            _frameGlowLayer=_frameParticleLayer && (g as GdiGfx)?.CombatParticleLaneAllowed?.Invoke(true)==true;
        }

        private bool Outside(RectangleF b) =>
            CombatVisualPolicy.OutsideParticle(b.Left,b.Top,b.Right,b.Bottom,_frameDx,_frameDy,_frameWidth,_frameHeight);

        internal bool TryQueueAirGlow(IGfx g,CombatParticle p)
        {
            if(!_frameGlowLayer || !GameViewer.App.Forest.CombatParticleBatch.GeometryEligible(p,_frameDx,_frameDy)) return false;
            if(Outside(p.Bounds)) return true; // entire quad outside viewport
            if(_frameParticles.Count>=GameViewer.App.Forest.CombatParticleBatch.MaxParticles)
                SubmitParticles(g,_frameParticles);
            _frameParticles.Add(p);
            return true;
        }
        internal void EndImpactFrame(IGfx g)
        {
            try { SubmitParticles(g,_frameParticles); }
            finally { _frameParticleLayer=_frameDiscLayer=_frameGlowLayer=false; _frameParticles.Clear(); _impactParticles.Clear(); }
        }
        internal void AbortImpactFrame() { _frameParticleLayer=_frameDiscLayer=_frameGlowLayer=false; _frameParticles.Clear(); _impactParticles.Clear(); }
        private void Particle(IGfx g, bool collect, int rgb, int alpha, float x, float y, float radius)
        {
            if (radius <= 0f || alpha <= 0) return;
            var brush = Br(rgb, alpha);
            var bounds = new RectangleF(x-radius,y-radius,radius*2f,radius*2f);
            if (collect)
            {
                if (!_frameDiscLayer || !Outside(bounds)) _impactParticles.Add(new CombatParticle(bounds,brush.Color));
            }
            else g.FillEllipse(brush,bounds.X,bounds.Y,bounds.Width,bounds.Height);
        }
        private void FlushParticles(IGfx g)
        {
            if (_impactParticles.Count == 0) return;
            if (_frameDiscLayer && GameViewer.App.Forest.CombatParticleBatch.GeometryEligible(_impactParticles,0f,0f))
            {
                // Never drop overflow: submit the bounded previous group in order, then append.
                if (_frameParticles.Count+_impactParticles.Count>GameViewer.App.Forest.CombatParticleBatch.MaxParticles)
                    SubmitParticles(g,_frameParticles);
                _frameParticles.AddRange(_impactParticles); _impactParticles.Clear();
            }
            else SubmitParticles(g,_impactParticles);
        }
        private void SubmitParticles(IGfx g,System.Collections.Generic.List<CombatParticle> particles)
        {
            if (particles.Count==0) return;
            try
            {
                bool eligible=GameViewer.App.Forest.CombatParticleBatch.Eligible(particles,0f,0f);
                int glows=GameViewer.App.Forest.CombatParticleBatch.GlowCount(particles);
                if (eligible && g is GdiGfx gd && gd.CombatParticleConsumer?.Invoke(particles)==true)
                { gd.CombatParticleBatchReport?.Invoke(particles.Count,glows,true); return; }
                var cost=(g as GdiGfx)?.CombatParticleCpuCost;
                bool measure=cost!=null && eligible;
                long start=measure?System.Diagnostics.Stopwatch.GetTimestamp():0;
                foreach(var p in particles)
                {
                    if(p.Shape==CombatParticleShape.Glow) _fx.DrawCachedGlow(g,p);
                    else g.FillEllipse(_res.Brush(p.Color),p.Bounds.X,p.Bounds.Y,p.Bounds.Width,p.Bounds.Height);
                }
                if (measure) cost((System.Diagnostics.Stopwatch.GetTimestamp()-start)*1000.0/System.Diagnostics.Stopwatch.Frequency,particles.Count,glows);
                (g as GdiGfx)?.CombatParticleBatchReport?.Invoke(particles.Count,glows,false);
            }
            finally { particles.Clear(); }
        }

        public void Hit(IGfx g, WorldModel w, ViewEffect fx, ViewState v, float p, float sx, float sy)
        {
            Entity atk = fx.TargetId != 0 ? w.Find(fx.TargetId) : null;
            Weapon wp = WeaponOf(atk);
            int c1, c2; Palette(wp, out c1, out c2);
            bool heavy = fx.Variant == 1 || fx.CriticalHit;
            float scale = fx.CriticalHit ? 1.6f : (heavy ? 1.45f : 1f);
            if (fx.CriticalHit) c2 = 0xFFF0AE;
            float cy = sy - v.Px(1.1f), fade = 1f - p, e = Ease(p);
            // 섬광
            if (p < 0.5f) Glow(g, 0xFFFFFF, sx, cy, v.Px(0.9f * scale) * (0.6f + 0.8f * p), (1f - p * 2f));
            Glow(g, c1, sx, cy, v.Px(1.5f * scale) * (0.45f + 0.65f * e), 0.9f * fade);
            // 별빛
            Star(g, c2, (int)(250 * fade), sx, cy, v.Px(1.15f * scale) * (0.35f + 0.65f * e), p * 2.2f + Rn(fx, 90), heavy ? 3f : 2f);
            // 충격 고리
            float rr = v.Px(0.5f * scale + 1.6f * scale * e);
            g.DrawEllipse(Pn(c2, (int)(220 * fade), 3.5f * fade + 1f), sx - rr, cy - rr * 0.75f, rr * 2, rr * 1.5f);
            if (heavy)
            {
                float r2 = v.Px(0.4f + 2.6f * Ease(Clamp01(p * 1.3f)));
                g.DrawEllipse(Pn(c1, (int)(200 * fade), 4f * fade + 1f), sx - r2, sy - r2 * 0.5f, r2 * 2, r2);
            }
            // 방향성 파편 선: 맞은 방향으로 더 길게 튄다
            Entity tgt = fx.EntityId != 0 ? w.Find(fx.EntityId) : null;
            float dirA = float.NaN;
            if (fx.ImpactDirX != 0f || fx.ImpactDirY != 0f)
                dirA = (float)Math.Atan2(fx.ImpactDirY * v.Ky, fx.ImpactDirX);
            // Confirmed hit direction belongs to this event, not the victim's latest hit.
            int n = heavy ? 12 : 8;
            if (v.Settings.Quality == GfxQuality.Low) n = heavy ? 6 : 4;
            for (int k = 0; k < n; ++k)
            {
                float a;
                if (float.IsNaN(dirA)) a = k * TwoPi / n + Rn(fx, k + 100) * 0.4f;
                else a = dirA + (Rn(fx, k + 100) - 0.5f) * (k % 3 == 0 ? 3.2f : 1.7f);
                float len0 = v.Px((0.35f + 0.4f * Rn(fx, k)) * scale) * (0.3f + e), len1 = v.Px((1.1f + 1.3f * Rn(fx, k + 20)) * scale) * e;
                g.DrawLine(Pn(k % 2 == 0 ? c2 : c1, (int)(235 * fade), 2f), sx + (float)Math.Cos(a) * len0, cy + (float)Math.Sin(a) * len0 * 0.8f, sx + (float)Math.Cos(a) * (len0 + len1), cy + (float)Math.Sin(a) * (len0 + len1) * 0.8f);
            }
            // Short tapered impact blades, only for a confirmed critical event.
            if (fx.CriticalHit && p < 0.48f)
            {
                float q = p / 0.48f, f = 1f - Ease(q), a0 = float.IsNaN(dirA) ? 0.4f : dirA;
                float l = Math.Min(95f, v.Px(1.4f + 1.2f * Ease(q)));
                int blades = v.Settings.Quality == GfxQuality.Low ? 2 : 3;
                for (int k = 0; k < blades; ++k)
                {
                    float a = a0 + (k - (blades - 1) * 0.5f) * 0.85f;
                    float ux = (float)Math.Cos(a), uy = (float)Math.Sin(a), ww = l * 0.11f * f;
                    _wedge[0] = new PointF(sx - ux * l * 0.22f, cy - uy * l * 0.22f);
                    _wedge[1] = new PointF(sx - uy * ww, cy + ux * ww);
                    _wedge[2] = new PointF(sx + ux * l, cy + uy * l);
                    _wedge[3] = new PointF(sx + uy * ww, cy - ux * ww);
                    g.FillPolygon(Br(0xFFF0AE, (int)(225f * f)), _wedge);
                }
            }
            // 중력 불꽃
            int sparks = heavy ? 18 : 11;
            if (v.Settings.Quality == GfxQuality.Low) sparks = heavy ? 7 : 4;
            else if (v.Settings.Quality == GfxQuality.Medium) sparks = heavy ? 12 : 7;
            bool collect = _frameDiscLayer || (sparks*2 >= 24 && g is GdiGfx gd && gd.CombatParticleConsumer != null && gd.CombatParticleLaneAllowed?.Invoke(false)==true);
            _impactParticles.Clear();
            for (int k = 0; k < sparks; ++k)
            {
                float a = float.IsNaN(dirA) ? Rn(fx, k + 40) * TwoPi : dirA + (Rn(fx, k + 40) - 0.5f) * 3.6f;
                float spd = v.Px((1.4f + 3.0f * Rn(fx, k + 60)) * scale);
                float px = sx + (float)Math.Cos(a) * spd * p, py = cy + (float)Math.Sin(a) * spd * p * 0.8f - v.Px(0.9f) * p + v.Px(2.6f) * p * p;
                // 아주 작은 점이라 번짐 비트맵을 늘려 찍는 대신 타원 두 개로 그린다(크기 변환 DrawImage 가 느리다)
                int sc = Mix(c1, c2, Rn(fx, k + 80));
                float sr = v.Px(0.15f) * (1.25f - p);
                Particle(g,collect,sc,(int)(80*fade),px,py,sr*1.6f);
                Particle(g,collect,Mix(sc,0xFFFFFF,0.5f),(int)(240*fade),px,py,sr*0.7f);
            }
            if (collect) FlushParticles(g);
            if (tgt != null && tgt.IsMonster)
                _mat.Debris(g, GameViewer.Core.Logic.HitMaterial.Of(tgt.TemplateId, true), MaterialFx.Seed(fx), sx, cy, dirA, heavy, p, v);
            if (tgt != null && GameViewer.Core.Logic.DamageStyle.Tier(fx.Value, tgt.MaxHp) >= 3)
            {
                // 대형 피해: 몸을 가르는 X 자 번쩍임
                float L = v.Px(2.7f) * (0.35f + 0.65f * Ease(Clamp01(p * 2.2f))), wd = v.Px(0.16f) * (1f - p);
                for (int k = 0; k < 2; ++k)
                {
                    float ang = (k == 0 ? -0.62f : 0.62f) + (float.IsNaN(dirA) ? 0f : Math.Sign((float)Math.Cos(dirA)) * 0.12f);
                    float cs = (float)Math.Cos(ang), sn = (float)Math.Sin(ang);
                    PointF[] bl = { new PointF(sx - cs * L, cy - sn * L * 0.8f), new PointF(sx - sn * wd, cy + cs * wd), new PointF(sx + cs * L, cy + sn * L * 0.8f), new PointF(sx + sn * wd, cy - cs * wd) };
                    g.FillPolygon(Br(0xFFF4D0, (int)(235 * fade)), bl);
                }
            }
            if (heavy)
            {
                // 큰 타격은 바닥 먼지가 한 겹 더 퍼진다
                for (int k = 0; k < 7; ++k)
                {
                    float a = k * TwoPi / 7 + Rn(fx, k + 120);
                    float d = v.Px(0.5f + 1.5f * e) * (0.6f + 0.6f * Rn(fx, k + 130));
                    float r = v.Px(0.25f + 0.2f * Rn(fx, k + 140)) * (0.7f + p);
                    g.FillEllipse(Br(0x8C7E6C, (int)(110 * fade)), sx + (float)Math.Cos(a) * d - r, sy + (float)Math.Sin(a) * d * 0.5f - v.Px(0.2f + 0.5f * p) - r, r * 2, r * 2);
                }
            }
        }
    }
}
