using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using static Game.Tool.EventLogCollectionDiagnostics;
using Target=Game.Tool.EventLogBrowserService.Target;

namespace Game.Tool;

internal sealed class EventLogCollectionDiagnosticsDialog : Form
{
    private readonly Target[] targets;
    private readonly string plan,root;
    private readonly ComboBox selector=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=260};
    private readonly Button run=new(){Text="선택 그룹 진단",AutoSize=true},all=new(){Text="전체 그룹 진단 (최대 16)",AutoSize=true},cancel=new(){Text="취소",AutoSize=true,Enabled=false};
    private readonly Label status=new(){Dock=DockStyle.Fill,AutoEllipsis=true},details=new(){Dock=DockStyle.Fill,AutoEllipsis=true};
    private readonly DataGridView groups=Grid(),files=Grid(),events=Grid();
    private CancellationTokenSource? active;
    private bool closing;
    internal EventLogCollectionDiagnosticsDialog(Target[] targets,Target? selected,string plan,string root)
    {
        this.targets=targets.Where(t=>t.Enabled).OrderBy(t=>t.GroupId).ToArray();this.plan=plan;this.root=root;
        Text="LogServer 수집 지연 · 누락 진단";StartPosition=FormStartPosition.CenterParent;Size=new Size(1240,790);MinimumSize=new Size(850,530);
        foreach(var t in this.targets)selector.Items.Add(t);
        if(this.targets.Length>0)selector.SelectedIndex=Math.Max(0,Array.FindIndex(this.targets,t=>t.GroupId==selected?.GroupId));
        run.Enabled=all.Enabled=this.targets.Length>0&&EventLogBrowserService.Supported;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=5,Padding=new Padding(8)};
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,42));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,35));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,32));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,34));layout.RowStyles.Add(new RowStyle(SizeType.Percent,68));
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true};actions.Controls.AddRange(new Control[]{selector,run,all,cancel});
        layout.Controls.Add(actions,0,0);layout.Controls.Add(status,0,1);layout.Controls.Add(groups,0,2);layout.Controls.Add(details,0,3);
        var tabs=new TabControl{Dock=DockStyle.Fill};
        AddTab(tabs,"파일 · 체크포인트 후보",files);AddTab(tabs,"등록 지연 · EventId / LogId / TransactionId",events);
        layout.Controls.Add(tabs,0,4);Controls.Add(layout);
        Columns(groups,("범위 / DB",180),("수집 상태",160),("미수집 후보",90),("정체 후보",90),("정합성 불일치",115),("원본 미확인",100),("등록 지연 (중복 제외)",140),("Receipt/시간 이상 (중복 제외)",170),("표본 상태",180));
        Columns(files,("진단 상태",150),("상대 경로",540),("원본 바이트",105),("수집 바이트",105),("수정 UTC",155),("체크포인트 UTC",155),("검증",230));
        Columns(events,("표본",65),("이벤트 ID",265),("LogId",115),("TransactionId",265),("발생 UTC",155),("등록 UTC",155),("지연 초",90),("상태",180));
        status.Text="읽기 전용 · 지연 기준 5분 · 최근 1시간 최대 500건/표본 · 전체 조회는 자동 반복하지 않습니다.";
        details.Text="그룹을 진단한 뒤 결과 행을 선택하세요. 후보는 누락 확정이 아닙니다.";
        run.Click+=async(_,_)=>{if(selector.SelectedItem is Target t)await RunAsync(new[]{t});};
        all.Click+=async(_,_)=>await RunAsync(targets.Take(16).ToArray());
        cancel.Click+=(_,_)=>active?.Cancel();
        groups.SelectionChanged+=(_,_)=>ShowDetails();
        FormClosing+=(_,e)=>{if(active!=null){e.Cancel=true;closing=true;active.Cancel();status.Text="취소 후 닫는 중…";}};
    }
    private static DataGridView Grid()=>new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,MultiSelect=false,RowHeadersVisible=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,AutoGenerateColumns=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.None};
    private static void AddTab(TabControl tabs,string name,Control grid){var p=new TabPage(name);p.Controls.Add(grid);tabs.TabPages.Add(p);}
    private static void Columns(DataGridView g,params (string Name,int Width)[] columns)
    {foreach(var c in columns)g.Columns.Add(new DataGridViewTextBoxColumn{HeaderText=c.Name,Width=c.Width,SortMode=DataGridViewColumnSortMode.NotSortable});}
    private static string Time(DateTime? value)=>value?.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture)??"—";
    private static string Label(State s)=>s switch
    {
        State.Pending=>"신규 대기",State.MissingCandidate=>"미수집 후보",State.Progress=>"부분 수집 진행",State.Stalled=>"수집 정체 후보",
        State.MetadataComplete=>"완료 기록 (해시 미검증)",State.Verified=>"완료 기록 · 해시 일치",State.Conflict=>"정합성 불일치",
        State.SourceUnconfirmed=>"원본 표본 미확인",_=>"미확인"
    };
    private async Task RunAsync(Target[] selected)
    {
        if(active!=null||selected.Length==0)return;
        using var cts=new CancellationTokenSource(TimeSpan.FromMinutes(5));active=cts;
        run.Enabled=all.Enabled=selector.Enabled=false;cancel.Enabled=true;groups.Rows.Clear();files.Rows.Clear();events.Rows.Clear();
        try
        {
            int done=0;
            foreach(var t in selected)
            {
                cts.Token.ThrowIfCancellationRequested();
                status.Text=$"{t} 진단 중 ({done+1}/{selected.Length})";
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cts.Token);timeout.CancelAfter(TimeSpan.FromSeconds(45));
                try
                {
                    var result=await Task.Run(()=>ReadAsync(t,plan,root,timeout.Token),timeout.Token);
                    if(IsDisposed)return;
                    int Count(State s)=>result.Files.Count(f=>f.State==s);
                    int delays=result.Events.Where(e=>e.DelaySeconds>=Delay.TotalSeconds).Select(e=>e.EventId).Distinct(StringComparer.Ordinal).Count();
                    int abnormalities=result.Events.Where(e=>e.Status!="등록 지연"&&e.Status!="정상 범위").Select(e=>e.EventId).Distinct(StringComparer.Ordinal).Count();
                    int i=groups.Rows.Add(t.ToString(),result.Health.Status,Count(State.MissingCandidate),Count(State.Stalled),Count(State.Conflict),
                        Count(State.SourceUnconfirmed),delays,abnormalities,result.Limited?"부분 표본":"제한 내 표본");
                    groups.Rows[i].Tag=result;
                    if(Count(State.MissingCandidate)+Count(State.Stalled)+Count(State.Conflict)+abnormalities+delays>0)
                        groups.Rows[i].DefaultCellStyle.ForeColor=Color.Firebrick;
                }
                catch(OperationCanceledException) when(!cts.IsCancellationRequested){groups.Rows.Add(t.ToString(),"진단 시간 초과","—","—","—","—","—","—","미확인");}
                catch(OperationCanceledException){throw;}
                catch(Exception ex){groups.Rows.Add(t.ToString(),"진단 실패: "+ex.GetType().Name,"—","—","—","—","—","—","미확인");}
                done++;
            }
            status.Text=$"진단 종료 {done}/{selected.Length} 그룹 · 요청하지 않은 그룹/표본 밖 데이터 미검증"+(selected.Length==16&&targets.Length>16?" · 나머지는 개별 선택":"");
        }
        catch(OperationCanceledException){if(!IsDisposed)status.Text="진단 취소/전체 시간 제한 · 완료된 그룹 표본만 표시";}
        finally
        {
            active=null;
            if(!IsDisposed){run.Enabled=all.Enabled=selector.Enabled=true;cancel.Enabled=false;ShowDetails();if(closing)Close();}
        }
    }
    private void ShowDetails()
    {
        files.Rows.Clear();events.Rows.Clear();
        if(groups.SelectedRows.Count!=1||groups.SelectedRows[0].Tag is not Report r){details.Text="그룹 결과 없음 / 미확인";return;}
        details.Text=$"{r.Target} · DB UTC {Time(r.DbUtc)} · {r.ScopeNote} · 파일 {r.Files.Length} / 이벤트 표본 {r.Events.Length}";
        foreach(var f in r.Files.OrderBy(f=>f.State is State.Conflict or State.MissingCandidate or State.Stalled?0:1))
            files.Rows.Add(Label(f.State),f.Relative,f.Bytes,f.Offset,Time(f.ModifiedUtc),Time(f.UpdatedUtc),f.Note);
        foreach(var e in r.Events.OrderBy(e=>e.Status=="정상 범위"?1:0))
            events.Rows.Add(e.Sample,e.EventId,e.LogId,e.TransactionId,Time(e.OccurredUtc),Time(e.RegisteredUtc),e.DelaySeconds?.ToString("N1",CultureInfo.InvariantCulture),e.Status);
    }
}
