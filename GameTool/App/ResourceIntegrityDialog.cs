using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GameTool.App;

namespace Game.Tool;

internal sealed class ResourceIntegrityDialog : Form
{
    private readonly string root;
    private readonly string? data;
    private readonly DataGridView grid=new() { Dock=DockStyle.Fill, ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,RowHeadersVisible=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill };
    private readonly TextBox search=new() { Width=190,PlaceholderText="경로·내용 검색" };
    private readonly ComboBox filter=new() { Width=150,DropDownStyle=ComboBoxStyle.DropDownList }, scope=new() { Width=160,DropDownStyle=ComboBoxStyle.DropDownList };
    private readonly Label status=new() { Dock=DockStyle.Fill,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft };
    private readonly Button scan=ButtonOf("참조 분석"), manifest=ButtonOf("매니페스트 선택 검증"), cancel=ButtonOf("취소"), export=ButtonOf("JSON 저장");
    private ResourceIntegrityService.Finding[] rows=Array.Empty<ResourceIntegrityService.Finding>();
    private CancellationTokenSource? active;
    private static Button ButtonOf(string text)=>new(){Text=text,AutoSize=true,Height=32};
    internal ResourceIntegrityDialog(string repositoryRoot,string? gameData)
    {
        root=Path.GetFullPath(repositoryRoot); data=gameData;
        Text="게임 리소스 참조 및 무결성 통합 검사"; Size=new Size(1200,760); MinimumSize=new Size(850,540); StartPosition=FormStartPosition.CenterParent; AutoScaleMode=AutoScaleMode.Dpi;
        var layout=new TableLayoutPanel { Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=1,RowCount=5 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,42)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute,42)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute,82));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute,38));
        layout.Controls.Add(new Label { Dock=DockStyle.Fill, Text="정적 리소스 경로 및 참조 후보를 검사합니다. 미참조·누락 후보는 동적 경로/아틀라스 검토가 필요하며 삭제 판정이 아닙니다." },0,0);
        var bar=new FlowLayoutPanel { Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true };
        filter.Items.AddRange(new object[]{"전체","경로 참조","후보 참조","참조 미확인","참조 모호","누락 후보","매니페스트 일치","확인 필요","검사 오류","제외"}); filter.SelectedIndex=0;
        bar.Controls.AddRange(new Control[]{scan,filter,search,cancel,export});
        layout.Controls.Add(bar,0,1);
        var tools=new FlowLayoutPanel { Dock=DockStyle.Fill,WrapContents=true,AutoScroll=true };
        scope.Items.AddRange(new object[]{"Assets","클라이언트 GameData","서버 GameData"});scope.SelectedIndex=0;
        Button assets=ButtonOf("Asset Manager"),cleanup=ButtonOf("리소스 안전 정리"),gameDataTool=ButtonOf("GameData 검사");
        var specialized=new ComboBox{Width=170,DropDownStyle=ComboBoxStyle.DropDownList};
        specialized.Items.AddRange(new object[]{"리소스 검사","이미지 인벤토리","Asset Audit Dashboard"});specialized.SelectedIndex=0;
        var openSpecialized=ButtonOf("상세 도구 열기");
        tools.Controls.AddRange(new Control[]{scope,manifest,assets,cleanup,gameDataTool,specialized,openSpecialized}); layout.Controls.Add(tools,0,2);
        grid.Columns.Add("state","상태");grid.Columns.Add("path","경로");grid.Columns.Add("detail","내용");
        grid.Columns[0].FillWeight=16;grid.Columns[1].FillWeight=42;grid.Columns[2].FillWeight=70;
        layout.Controls.Add(grid,0,3);layout.Controls.Add(status,0,4);Controls.Add(layout);ToolTheme.Apply(this);
        filter.SelectedIndexChanged+=(_,_)=>Populate();search.TextChanged+=(_,_)=>Populate();
        scan.Click+=async(_,_)=>await RunAsync(async token=>
        {
            var report=await Task.Run(()=>ResourceIntegrityService.Scan(root,data,token),token);
            rows=report.Findings; Populate();
            status.Text=$"리소스 {report.Resources:N0} / 문서 {report.Documents:N0} / 제외·오류 {report.Skipped:N0} / 결과 {rows.Length:N0}"+(report.Limited?" | 제한 도달: 결과 불완전":" | 정적 검사만 수행")+" | 화면 최대 10,000행";
        });
        manifest.Click+=async(_,_)=>{
            bool isAssets=scope.SelectedIndex==0;string kind=scope.SelectedIndex==2?"server":"client";
            using var picker=new FolderBrowserDialog{Description="매니페스트가 있는 실제 Assets 또는 GameData 폴더 선택",ShowNewFolderButton=false};
            if(picker.ShowDialog(this)!=DialogResult.OK)return;
            string folder=picker.SelectedPath;
            await RunAsync(async token=>{var finding=await ResourceIntegrityService.VerifyManifestAsync(root,folder,isAssets,kind,token);rows=new[]{finding};Populate();status.Text="매니페스트 읽기 전용 검사 완료: "+finding.State;});
        };
        cancel.Click+=(_,_)=>active?.Cancel();
        export.Click+=(_,_)=>Export();
        void Open(Func<string,Form> factory)
        {
            if(active!=null)return;
            if(string.IsNullOrWhiteSpace(data)||!Directory.Exists(data)){MessageBox.Show(this,"GameData 경로를 선택하세요.");return;}
            try{using var d=factory(data);d.ShowDialog(this);}catch(Exception ex){MessageBox.Show(this,ex.Message);}
        }
        assets.Click+=(_,_)=>Open(p=>new AssetManagerDialog(p));cleanup.Click+=(_,_)=>Open(p=>new ResourceCleanupDialog(p));gameDataTool.Click+=(_,_)=>Open(p=>new GameDataSafetyDialog(p));
        openSpecialized.Click+=(_,_)=>Open(p=>specialized.SelectedIndex switch
        {
            0=>new AssetInspector(p),
            1=>new ImageInventoryDialog(p),
            _=>new AssetAuditDashboard(p)
        });
        FormClosing+=(_,e)=>{if(active!=null){e.Cancel=true;active.Cancel();status.Text="취소 완료 후 닫아 주세요.";}};
        status.Text="분석 전 | "+root;UpdateButtons();
    }
    private void UpdateButtons(){bool idle=active==null;scan.Enabled=manifest.Enabled=scope.Enabled=idle;cancel.Enabled=!idle;export.Enabled=idle&&rows.Length>0;}
    private async Task RunAsync(Func<CancellationToken,Task> task)
    {
        if(active!=null)return;active=new();rows=Array.Empty<ResourceIntegrityService.Finding>();Populate();UpdateButtons();status.Text="검사 중…";
        try{await task(active.Token);}catch(OperationCanceledException){status.Text="취소됨";}catch(Exception ex){status.Text="검사 실패: "+IncidentAnalysisService.Redact(ex.Message);}finally{active.Dispose();active=null;UpdateButtons();}
    }
    private void Populate()
    {
        grid.Rows.Clear();string q=search.Text.Trim();
        var visible=rows.Where(r=>(filter.SelectedIndex<=0||r.State==filter.Text)&&(q.Length==0||r.Path.Contains(q,StringComparison.OrdinalIgnoreCase)||r.Detail.Contains(q,StringComparison.OrdinalIgnoreCase))).Take(10000);
        foreach(var r in visible)grid.Rows.Add(r.State,r.Path,r.Detail);
    }
    private void Export()
    {
        using var picker=new SaveFileDialog{Filter="JSON (*.json)|*.json",FileName="ResourceIntegrity.json"};
        if(picker.ShowDialog(this)!=DialogResult.OK)return;
        try{File.WriteAllText(picker.FileName,JsonSerializer.Serialize(new{Scope=root,DeletionApproved=false,StaticOnly=true,Rows=rows},new JsonSerializerOptions{WriteIndented=true}));}
        catch(Exception ex){MessageBox.Show(this,ex.Message);}
    }
}
