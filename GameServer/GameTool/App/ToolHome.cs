using System;
using System.IO;
using System.Drawing;
using System.Diagnostics;
using System.Windows.Forms;
namespace Game.Tool;
internal sealed class ToolHome : Form
{
    readonly TextBox data = new() { Dock = DockStyle.Fill };
    readonly ListBox maps = new() { Dock = DockStyle.Fill };
    readonly Label status = new() { Dock = DockStyle.Bottom, Height = 32 };
    Process? child;
    public ToolHome()
    {
        Text = "GameTool | MMORPG Studio"; Width = 1280; Height = 800;
        MinimumSize = new Size(800, 500); StartPosition = FormStartPosition.CenterScreen;
        var workspace = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(12) };
        bar.Controls.Add(new Label { Text = "MMORPG STUDIO", Width = 190, Height = 42,
            Font = new Font(Font.FontFamily, 12, FontStyle.Bold) });
        void Add(string title, Action action)
        {
            var button = new Button { Text = title, Width = 184, Height = 40, TextAlign = ContentAlignment.MiddleLeft };
            button.Click += (_, _) => action();
            bar.Controls.Add(button);
        }
        Add("GameData 선택", () => { using var d = new FolderBrowserDialog(); if(d.ShowDialog(this)==DialogResult.OK) { data.Text=d.SelectedPath; RefreshMaps(); } });
        Add("UI 편집", () => { using var editor = new LayoutEditor(); editor.ShowDialog(this); }); Add("기능창 편집", () => { using var editor = new WindowLayoutEditor(); editor.ShowDialog(this); }); Add("경관 편집", () => { using var editor = new LandscapeEditor(data.Text); editor.ShowDialog(this); }); Add("리소스 검사", () => { using var editor = new AssetInspector(data.Text); editor.ShowDialog(this); }); Add("월드 데이터", () => { try { using var editor = new WorldDataEditor(data.Text); editor.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } }); Add("새로 고침", RefreshMaps); Add("월드 탐색",()=>Launch(true)); Add("맵 편집",()=>Launch(false));
        Add("충돌 / 이동 영역 검토", () => { if(maps.SelectedItem is string file) { using var dialog = new NavigationReviewDialog(data.Text, file); dialog.ShowDialog(this); } });
        Add("맵 파이프라인 / 안전 관리", () => { try { using var dialog = new MapPipelineDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("Asset Manager", () => { try { using var dialog = new AssetManagerDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("이미지 인벤토리", () => { try { using var dialog = new ImageInventoryDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("Asset Audit Dashboard", () => { try { using var dialog = new AssetAuditDashboard(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("GPU Water 시각 검토", () => { using var dialog = new WaterAlphaReviewDialog(); dialog.ShowDialog(this); });
        Add("Zone1 돌길 편집", () => { try { using var dialog = new RoadDesignDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this, ex.Message); } });
        Add("Release 빌드 관리", () => { using var dialog = new ReleaseBuildDialog(data.Text); dialog.ShowDialog(this); });
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(16) };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.Controls.Add(new Label { Text = "World Workspace", Dock = DockStyle.Fill,
            Font = new Font(Font.FontFamily, 18, FontStyle.Bold) }, 0, 0);
        content.Controls.Add(data, 0, 1);
        content.Controls.Add(new Label { Text = "맵 목록 — 더블 클릭하여 월드 탐색", Dock = DockStyle.Fill }, 0, 2);
        maps.DoubleClick += (_, _) => Launch(true);
        content.Controls.Add(maps, 0, 3);
        workspace.Controls.Add(bar, 0, 0);
        workspace.Controls.Add(content, 1, 0);
        Controls.Add(workspace);
        Controls.Add(status);
        StudioTheme.Apply(this);
        for(DirectoryInfo? d=new DirectoryInfo(AppContext.BaseDirectory);d!=null;d=d.Parent) { var candidate=Path.Combine(d.FullName,"GameData"); if(Directory.Exists(Path.Combine(candidate,"Maps"))) { data.Text=candidate; break; } }
        RefreshMaps();
    }
    void RefreshMaps()
    {
        maps.Items.Clear();
        try { var dir=Path.Combine(data.Text,"Maps"); if(!Directory.Exists(dir)) { status.Text="GameData 폴더를 선택하세요."; return; }
            foreach(var file in Directory.GetFiles(dir,"*.map.json")) maps.Items.Add(Path.GetFullPath(file));
            if(maps.Items.Count>0) maps.SelectedIndex=0; status.Text=$"맵 {maps.Items.Count}개 | UI 편집 가능";
        } catch(Exception ex) { status.Text=ex.Message; }
    }
    void Launch(bool explore)
    {
        if(maps.SelectedItem is not string file) return;
        try {
            if(child!=null && !child.HasExited) { status.Text="기존 편집기를 먼저 닫으세요."; return; }
            child?.Dispose(); child=null;
            var exe=Environment.ProcessPath ?? throw new InvalidOperationException("Executable not found");
            var info=new ProcessStartInfo(exe) { UseShellExecute=false };
            if(Path.GetFileNameWithoutExtension(exe).Equals("dotnet",StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(ToolHome).Assembly.Location);
            if(explore) info.ArgumentList.Add("--explore"); info.ArgumentList.Add(file); info.ArgumentList.Add(Path.GetFullPath(data.Text));
            child=Process.Start(info); status.Text="편집기 실행: "+Path.GetFileName(file);
        } catch(Exception ex) { status.Text=ex.Message; }
    }
    protected override void Dispose(bool disposing) { if(disposing) child?.Dispose(); base.Dispose(disposing); }
}
