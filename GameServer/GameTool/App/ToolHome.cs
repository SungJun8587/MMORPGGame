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
        Text = "GameTool | MMORPG Studio"; Width = 1000; Height = 650;
        MinimumSize = new Size(640,400); StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(35,40,47); ForeColor = Color.Gainsboro;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 80, Padding = new Padding(8) };
        void Add(string title, Action action) { var b = new Button { Text=title, AutoSize=true, FlatStyle=FlatStyle.Flat, ForeColor=Color.Gainsboro }; b.Click += (_,_) => action(); bar.Controls.Add(b); }
        Add("GameData 선택", () => { using var d = new FolderBrowserDialog(); if(d.ShowDialog(this)==DialogResult.OK) { data.Text=d.SelectedPath; RefreshMaps(); } });
        Add("UI 편집", () => { using var editor = new LayoutEditor(); editor.ShowDialog(this); }); Add("기능창 편집", () => { using var editor = new WindowLayoutEditor(); editor.ShowDialog(this); }); Add("경관 편집", () => { using var editor = new LandscapeEditor(data.Text); editor.ShowDialog(this); }); Add("리소스 검사", () => { using var editor = new AssetInspector(data.Text); editor.ShowDialog(this); }); Add("월드 데이터", () => { try { using var editor = new WorldDataEditor(data.Text); editor.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } }); Add("새로 고침", RefreshMaps); Add("월드 탐색",()=>Launch(true)); Add("맵 편집",()=>Launch(false));
        var path = new Panel { Dock=DockStyle.Top, Height=32, Padding=new Padding(8,3,8,3) }; path.Controls.Add(data);
        maps.BackColor=Color.FromArgb(24,29,34); maps.ForeColor=Color.Gainsboro; maps.DoubleClick+=(_,_)=>Launch(true);
        Controls.Add(maps); Controls.Add(status); Controls.Add(path); Controls.Add(bar);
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
