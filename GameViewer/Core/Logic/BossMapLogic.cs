//***************************************************************************
// BossMapLogic.cs : 월드맵의 보스 표시와 클릭 이동(UI 비의존).
// 보스 위치는 Spawn 표의 보스 출현 위치이고, 시야에 살아 있는 보스가 있으면 그 보스의 현재 위치로 바뀐다. 영웅에게서 가까운 순으로 센다.
//***************************************************************************
using System;
using System.Collections.Generic;
using GameViewer.Core.Data;
using GameViewer.Core.World;

namespace GameViewer.Core.Logic
{
    public sealed class BossMark
    {
        public uint MonsterId;
        public string Name = "";
        public float X, Y;
        public bool Live;               // 시야에 살아 있는 보스의 현재 위치인가(아니면 출현 위치)
        public bool DeadObserved; public long RemainingMs = -1;
        // Cache by displayed values, not by frame or pooled object identity.
        private string _titleName, _titleText;
        private uint _titleLevel;
        private int _statusKind = -1;
        private long _statusSeconds;
        private string _statusText, _hoverTitle, _hoverStatus, _hoverText;

        public string TitleText
        {
            get
            {
                if (_titleText == null || _titleName != Name || _titleLevel != Level)
                {
                    _titleName = Name; _titleLevel = Level;
                    _titleText = Level == 0 ? Name : "Lv." + Level + " " + Name;
                }
                return _titleText;
            }
        }

        public string StatusText
        {
            get
            {
                int kind = ServerKnown
                    ? (Live ? 0 : RemainingMs < 0 ? 1 : RemainingMs == 0 ? 2 : 3)
                    : Live ? 4 : !DeadObserved ? 5 : RemainingMs > 0 ? 6 : 7;
                long seconds = kind == 3 || kind == 6
                    ? RemainingMs / 1000 + (RemainingMs % 1000 == 0 ? 0 : 1) : 0;
                if (_statusKind == kind && _statusSeconds == seconds) return _statusText;
                _statusKind = kind; _statusSeconds = seconds;
                switch (kind)
                {
                    case 0: _statusText = "출현 중"; break;
                    case 1: _statusText = "사망"; break;
                    case 2: _statusText = "확인 중"; break;
                    case 3: _statusText = (seconds / 60).ToString("00") + ":" + (seconds % 60).ToString("00"); break;
                    case 4: _statusText = "생존 관측"; break;
                    case 5: _statusText = "미확인"; break;
                    case 6: _statusText = "예상 " + seconds + "초"; break;
                    default: _statusText = "재출현 미확인"; break;
                }
                return _statusText;
            }
        }

        public string HoverText
        {
            get
            {
                string title = TitleText, status = StatusText;
                if (_hoverText == null || _hoverTitle != title || _hoverStatus != status)
                {
                    _hoverTitle = title; _hoverStatus = status;
                    _hoverText = title + " · " + status + " · 클릭: 이동";
                }
                return _hoverText;
            }
        }
        public ulong EntityId;
        public uint Level;
        public byte Grade;
        public bool ServerKnown;
        public float Distance;          // 영웅에서의 거리
    }

    public static class BossMapLogic
    {
        /// <summary>월드맵 보스 표시들(영웅에게서 가까운 순). 같은 보스 종류의 출현 위치는 각각 하나씩, 살아 있는 보스가 보이면 가장 가까운 출현 위치 대신 그 위치.</summary>
        public static List<BossMark> Build(GameData d, WorldModel w, long now, float heroX, float heroY)
        {
            var list = new List<BossMark>();
            BuildInto(d, w, now, heroX, heroY, list, null);
            return list;
        }

