//***************************************************************************
// ServerAttendance.cs : 출석 이벤트를 서버와 연결하는 IAttendanceBackend.
// 출석 요청을 보내고, 서버 응답(World.LastAttendanceRes)이 오면 done 을 부른다. 이벤트 목록은 데이터 표(Attendance/AttendanceReward)로,
// 누적 일수와 마지막 출석한 날과 오늘 번호는 World 의 출석 현황(Attendance/AttendanceToday)을 Pump 에서 모델에 옮겨 적는다.
//***************************************************************************
using System;
using System.Collections.Generic;
using GameViewer.Core.Data;
using GameViewer.Core.Protocol;
using GameViewer.Core.World;

namespace GameViewer.Core.Ui
{
    public sealed class ServerAttendanceBackend : IAttendanceBackend
    {
        private readonly UiAttendance _m;
        private readonly Func<ViewerSession> _session;
        private Action<UiResult> _done; private int _seq, _noticeSeq;
        private readonly List<UiAttendanceEvent> _definitions = new List<UiAttendanceEvent>();

        public ServerAttendanceBackend(UiAttendance model, Func<ViewerSession> session) { _m = model; _session = session; }

        /// <summary>데이터 표로 이벤트 목록을 다시 만든다. 접속(또는 존 이동)으로 데이터가 바뀔 때 부른다.</summary>
        public void SyncData(GameData data)
        {
            _definitions.Clear();
            _m.Events.Clear();
            _m.Today = 0;
            _noticeSeq = 0;
            if (_done != null)
            {
                Action<UiResult> d = _done; _done = null;
                d(UiResult.Fail("접속 상태가 변경되었습니다"));
            }
            if (data != null)
                foreach (AttendanceEventRow r in data.AttendanceEvents)
                {
                    UiAttendanceEvent e = new UiAttendanceEvent { Id = r.Id, Name = r.Name, Title = string.IsNullOrEmpty(r.Title) ? r.Name : r.Title, Desc = r.Desc, Days = r.Days };
                    foreach (AttendanceRewardRow w in r.Rewards) e.Rewards.Add(new UiAttendanceReward { Day = w.Day, IsCurrency = w.IsCurrency, Id = w.IsCurrency ? w.CurrencyId : w.ItemId, Count = w.Count });
                    _definitions.Add(e);
                }
            ++_m.Version;
        }

        private static bool Live(ViewerSession s) { return s != null && s.State == SessionState.InZone; }

        public void Refresh() { ViewerSession s = _session(); if (Live(s)) s.RequestAttendanceState(); }

        public void CheckIn(uint eventId, Action<UiResult> done)
        {
            ViewerSession s = _session();
            if (!Live(s)) { done(UiResult.Fail("서버에 접속해 있지 않습니다")); return; }
            if (!s.World.AttendanceKnown || _m.Claimable == 0 ||
                (eventId != 0 && (_m.Find(eventId) == null || !_m.Find(eventId).CanCheckIn(_m.Today))))
            { done(UiResult.Fail("출석할 수 있는 이벤트가 없습니다")); return; }
            if (_done != null) { done(UiResult.Fail("이전 요청을 처리하는 중입니다")); return; }
            _seq = s.World.AttendanceSeq; _done = done;
            if (!s.CheckInAttendance(eventId)) { _done = null; done(UiResult.Fail("요청을 보내지 못했습니다")); }
        }

        public bool Pump()
        {
            ViewerSession s = _session();
            bool changed = false;
            if (!Live(s))
            {
                if (_done != null) { Action<UiResult> d = _done; _done = null; d(UiResult.Fail("서버와 연결이 끊겼습니다")); changed = true; }
                if (_m.Events.Count != 0 || _m.Today != 0)
                { _m.Events.Clear(); _m.Today = 0; ++_m.Version; changed = true; }
                return changed;
            }
            WorldModel w = s.World;
            if (w.AttendanceKnown)
            {
                // 서버가 현황을 보내기 전에는 목록을 공개하지 않는다.
                // 현황에 기록이 없는 정의는 아직 한 번도 출석하지 않은 이벤트다.
                bool diff = _m.Today != w.AttendanceToday;
                int visible = 0;
                foreach (UiAttendanceEvent e in _definitions)
                {
                    uint done = 0, last = 0;
                    foreach (AttendanceEntry x in w.Attendance) if (x.EventId == e.Id) { done = Math.Min(x.DaysDone, e.Days); last = x.LastDay; break; }
                    if (e.DaysDone != done || e.LastDay != last) { e.DaysDone = done; e.LastDay = last; diff = true; }
                    if (e.Finished) continue; // 완료된 이벤트만 숨긴다. 오늘 출석 완료와는 다르다.
                    if (visible == _m.Events.Count) { _m.Events.Add(e); diff = true; }
                    else if (!ReferenceEquals(_m.Events[visible], e)) { _m.Events[visible] = e; diff = true; }
                    ++visible;
                }
                if (_m.Events.Count > visible)
                {
                    _m.Events.RemoveRange(visible, _m.Events.Count - visible);
                    diff = true;
                }
                _m.Today = w.AttendanceToday;
                if (diff) { ++_m.Version; changed = true; }
            }
            else if (_m.Events.Count != 0 || _m.Today != 0)
            {
                _m.Events.Clear(); _m.Today = 0; ++_m.Version; changed = true;
            }
            if (w.AttendanceSeq < _noticeSeq) _noticeSeq = 0;                  // 존 이동으로 세션이 새로 시작됨
            if (w.AttendanceKnown && _done == null && w.AttendanceSeq != _noticeSeq && w.LastAttendanceRes != null)
            {
                // 요청하지 않았는데 온 결과 = 입장 때 서버가 자동으로 출석해 준 것
                _noticeSeq = w.AttendanceSeq;
                if (w.LastAttendanceRes.Result == (byte)AttendanceResult.Ok) { _m.Notice = "오늘의 출석 보상을 받았습니다" + (w.LastAttendanceRes.Mailed != 0 ? " (가방이 가득 차 아이템은 우편으로 보냈습니다)" : ""); ++_m.NoticeSeq; changed = true; }
            }
            if (_done != null && w.AttendanceSeq != _seq && w.LastAttendanceRes != null)
            {
                _noticeSeq = w.AttendanceSeq;
                ZcAttendanceRes r = w.LastAttendanceRes; Action<UiResult> d = _done; _done = null;
                string text = ZcAttendanceRes.Text(r);
                d(r.Result == (byte)AttendanceResult.Ok ? UiResult.Success(text) : UiResult.Fail(text));
                changed = true;
            }
            return changed;
        }
    }
}
