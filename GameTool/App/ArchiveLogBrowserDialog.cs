using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Core.EventLog;
using static Core.EventLog.LogArchiveSearch;
using static Game.Tool.UnifiedEventLogService;

namespace Game.Tool;

internal sealed class ArchiveLogBrowserDialog : Form
{
    private readonly TextBox root=new(){Width=480};
    private readonly ComboBox target=new(){Width=240,DropDownStyle=ComboBoxStyle.DropDownList},category=new(){Width=165,DropDownStyle=ComboBoxStyle.DropDownList},
        mode=new(){Width=185,DropDownStyle=ComboBoxStyle.DropDownList};
    private readonly DateTimePicker from=new(){Width=170,Format=DateTimePickerFormat.Custom,CustomFormat="yyyy-MM-dd HH:mm:ss"},
        to=new(){Width=170,Format=DateTimePickerFormat.Custom,CustomFormat="yyyy-MM-dd HH:mm:ss"};
    private readonly TextBox account=new(){Width=90,MaxLength=19},character=new(){Width=90,MaxLength=19},channel=new(){Width=55,MaxLength=10},
        eventId=new(){Width=245,MaxLength=36},transaction=new(){Width=245,MaxLength=36},correlation=new(){Width=245,MaxLength=36},keyword=new(){Width=220,MaxLength=100};
    private readonly Button browse=new(){Text="폴더 선택",AutoSize=true},discover=new(){Text="보관본 목록",AutoSize=true},
        search=new(){Text="검색",AutoSize=true,Enabled=false},cancel=new(){Text="취소",AutoSize=true,Enabled=false},
        errors=new(){Text="오류·인덱스 상세",AutoSize=true,Enabled=false},
        buildIndex=new(){Text="선택 인덱스 갱신",AutoSize=true,Enabled=false};
    private readonly CheckBox useIndex=new(){Text="인덱스 사용/자동 생성",AutoSize=true,Checked=true,Margin=new Padding(10,7,0,0)};
    private readonly string? indexRoot=DefaultIndexRoot();
    private readonly Label status=new(){Dock=DockStyle.Fill,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
    private readonly DataGridView catalog=Grid(true),results=Grid(false);
    private readonly TextBox details=new(){Dock=DockStyle.Fill,ReadOnly=true,Multiline=true,WordWrap=false,ScrollBars=ScrollBars.Both,Font=new Font("Consolas",10)};
    private readonly FlowLayoutPanel[] rows=Enumerable.Range(0,5).Select(_=>Panel()).ToArray();
    private Catalog? loaded;
    private string? loadedRoot;
    private CancellationTokenSource? running;
    private bool closing;
    private string errorText="";
    private sealed record Choice(EventCategory? Value,string Text){public override string ToString()=>Text;}
    private sealed record ModeChoice(SearchMode Value,string Text){public override string ToString()=>Text;}
    private SearchMode Mode=>mode.SelectedItem is ModeChoice c?c.Value:SearchMode.Archive;
    internal ArchiveLogBrowserDialog(string repositoryRoot,int? initialGroup,DateTime? initialFrom=null,DateTime? initialTo=null)
    {
        Text="게임 이벤트 · 현재 LogDB / 과거 아카이브 통합 검색 (읽기 전용)";StartPosition=FormStartPosition.CenterParent;
        Size=new Size(1420,900);MinimumSize=new Size(940,690);
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=1,RowCount=8};
        for(int i=0;i<5;i++){layout.RowStyles.Add(new RowStyle(SizeType.Absolute,38));layout.Controls.Add(rows[i],0,i);}
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,34));layout.RowStyles.Add(new RowStyle(SizeType.Percent,66));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,32));
        Pair(rows[0],"조회 대상",mode);Pair(rows[0],"보관 루트",root);rows[0].Controls.Add(browse);rows[0].Controls.Add(discover);Pair(rows[1],"LogDB 그룹",target);Pair(rows[1],"분류",category);
        Pair(rows[1],"UTC 시작",from);Pair(rows[1],"UTC 종료(미포함)",to);
        Pair(rows[2],"계정 ID",account);Pair(rows[2],"캐릭터 ID",character);Pair(rows[2],"채널",channel);Pair(rows[2],"검색어",keyword);
        Pair(rows[3],"EventId",eventId);Pair(rows[3],"TransactionId",transaction);Pair(rows[3],"CorrelationId",correlation);
        rows[4].Controls.Add(search);rows[4].Controls.Add(cancel);rows[4].Controls.Add(errors);rows[4].Controls.Add(useIndex);rows[4].Controls.Add(buildIndex);
        rows[4].Controls.Add(new Label{Text="보관본 최대 32개 선택 · 최신 조회 최대 500건 · 기간: 보관 366일 / DB 포함 31일",AutoSize=true,Margin=new Padding(12,8,0,0)});
        Columns(catalog,("형식",115),("그룹",65),("DB",135),("기간/원본 파일",330),("건수",90),("상태",170),("폴더",330));
        Columns(results,("발생 UTC",180),("분류",125),("이벤트",150),("결과",105),("계정",95),("캐릭터",95),("채널",60),
            ("EventId",245),("TransactionId",245),("CorrelationId",245),("LogId",105),("등록 UTC",180),("출처",285),("충돌",75));
        layout.Controls.Add(catalog,0,5);
        var split=new SplitContainer{Dock=DockStyle.Fill,Orientation=Orientation.Horizontal,Size=new Size(900,400),SplitterDistance=210,Panel1MinSize=95,Panel2MinSize=75};
        split.Panel1.Controls.Add(results);split.Panel2.Controls.Add(details);layout.Controls.Add(split,0,6);layout.Controls.Add(status,0,7);Controls.Add(layout);
        root.Text=Directory.Exists(repositoryRoot)?repositoryRoot:"";
        mode.Items.AddRange(new object[]{new ModeChoice(SearchMode.Archive,"과거 아카이브"),new ModeChoice(SearchMode.Live,"현재 LogDB"),
            new ModeChoice(SearchMode.Combined,"현재 + 과거 통합")});
        mode.SelectedIndex=0;useIndex.Checked=indexRoot!=null;
        category.Items.Add(new Choice(null,"전체"));foreach(var c in Enum.GetValues<EventCategory>())category.Items.Add(new Choice(c,c.ToString()));category.SelectedIndex=0;
        to.Value=initialTo??DateTime.UtcNow.AddMinutes(1);from.Value=initialFrom??to.Value.AddDays(-30);
        try
        {
            var targets=EventLogBrowserService.LoadTargets(repositoryRoot);target.Items.AddRange(targets.Cast<object>().ToArray());
            if(initialGroup.HasValue)target.SelectedItem=targets.FirstOrDefault(x=>x.GroupId==initialGroup);
            else if(target.Items.Count>0)target.SelectedIndex=0;
            if(target.SelectedIndex<0)status.Text="LogDB 그룹을 선택하세요.";
        }
        catch(Exception e){status.Text="그룹 설정 읽기 실패: "+e.GetType().Name;discover.Enabled=false;}
        browse.Click+=(_,_)=>{using var dlg=new FolderBrowserDialog{Description="EL14 보관본 폴더 또는 상위 폴더 선택"};if(dlg.ShowDialog(this)==DialogResult.OK)root.Text=dlg.SelectedPath;};
        root.TextChanged+=(_,_)=>{loaded=null;loadedRoot=null;catalog.Rows.Clear();ClearResults();UpdateButtons();};
        target.SelectedIndexChanged+=(_,_)=>{ShowCatalog();InvalidateSearch();};
        mode.SelectedIndexChanged+=(_,_)=>{InvalidateSearch();UpdateButtons();};
        catalog.SelectionChanged+=(_,_)=>{if(running==null)ClearResults();UpdateButtons();};
        foreach(var control in new Control[]{from,to,category,account,character,channel,eventId,transaction,correlation,keyword})
        {
            if(control is TextBox t)t.TextChanged+=(_,_)=>InvalidateSearch();
            if(control is ComboBox cb)cb.SelectedIndexChanged+=(_,_)=>InvalidateSearch();
            if(control is DateTimePicker dt)dt.ValueChanged+=(_,_)=>InvalidateSearch();
        }
        discover.Click+=async (_,_)=>await Discover();
        search.Click+=async (_,_)=>await Search();
        buildIndex.Click+=async (_,_)=>await BuildIndex();
        useIndex.CheckedChanged+=(_,_)=>{InvalidateSearch();UpdateButtons();};
        cancel.Click+=(_,_)=>running?.Cancel();
        errors.Click+=(_,_)=>details.Text=errorText;
        results.SelectionChanged+=(_,_)=>details.Text=results.SelectedRows.Count==1&&results.SelectedRows[0].Tag is Row r?r.Preview:errorText;
        FormClosing+=(_,e)=>{if(running!=null){closing=true;e.Cancel=true;running.Cancel();}};
        StudioTheme.Apply(this);StudioTheme.StylePrimary(search);UpdateButtons();
    }
    private static FlowLayoutPanel Panel()=>new(){Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true,Margin=new Padding(0)};
    private static void Pair(FlowLayoutPanel panel,string text,Control field)
    {panel.Controls.Add(new Label{Text=text,AutoSize=true,Margin=new Padding(5,8,4,0)});field.Margin=new Padding(0,4,8,0);panel.Controls.Add(field);}
    private static DataGridView Grid(bool multi)=>new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,
        RowHeadersVisible=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,MultiSelect=multi,AutoGenerateColumns=false};
    private static void Columns(DataGridView grid,params (string,int)[] specs)
    {foreach(var (name,width) in specs)grid.Columns.Add(new DataGridViewTextBoxColumn{HeaderText=name,Width=width,SortMode=DataGridViewColumnSortMode.NotSortable});}
    private void ClearResults(){errorText="";errors.Enabled=false;results.Rows.Clear();details.Clear();}
    private void InvalidateSearch(){ClearResults();status.Text="필터 변경 · 다시 검색하세요."; }
    private void UpdateButtons()
    {
        bool idle=running==null;
        bool archive=Mode!=SearchMode.Live,live=Mode!=SearchMode.Archive;
        bool validArchive=loadedRoot!=null&&catalog.SelectedRows.Count is >=1 and <=MaxArchives&&
            catalog.SelectedRows.Cast<DataGridViewRow>().All(r=>r.Tag is Entry e&&e.Manifest!=null);
        search.Enabled=idle&&target.SelectedItem is EventLogBrowserService.Target&&(!archive||validArchive)&&
            (!live||EventLogBrowserService.Supported);
        root.Enabled=idle&&archive;browse.Enabled=idle&&archive;catalog.Enabled=idle&&archive;
        useIndex.Enabled=idle&&archive&&indexRoot!=null;
        buildIndex.Enabled=idle&&archive&&validArchive&&target.SelectedItem is EventLogBrowserService.Target&&indexRoot!=null;
        cancel.Enabled=!idle;discover.Enabled=idle&&archive&&target.Items.Count>0;
        if(idle&&live&&!EventLogBrowserService.Supported)status.Text="현재 LogDB 조회는 MySqlConnector 포함 빌드가 필요합니다.";
    }
    private void ShowCatalog()
    {
        catalog.Rows.Clear();
        if(loaded==null||target.SelectedItem is not EventLogBrowserService.Target t){UpdateButtons();return;}
        foreach(var e in loaded.Entries)
        {
            var m=e.Manifest;
            if(m!=null&&(m.GroupId!=t.GroupId||m.Database!=t.Database))continue;
            int idx=catalog.Rows.Add(m?.Kind,m?.GroupId,m?.Database,m?.RelativePath??(m!=null?$"{m.Table} {m.From:yyyy-MM-dd} ~ {m.To:yyyy-MM-dd}":""),m?.Files[0].Rows,e.Status,e.Directory);
            catalog.Rows[idx].Tag=e;
        }
        catalog.ClearSelection();UpdateButtons();
    }
    private async Task Run(Func<CancellationToken,Task> action)
    {
        if(running!=null)return;
        using var cts=new CancellationTokenSource(TimeSpan.FromMinutes(5));running=cts;
        foreach(var row in rows)row.Enabled=false;
        // Keep cancel accessible while controls are frozen.
        rows[4].Enabled=true;catalog.Enabled=false;UpdateButtons();
        try{await action(cts.Token);}
        catch(OperationCanceledException){ClearResults();status.Text="취소/시간 제한: 미완료 검색 결과는 표시하지 않습니다.";}
        catch(Exception e){ClearResults();status.Text="작업 실패: "+e.GetType().Name;}
        finally
        {
            running=null;foreach(var row in rows)row.Enabled=true;catalog.Enabled=true;UpdateButtons();if(closing)Close();
        }
    }
    private async Task Discover()
    {
        string path;
        try{if(!Path.IsPathFullyQualified(root.Text.Trim())||!Directory.Exists(root.Text.Trim()))throw new ArgumentException();path=Path.GetFullPath(root.Text.Trim());}
        catch{status.Text="존재하는 보관 폴더의 절대 경로를 지정하세요.";return;}
        loaded=null;loadedRoot=null;catalog.Rows.Clear();ClearResults();status.Text="보관본 목록 탐색 중…";
        await Run(async ct=>
        {
            var found=await Task.Run(()=>DiscoverAsync(path,ct),ct);
            ct.ThrowIfCancellationRequested();loaded=found;loadedRoot=path;ShowCatalog();
            status.Text=$"목록 {found.Entries.Length:N0}개 · 건너뜀 {found.Skipped:N0}개 · 아직 해시 미검증"+(found.Limited?" · 탐색 한도 도달":"");
        });
    }
    private static string IndexText(IndexStats? stats)=>stats==null?"":$" · 인덱스 재사용 {stats.Reused} / 제외 {stats.Pruned} / 생성 {stats.Built} / 무효 {stats.Rejected} / 저장실패 {stats.WriteFailed}";
    private async Task BuildIndex()
    {
        if(indexRoot==null||loadedRoot==null||target.SelectedItem is not EventLogBrowserService.Target t)return;
        var chosen=catalog.SelectedRows.Cast<DataGridViewRow>().OrderBy(r=>r.Index).Select(r=>(Entry)r.Tag!).ToArray();
        if(chosen.Length is <1 or >MaxArchives||chosen.Any(x=>x.Manifest==null))return;
        string path=loadedRoot,cache=indexRoot;
        var end=DateTime.UtcNow;
        var f=new Filter(t.GroupId,t.Database,end.AddDays(-1),end,null,null,null,null,null,null,null,"");
        ClearResults();status.Text="선택 보관본 인덱스 확인/생성 중…";
        await Run(async ct=>
        {
            var result=await Task.Run(()=>LogArchiveSearch.SearchAsync(path,chosen,f,ct,cache,indexOnly:true),ct);
            ct.ThrowIfCancellationRequested();
            errorText=string.Join(Environment.NewLine,result.Errors)+Environment.NewLine+IndexText(result.Index).TrimStart(' ','·')+
                Environment.NewLine+"캐시: "+cache;
            details.Text=errorText;errors.Enabled=true;
            status.Text=$"보관 검증 {result.Verified}/{chosen.Length} · 제외 {result.Failed}"+IndexText(result.Index);
        });
    }
    private static long? Id(TextBox b)=>string.IsNullOrWhiteSpace(b.Text)?null:long.TryParse(b.Text,NumberStyles.None,CultureInfo.InvariantCulture,out var v)&&v>0?v:throw new ArgumentException();
    private static Guid? G(TextBox b)=>string.IsNullOrWhiteSpace(b.Text)?null:Guid.TryParseExact(b.Text.Trim(),"D",out var v)&&v!=Guid.Empty?v:throw new ArgumentException();
    private async Task Search()
    {
        if(target.SelectedItem is not EventLogBrowserService.Target t)return;
        var requestedMode=Mode;
        Filter f;Entry[] chosen;
        try
        {
            f=new(t.GroupId,t.Database,DateTime.SpecifyKind(from.Value,DateTimeKind.Utc),DateTime.SpecifyKind(to.Value,DateTimeKind.Utc),
                ((Choice)category.SelectedItem!).Value,Id(account),Id(character),checked((int?)Id(channel)),G(eventId),G(transaction),G(correlation),keyword.Text);
            UnifiedEventLogService.Validate(t,f,requestedMode);
            chosen=requestedMode==SearchMode.Live?Array.Empty<Entry>():catalog.SelectedRows.Cast<DataGridViewRow>().OrderBy(r=>r.Index).Select(r=>(Entry)r.Tag!).ToArray();
            if(requestedMode!=SearchMode.Live&&(loadedRoot==null||chosen.Length is <1 or >MaxArchives||chosen.Any(x=>x.Manifest==null)))throw new ArgumentException();
        }
        catch{status.Text="UTC 기간(보관 366일 / DB 포함 31일), ID, GUID, Global 범위 또는 보관본 선택을 확인하세요.";return;}
        string? path=loadedRoot;string? cache=useIndex.Checked?indexRoot:null;ClearResults();status.Text="읽기 전용 조회 · 인덱스/스트리밍 검증 중…";
        await Run(async ct=>
        {
            var result=await Task.Run(()=>UnifiedEventLogService.SearchAsync(t,f,requestedMode,path,chosen,ct,indexRoot:cache),ct);ct.ThrowIfCancellationRequested();
            foreach(var r in result.Rows)
            {
                int idx=results.Rows.Add(r.Utc.ToString("yyyy-MM-dd HH:mm:ss.ffffff"),r.Category,r.Kind,r.Result,r.Account,r.Character,r.Channel,
                    r.EventId,r.Transaction,r.Correlation,r.LogId,r.CreatedUtc?.ToString("yyyy-MM-dd HH:mm:ss.ffffff"),r.Source,r.Conflict?"충돌":"");
                results.Rows[idx].Tag=r;
            }
            results.ClearSelection();
            errorText=string.Join(Environment.NewLine,result.Errors);errors.Enabled=errorText.Length>0;
            if(errorText.Length>0)details.Text=errorText;
            string db=result.LiveRequested?(result.LiveSucceeded?$"DB 확인 {result.LiveScanned}건 · 건너뜀 {result.LiveSkipped}건"+(result.Numeric?"":" · 숫자 LogId 미적용"):"DB 실패"):"DB 미조회";
            status.Text=$"{db} · 보관 검증 {result.VerifiedArchives}/{chosen.Length} · 제외 {result.FailedArchives} · 표시 {result.Rows.Length}건 · 충돌 {result.Rows.Count(r=>r.Conflict)}건"+
                (result.Limited?" · 조회 한도(전체 결과 아님)":"")+(result.Errors.Length>0?" · 오류/부분 결과":"")+IndexText(result.Index);
            if(result.Index!=null)
            {
                errorText+=(errorText.Length>0?Environment.NewLine:"")+IndexText(result.Index).TrimStart(' ','·')+
                    Environment.NewLine+"캐시: "+indexRoot;
                errors.Enabled=true;
            }
        });
    }
}
