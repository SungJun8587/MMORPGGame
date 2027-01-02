using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Core.EventLog;
using static Game.Tool.EventLogStorageManager;

namespace Game.Tool;

internal sealed class EventLogStorageDialog : Form
{
    private readonly string config;
    private readonly string? cacheRoot=LogArchiveSearch.DefaultIndexRoot();
    private readonly EventLogBrowserService.Target[] targets;
    private readonly TabControl tabs=new(){Dock=DockStyle.Fill};
    private readonly ComboBox group=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=280};
    private readonly TextBox audit=new(){Width=475},archive=new(){Width=475},quarantine=new(){Width=475};
    private readonly TextBox policy=new(){Dock=DockStyle.Fill,Multiline=true,ScrollBars=ScrollBars.Both,WordWrap=false,Font=new Font("Consolas",10)};
    private readonly DataGridView usage=Grid(false),volumes=Grid(false),archives=Grid(false),rules=Grid(false),caches=Grid(true);
    private readonly NumericUpDown days=new(){Minimum=1,Maximum=3650,Value=90,Width=75};
    private readonly Label status=new(){Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true};
    private readonly Button cancel=new(){Text="취소",AutoSize=true,Enabled=false},apply=new(){Text="선택 캐시 정리",AutoSize=true,Enabled=false};
    private readonly Button save=new(){Text="백업 후 정책 저장",AutoSize=true,Enabled=false};
    private PolicySnapshot? snapshot;
    private CleanupPreview? cleanup;
    private CancellationTokenSource? running;
    private bool closing;
    private EventLogBrowserService.Target? Selected=>group.SelectedItem as EventLogBrowserService.Target;
    internal EventLogStorageDialog(string configDirectory,string auditRoot)
    {
        config=Path.GetFullPath(configDirectory);
        Text="EL14 이벤트 로그 저장 공간 · 보존 정책";Size=new Size(1380,900);MinimumSize=new Size(980,680);StartPosition=FormStartPosition.CenterParent;
        try{targets=EventLogBrowserService.LoadTargetsFromConfig(config);}
        catch(Exception e){targets=Array.Empty<EventLogBrowserService.Target>();status.Text="그룹 설정 읽기 실패: "+e.GetType().Name;}
        audit.Text=auditRoot;group.Items.AddRange(targets.Cast<object>().ToArray());
        if(group.Items.Count>0)group.SelectedIndex=0;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,Padding=new Padding(8)};
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,42));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,32));
        var top=Flow();Pair(top,"DB / 캐시 대상",group);top.Controls.Add(cancel);top.Controls.Add(new Label{Text="저장 공간은 전체 그룹 · DB/캐시는 선택 그룹",AutoSize=true,Margin=new Padding(10,8,0,0)});
        layout.Controls.Add(top,0,0);layout.Controls.Add(tabs,0,1);layout.Controls.Add(status,0,2);Controls.Add(layout);
        var storage=new TabPage("저장 공간 · 아카이브");var retention=new TabPage("보존 정책");var cleanupTab=new TabPage("인덱스 캐시 정리");
        tabs.TabPages.AddRange(new[]{storage,retention,cleanupTab});
        var storageLayout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=7};
        for(int i=0;i<4;i++)storageLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,37));
        storageLayout.RowStyles.Add(new RowStyle(SizeType.Percent,44));storageLayout.RowStyles.Add(new RowStyle(SizeType.Percent,20));storageLayout.RowStyles.Add(new RowStyle(SizeType.Percent,36));
        var r0=Flow();PathField(r0,"원본 JSONL",audit);var r1=Flow();PathField(r1,"아카이브 루트",archive);var r2=Flow();PathField(r2,"격리 루트",quarantine);
        var r3=Flow();AddButton(r3,"저장소 사용량 조회",Scan);AddButton(r3,"선택 LogDB 용량 조회",ReadDb);AddButton(r3,"선택 보관본 검증",VerifyArchive);
        storageLayout.Controls.Add(r0,0,0);storageLayout.Controls.Add(r1,0,1);storageLayout.Controls.Add(r2,0,2);storageLayout.Controls.Add(r3,0,3);
        Columns(usage,("저장소",120),("그룹",85),("분류/테이블",240),("파일/추정 행",105),("MiB",110),("상태",255));
        Columns(volumes,("볼륨",150),("전체 GiB",140),("여유 GiB",140),("여유율",95),("경고",280));
        Columns(archives,("그룹",85),("DB",145),("형식",100),("기간/파일",255),("행 수",105),("상태",180),("폴더",300));
        storageLayout.Controls.Add(usage,0,4);storageLayout.Controls.Add(volumes,0,5);storageLayout.Controls.Add(archives,0,6);storage.Controls.Add(storageLayout);
        var pLayout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4};pLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,36));pLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,32));pLayout.RowStyles.Add(new RowStyle(SizeType.Percent,58));pLayout.RowStyles.Add(new RowStyle(SizeType.Percent,42));
        var pActions=Flow();AddButton(pActions,"현재 정책 불러오기",LoadPolicy);AddButton(pActions,"검증/Pretty Print",Preview);pActions.Controls.Add(save);
        pLayout.Controls.Add(pActions,0,0);pLayout.Controls.Add(new Label{Text="LogRetention.json · UTC 기준, 저장만 수행합니다. 실제 보관/격리/DB 변경은 별도 명령입니다.",Dock=DockStyle.Fill},0,1);
        pLayout.Controls.Add(policy,0,2);Columns(rules,("그룹",85),("골드 일",90),("기타 월",90),("파일 일",90),("골드 UTC 경계",135),("기타 UTC 경계",135),("파일 UTC 경계",135),("상태",270));pLayout.Controls.Add(rules,0,3);retention.Controls.Add(pLayout);
        var cLayout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3};cLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,40));cLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,40));cLayout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        var cActions=Flow();Pair(cActions,"수정 후 경과 일수",days);AddButton(cActions,"정리 대상 미리보기",PreviewCache);cActions.Controls.Add(apply);
        cLayout.Controls.Add(cActions,0,0);cLayout.Controls.Add(new Label{Text="재생성 가능한 로컬 .idx만 정리합니다. 원본/격리/아카이브/DB는 삭제하지 않습니다. 캐시: "+(cacheRoot??"사용 불가"),Dock=DockStyle.Fill,AutoEllipsis=true},0,1);
        Columns(caches,("캐시 파일",440),("크기 KiB",105),("수정 UTC",180),("경로",420));cLayout.Controls.Add(caches,0,2);cleanupTab.Controls.Add(cLayout);
        save.Click+=async (_,_)=>await SavePolicyAsync();apply.Click+=async (_,_)=>await Cleanup();
        cancel.Click+=(_,_)=>running?.Cancel();group.SelectedIndexChanged+=(_,_)=>{InvalidateCache();RemoveDbRows();};
        days.ValueChanged+=(_,_)=>InvalidateCache();caches.SelectionChanged+=(_,_)=>UpdateButtons();
        policy.TextChanged+=(_,_)=>{rules.Rows.Clear();save.Enabled=snapshot!=null&&running==null&&targets.Length>0;};
        foreach(var input in new[]{audit,archive,quarantine})input.TextChanged+=(_,_)=>{usage.Rows.Clear();volumes.Rows.Clear();archives.Rows.Clear();};
        FormClosing+=(_,e)=>{if(running!=null){closing=true;e.Cancel=true;running.Cancel();}};
        StudioTheme.Apply(this);UpdateButtons();
    }
    private static FlowLayoutPanel Flow()=>new(){Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true,Margin=new Padding(0)};
    private static DataGridView Grid(bool multi)=>new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,RowHeadersVisible=false,MultiSelect=multi,SelectionMode=DataGridViewSelectionMode.FullRowSelect};
    private static void Columns(DataGridView grid,params(string,int)[] columns)
    {foreach(var (name,width) in columns)grid.Columns.Add(new DataGridViewTextBoxColumn{HeaderText=name,Width=width,SortMode=DataGridViewColumnSortMode.NotSortable});}
    private static void Pair(FlowLayoutPanel row,string label,Control field){row.Controls.Add(new Label{Text=label,AutoSize=true,Margin=new Padding(4,8,5,0)});row.Controls.Add(field);}
    private void PathField(FlowLayoutPanel row,string label,TextBox box)
    {
        Pair(row,label,box);var b=new Button{Text="선택",AutoSize=true};row.Controls.Add(b);
        b.Click+=(_,_)=>{using var dlg=new FolderBrowserDialog{Description=label};if(Directory.Exists(box.Text))dlg.SelectedPath=box.Text;if(dlg.ShowDialog(this)==DialogResult.OK)box.Text=dlg.SelectedPath;};
    }
    private void AddButton(FlowLayoutPanel row,string text,Func<Task> task){var b=new Button{Text=text,AutoSize=true};row.Controls.Add(b);b.Click+=async (_,_)=>await task();}
    private void UpdateButtons(){bool idle=running==null;save.Enabled=idle&&snapshot!=null&&targets.Length>0;apply.Enabled=idle&&cleanup!=null&&caches.SelectedRows.Count>0&&Selected!=null;cancel.Enabled=!idle;}
    private void InvalidateCache(){cleanup=null;caches.Rows.Clear();UpdateButtons();}
    private void RemoveDbRows(){for(int i=usage.Rows.Count-1;i>=0;i--)if(Equals(usage.Rows[i].Cells[0].Value,"LogDB"))usage.Rows.RemoveAt(i);}
    private async Task Run(Func<CancellationToken,Task> work)
    {
        if(running!=null)return;
        using var cts=new CancellationTokenSource(TimeSpan.FromMinutes(5));running=cts;tabs.Enabled=false;group.Enabled=false;UpdateButtons();
        try{await work(cts.Token);}
        catch(OperationCanceledException){status.Text="취소/시간 제한 · 완료된 작업은 유지됩니다.";}
        catch(Exception e){status.Text="실패: "+e.GetType().Name;MessageBox.Show(this,e is IOException or InvalidDataException or ArgumentException?e.Message:"대상·권한·설정을 확인하세요.",Text,MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        finally{running=null;tabs.Enabled=true;group.Enabled=true;UpdateButtons();if(closing)Close();}
    }
    private static string MiB(long b)=>(b/1048576d).ToString("N2",CultureInfo.CurrentCulture);
    private void AddUsage(Usage u)=>usage.Rows.Add(u.Location,u.Group,u.Category,u.Files.ToString("N0"),MiB(u.Bytes),u.Note);
    private async Task Scan()
    {
        if(new[]{audit.Text,archive.Text,quarantine.Text}.Any(p=>!string.IsNullOrWhiteSpace(p)&&!Path.IsPathFullyQualified(p.Trim())))
        {status.Text="저장소 절대 경로를 지정하세요.";return;}
        var input=new[]{new Location("원본 JSONL",audit.Text.Trim()),new Location("아카이브",archive.Text.Trim()),new Location("격리 JSONL",quarantine.Text.Trim()),new Location("인덱스 캐시",cacheRoot!=null&&Directory.Exists(cacheRoot)?cacheRoot:"")};
        usage.Rows.Clear();volumes.Rows.Clear();archives.Rows.Clear();
        await Run(async ct=>
        {
            status.Text="저장소 조사 중…";var data=await Task.Run(()=>ScanAsync(input,targets,ct),ct);ct.ThrowIfCancellationRequested();
            foreach(var x in data.Usage)AddUsage(x);
            foreach(var v in data.Volumes)volumes.Rows.Add(v.Root,(v.Total/1073741824d).ToString("N2"),(v.Available/1073741824d).ToString("N2"),v.Total>0?(v.Available/(double)v.Total).ToString("P1"):"—",v.Warning);
            foreach(var a in data.Archives)
            {
                var m=a.Entry.Manifest!;int r=archives.Rows.Add(m.GroupId,m.Database,m.Kind,m.RelativePath??$"{m.Table} {m.From:yyyy-MM-dd} ~ {m.To:yyyy-MM-dd}",m.Files[0].Rows,a.State,a.Entry.Directory);
                archives.Rows[r].Tag=a;
            }
            status.Text=$"파일 {data.Usage.Sum(x=>x.Files):N0}개 · {MiB(data.Usage.Sum(x=>x.Bytes))} MiB · 제외 {data.Skipped} · "+(data.Limited?"한도 도달 · 부분 결과":"조사 완료")+(data.Errors.Length>0?" · 경로 오류 "+data.Errors.Length:"");
            if(data.Errors.Length>0)MessageBox.Show(this,string.Join(Environment.NewLine,data.Errors),Text,MessageBoxButtons.OK,MessageBoxIcon.Information);
        });
    }
    private async Task ReadDb()
    {
        if(Selected is not { } t){status.Text="LogDB 그룹을 선택하세요.";return;}
        RemoveDbRows();await Run(async ct=>{status.Text="LogDB 읽기 전용 메타데이터 조회 중…";var data=await ReadDbUsageAsync(t,ct);ct.ThrowIfCancellationRequested();foreach(var u in data)AddUsage(u);status.Text=$"{t} · 추정 {MiB(data.Sum(x=>x.Bytes))} MiB (데이터+인덱스)";});
    }
    private async Task VerifyArchive()
    {
        if(archives.SelectedRows.Count!=1||archives.SelectedRows[0].Tag is not ArchiveInfo a||a.Entry.Manifest is not { } m||
            !targets.Any(t=>t.GroupId==m.GroupId&&t.Database==m.Database)){status.Text="등록된 그룹의 보관본을 선택하세요.";return;}
        var row=archives.SelectedRows[0];var end=DateTime.UtcNow;var f=new LogArchiveSearch.Filter(m.GroupId,m.Database,end.AddDays(-1),end,null,null,null,null,null,null,null,"");
        await Run(async ct=>
        {
            status.Text="전체 압축/해제 SHA256 검증 중…";
            var result=await Task.Run(()=>LogArchiveSearch.SearchAsync(a.Root,new[]{a.Entry},f,ct),ct);ct.ThrowIfCancellationRequested();
            row.Cells[5].Value=result.Verified==1?"무결성 확인":"검증 실패";status.Text=result.Verified==1?"원본 변경 없음 · 검증 완료":string.Join(" / ",result.Errors);
        });
    }
    private async Task LoadPolicy()
    {
        if(snapshot!=null&&policy.Text!=snapshot.Text&&MessageBox.Show(this,"편집 중인 내용을 버리고 다시 불러올까요?",Text,MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
        await Run(async ct=>{var p=await Task.Run(()=>ReadPolicy(config),ct);ct.ThrowIfCancellationRequested();snapshot=p;policy.Text=p.Text;ShowPolicy();status.Text="정책 로드 완료";});
    }
    private void ShowPolicy()
    {
        var p=PreviewPolicy(policy.Text,targets,DateOnly.FromDateTime(DateTime.UtcNow));policy.Text=p.Json;rules.Rows.Clear();
        foreach(var r in p.Rows)rules.Rows.Add(r.Group,r.GoldDays,r.OtherMonths,r.FileDays,r.GoldBefore,r.OtherBefore,r.FileBefore,r.Status);
        status.Text=$"정책 검증 · Enabled={p.Policy.Enabled} · AllowFileQuarantine={p.Policy.AllowFileQuarantine}";
    }
    private Task Preview()=>Run(ct=>{ShowPolicy();return Task.CompletedTask;});
    private async Task SavePolicyAsync()
    {
        if(snapshot==null||targets.Length==0)return;
        try{ShowPolicy();}catch(Exception e){status.Text="정책 오류: "+e.GetType().Name;return;}
        var p=PreviewPolicy(policy.Text,targets,DateOnly.FromDateTime(DateTime.UtcNow));
        if(MessageBox.Show(this,$"LogRetention.json을 백업 후 저장하시겠습니까?\nEnabled={p.Policy.Enabled}\nAllowFileQuarantine={p.Policy.AllowFileQuarantine}\n실제 삭제/격리는 실행하지 않습니다.",Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes)return;
        var original=snapshot;string json=policy.Text;
        await Run(async ct=>{string backup=await Task.Run(()=>SavePolicy(original,json,targets,ct),ct);snapshot=ReadPolicy(config);policy.Text=snapshot.Text;ShowPolicy();status.Text="저장 및 백업 확인: "+Path.GetFileName(backup);});
    }
    private async Task PreviewCache()
    {
        if(cacheRoot==null||Selected is not { } t){status.Text="대상 캐시 그룹을 선택하세요.";return;}
        InvalidateCache();int age=(int)days.Value;
        await Run(async ct=>
        {
            var p=await Task.Run(()=>PreviewCleanup(cacheRoot,t,age,ct),ct);ct.ThrowIfCancellationRequested();cleanup=p;
            foreach(var c in p.Candidates){int r=caches.Rows.Add(Path.GetFileName(c.Path),c.Bytes/1024d,c.ModifiedUtc.ToString("yyyy-MM-dd HH:mm:ss"),c.Path);caches.Rows[r].Tag=c;}
            caches.ClearSelection();status.Text=$"후보 {p.Candidates.Length}개 · {MiB(p.Candidates.Sum(c=>c.Bytes))} MiB · 제외 {p.Skipped}"+(p.Limited?" · 한도 도달":"");
        });
    }
    private async Task Cleanup()
    {
        if(cleanup==null||cacheRoot==null||Selected is not { } t)return;
        var chosen=caches.SelectedRows.Cast<DataGridViewRow>().Select(r=>r.Tag).OfType<CacheCandidate>().ToArray();if(chosen.Length==0)return;
        if(MessageBox.Show(this,$"선택된 검색 인덱스 {chosen.Length}개 ({MiB(chosen.Sum(c=>c.Bytes))} MiB)를 삭제할까요? 원본 로그는 변경하지 않습니다.",Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes)return;
        var plan=cleanup;await Run(async ct=>
        {
            var result=await Task.Run(()=>ApplyCleanup(cacheRoot,t,plan,chosen,ct),ct);InvalidateCache();
            status.Text=$"정리 {result.Removed}개 · {MiB(result.Bytes)} MiB · 오류 {result.Errors.Length}"+(result.Cancelled?" · 취소(완료분 유지)":"");
            if(result.Errors.Length>0)MessageBox.Show(this,string.Join(Environment.NewLine,result.Errors),Text,MessageBoxButtons.OK,MessageBoxIcon.Warning);
        });
    }
}