        // Buffers are owned by the caller; marks are valid until the next build.
        public static void BuildInto(GameData d, WorldModel w, long now, float heroX, float heroY,
            List<BossMark> list, List<BossMark> pool)
        {
            list.Clear();
            if (d == null) return;
            if (w != null && w.BossMapKnown)
            {
                foreach (var status in w.BossMap.Values)
                {
                    ulong? remaining = status.Remaining(now);
                    var mark = Rent(list, pool);
                    mark.EntityId = status.EntityId;
                    mark.MonsterId = status.MonsterId;
                    mark.Name = d.MonsterName(status.MonsterId);
                    mark.Level = status.Level;
                    mark.Grade = status.Grade;
                    mark.X = status.X; mark.Y = status.Y;
                    mark.Live = status.Alive; mark.DeadObserved = !status.Alive;
                    mark.ServerKnown = true;
                    mark.RemainingMs = remaining.HasValue
                        ? (long)Math.Min(remaining.Value, (ulong)(long.MaxValue - 999)) : -1;
                }
                Sort(list, heroX, heroY);
                return;
            }
            foreach (SpawnRow sp in d.Spawns)
            {
                BossRow b;
                if (!d.Bosses.TryGetValue(sp.MonsterId, out b)) continue;
                var mark = Rent(list, pool);
                mark.MonsterId = sp.MonsterId; mark.Name = b.Name ?? ""; mark.X = sp.X; mark.Y = sp.Y;
            }
            if (w != null)
            {
                foreach (KeyValuePair<ulong, Entity> kv in w.Entities)
                {
                    Entity e = kv.Value;
                    if (!e.IsBoss) continue;
                    float x, y; e.PosAt(now, out x, out y);
                    BossMark near = null; float bd = float.MaxValue;
                    for (int i = 0; i < list.Count; ++i)
                    {
                        if (list[i].Live || list[i].DeadObserved || list[i].MonsterId != e.TemplateId) continue;
                        float dd = (list[i].X - x) * (list[i].X - x) + (list[i].Y - y) * (list[i].Y - y);
                        if (dd < bd) { bd = dd; near = list[i]; }
                    }
                    if (near == null) { near = Rent(list, pool); near.MonsterId = e.TemplateId; near.Name = e.Boss.Name ?? ""; }
                    near.X = x; near.Y = y; near.Live = !e.Dead; near.DeadObserved = e.Dead;
                    if (e.Dead && e.DeathObserved && d.Monsters.TryGetValue(e.TemplateId, out var template) && template.RespawnMs > 0) near.RemainingMs = Math.Max(0L, (long)template.RespawnMs - Math.Max(0L, now-e.DeadAtMs));
                }
            }
            Sort(list, heroX, heroY);
        }

        private static BossMark Rent(List<BossMark> list, List<BossMark> pool)
        {
            int index = list.Count;
            if (pool == null)
            {
                var fresh = new BossMark();
                list.Add(fresh);
                return fresh;
            }
            if (index == pool.Count) pool.Add(new BossMark());
            BossMark mark = pool[index];
            mark.EntityId = 0; mark.MonsterId = 0; mark.Level = 0; mark.Grade = 0;
            mark.Name = ""; mark.X = 0; mark.Y = 0; mark.Distance = 0;
            mark.Live = false; mark.DeadObserved = false; mark.ServerKnown = false;
            mark.RemainingMs = -1;
            list.Add(mark);
            return mark;
        }

        private static void Sort(List<BossMark> list, float heroX, float heroY)
        {
            for (int i = 0; i < list.Count; ++i)
            {
                float dx = list[i].X - heroX, dy = list[i].Y - heroY;
                list[i].Distance = (float)Math.Sqrt(dx * dx + dy * dy);
            }
            for (int i = 1; i < list.Count; ++i)
            {
                if (CompareMarks(list[i - 1], list[i]) <= 0) continue;
                list.Sort(MarkComparison);
                break;
            }
        }

        private static readonly Comparison<BossMark> MarkComparison = CompareMarks;

        private static int CompareMarks(BossMark a, BossMark b)
        {
                int c = a.Distance.CompareTo(b.Distance);
                if (c != 0) return c;
                c = a.EntityId.CompareTo(b.EntityId);
                if (c != 0) return c;
                c = a.MonsterId.CompareTo(b.MonsterId);
                if (c != 0) return c;
                c = a.X.CompareTo(b.X);
                return c != 0 ? c : a.Y.CompareTo(b.Y);

        }

        /// <summary>월드맵의 화면 좌표(sx, sy)에 있는 보스 표시(반지름 radius 픽셀 안에서 가장 가까운 것). 없으면 null.</summary>
        public static BossMark AtMapPoint(IList<BossMark> marks, MapProjection m, float sx, float sy, float radius = 14f)
        {
            BossMark best = null; float bd = radius * radius;
            for (int i = 0; i < marks.Count; ++i)
            {
                float dx = m.ToScreenX(marks[i].X) - sx, dy = m.ToScreenY(marks[i].Y) - sy, dd = dx * dx + dy * dy;
                if (dd <= bd) { bd = dd; best = marks[i]; }
            }
            return best;
        }
    }
}
