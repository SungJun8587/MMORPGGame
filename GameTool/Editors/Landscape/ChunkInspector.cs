using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using Game.MapCore;
namespace Game.Tool;
internal sealed class ChunkInspector : Form
{
    readonly ComboBox layers = new() { Dock=DockStyle.Top, DropDownStyle=ComboBoxStyle.DropDownList };
    readonly ListBox chunks = new() { Dock=DockStyle.Left, Width=310 };
    readonly PictureBox preview = new() { Dock=DockStyle.Fill, SizeMode=PictureBoxSizeMode.Zoom, BackColor=Color.FromArgb(30,34,40) };
    readonly Label status = new() { Dock=DockStyle.Bottom, Height=55 };
    readonly Button replace = new() { Text="선택 청크 PNG 교체 (백업)", Dock=DockStyle.Bottom, Height=36, Enabled=false };
    readonly System.Collections.Generic.List<string> dirs = new();
    readonly Button copy = new() { Text="청크 복사", Dock=DockStyle.Bottom, Height=32, Enabled=false };
    readonly Button paste = new() { Text="복사한 PNG 붙여넣기 (백업)", Dock=DockStyle.Bottom, Height=32, Enabled=false };
    byte[]? clipboard;
    LandscapeRegion? region;
    string directory = "";
    public ChunkInspector(string data)
    {
        Text="경관 청크 검사 / 교체 — Zone1"; Width=1050; Height=750; StartPosition=FormStartPosition.CenterParent;
        Controls.Add(preview); Controls.Add(chunks); Controls.Add(status); Controls.Add(replace); Controls.Add(paste); Controls.Add(copy); Controls.Add(layers);
        layers.SelectedIndexChanged+=(_,_)=>Guard(LoadLayer);
        chunks.SelectedIndexChanged+=(_,_)=>Guard(ShowChunk);
        replace.Click+=(_,_)=>Guard(ReplaceChunk);
        copy.Click+=(_,_)=>Guard(CopyChunk);
        paste.Click+=(_,_)=>Guard(PasteChunk);
        string root=Path.Combine(MapAssetPaths.Resolve(data),"Zone1","Ground");
        foreach(var layer in LandscapeCatalog.Load(root).Layers)
        {
            string dir=LandscapeCatalog.DirectoryFor(root,layer); dirs.Add(dir); layers.Items.Add(Path.GetRelativePath(root,dir));
        }
        if(layers.Items.Count>0) layers.SelectedIndex=0; else status.Text="경관 레이어가 없습니다.";
    }
    void Guard(Action action) { try { action(); } catch(Exception ex) { MessageBox.Show(this,ex.Message,"청크 오류"); } }
    void ClearPreview() { var old=preview.Image; preview.Image=null; old?.Dispose(); replace.Enabled=copy.Enabled=paste.Enabled=false; }
    void LoadLayer()
    {
        ClearPreview(); region=null; chunks.Items.Clear(); if(layers.SelectedIndex<0)return;
        directory=dirs[layers.SelectedIndex]; region=LandscapeRegion.Load(directory);
        for(int i=0;i<region.Count;i++) { var b=region.Bounds(i); chunks.Items.Add($"#{i} ({b.X}, {b.Y}) {b.Width}×{b.Height} {(File.Exists(region.ChunkPath(directory,i))?"":"[누락]")}"); }
        status.Text=$"{region.Count} chunks | {directory}"; if(chunks.Items.Count>0)chunks.SelectedIndex=0;
    }
    void ShowChunk()
    {
        ClearPreview(); int i=chunks.SelectedIndex; if(region==null||i<0)return;
        string path=region.ChunkPath(directory,i); var b=region.Bounds(i);
        status.Text=$"#{i} | 월드 ({b.X}, {b.Y}) | 예상 {b.Width*region.PixelsPerUnit}×{b.Height*region.PixelsPerUnit}px | {Path.GetFileName(path)}";
        replace.Enabled=true; paste.Enabled=clipboard!=null;
        if(!File.Exists(path)){status.Text+=" | 누락";return;}
        using var img=Image.FromFile(path); status.Text+=$" | 실제 {img.Width}×{img.Height}";
        if(!region.ValidSize(i,img.Width,img.Height))status.Text+=" [크기 오류]"; else copy.Enabled=true;
        float scale=Math.Min(1f,1024f/Math.Max(img.Width,img.Height)); preview.Image=new Bitmap(img,new Size(Math.Max(1,(int)(img.Width*scale)),Math.Max(1,(int)(img.Height*scale))));
    }
    void CopyChunk()
    {
        int i=chunks.SelectedIndex; if(region==null||i<0)return;
        byte[] bytes=File.ReadAllBytes(region.ChunkPath(directory,i));
        using var stream=new MemoryStream(bytes); using var img=Image.FromStream(stream);
        if(!region.ValidSize(i,img.Width,img.Height))throw new InvalidDataException("청크 크기 오류");
        clipboard=bytes; paste.Enabled=true; status.Text+=" | 복사 완료";
    }
    void PasteChunk()
    {
        int i=chunks.SelectedIndex; if(region==null||i<0||clipboard==null)return;
        using var stream=new MemoryStream(clipboard); using var img=Image.FromStream(stream);
        CommitChunk(i,img);
    }
    void ReplaceChunk()
    {
        int i=chunks.SelectedIndex; if(region==null||i<0)return;
        using var dialog=new OpenFileDialog{Filter="PNG|*.png",CheckFileExists=true}; if(dialog.ShowDialog(this)!=DialogResult.OK)return;
        using var stream=new MemoryStream(File.ReadAllBytes(dialog.FileName)); using var img=Image.FromStream(stream); CommitChunk(i,img);
    }
    void CommitChunk(int i, Image img)
    {
        if(region==null)return;
        string path=region.ChunkPath(directory,i); string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            if(!region.ValidSize(i,img.Width,img.Height))throw new InvalidDataException("청크 규격과 이미지 크기가 일치하지 않습니다."); img.Save(temp,ImageFormat.Png);
            if(MessageBox.Show(this,"선택 청크를 교체할까요? 기존 파일은 백업됩니다. 실행 중인 맵 편집기는 다시 열어 주세요.","청크 교체",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            if(File.Exists(path)) File.Replace(temp,path,path+"."+Guid.NewGuid().ToString("N")+".bak"); else File.Move(temp,path);
            LoadLayer(); chunks.SelectedIndex=i;
        } finally { if(File.Exists(temp))File.Delete(temp); }
    }
    protected override void Dispose(bool disposing) { if(disposing)ClearPreview(); base.Dispose(disposing); }
}
