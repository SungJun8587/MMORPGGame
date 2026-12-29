using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Forms;
namespace Game.Tool;
internal sealed class PatchExportDialog : Form
{
    readonly TextBox baseline = new() { Dock=DockStyle.Fill, PlaceholderText="원본 GameTool 폴더" };
    readonly TextBox current = new() { Dock=DockStyle.Fill, PlaceholderText="현재 GameTool 폴더" };
    readonly TextBox log = new() { Dock=DockStyle.Fill, Multiline=true, ReadOnly=true, ScrollBars=ScrollBars.Both };
    readonly Button run = new() { Text="변경 파일 ZIP 생성", AutoSize=true };
    bool busy;
    string? lastOutputFolder;
    public PatchExportDialog()
    {
        Text="GameTool Patch Export"; Width=900; Height=600;
        var layout=new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=2, RowCount=4 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,110));
        for(int i=0;i<3;i++)layout.RowStyles.Add(new RowStyle(SizeType.Absolute,40));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        void Folder(TextBox box,int row) { var b=new Button { Text="폴더 선택", Dock=DockStyle.Fill }; b.Click+=(_,_)=>{using var d=new FolderBrowserDialog();if(d.ShowDialog(this)==DialogResult.OK)box.Text=d.SelectedPath;};layout.Controls.Add(box,0,row);layout.Controls.Add(b,1,row); }
        Folder(baseline,0);Folder(current,1);layout.Controls.Add(run,0,2);layout.Controls.Add(OutputFolderButton.Create(() => lastOutputFolder),1,2);layout.Controls.Add(log,0,3);layout.SetColumnSpan(log,2);Controls.Add(layout);StudioTheme.Apply(this);
        FormClosing+=(_,e)=>{if(busy)e.Cancel=true;};
        run.Click+=async (_,_)=>{using var d=new SaveFileDialog { Filter="ZIP|*.zip",FileName="GameTool_Patch.zip" };if(d.ShowDialog(this)!=DialogResult.OK)return;string a=baseline.Text,b=current.Text,o=d.FileName;busy=true;run.Enabled=false;try{var result=await Task.Run(()=>Export(a,b,o));log.Text=result.Message;if(result.OutputFile!=null)lastOutputFolder=Path.GetDirectoryName(result.OutputFile); }catch(Exception ex){log.Text=ex.Message;}finally{busy=false;run.Enabled=true;}};
    }
    static string Hash(string p){using var s=File.OpenRead(p);return Convert.ToHexString(SHA256.HashData(s));}
    static Dictionary<string,string> Scan(string root)
    {
        var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        void Walk(string dir){if((File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked directory: "+dir);
            foreach(var f in Directory.EnumerateFiles(dir)){if((File.GetAttributes(f)&FileAttributes.ReparsePoint)!=0)throw new IOException("Linked file: "+f);if(new[]{".cs",".csproj",".props",".targets"}.Contains(Path.GetExtension(f),StringComparer.OrdinalIgnoreCase))result.Add(Path.GetRelativePath(root,f),Hash(f));}
            foreach(var sub in Directory.EnumerateDirectories(dir))if(!new[]{"bin","obj",".git",".vs"}.Contains(Path.GetFileName(sub),StringComparer.OrdinalIgnoreCase))Walk(sub);}
        Walk(root);return result;
    }
    static (string Message, string? OutputFile) Export(string a,string b,string output)
    {
        if(string.IsNullOrWhiteSpace(a)||string.IsNullOrWhiteSpace(b))throw new IOException("Select both folders.");
        a=Path.GetFullPath(a);b=Path.GetFullPath(b);output=Path.GetFullPath(output);
        if(!File.Exists(Path.Combine(a,"GameTool.csproj"))||!File.Exists(Path.Combine(b,"GameTool.csproj")))throw new IOException("Select GameTool project folders.");
        var old=Scan(a);var now=Scan(b);var files=now.Keys.Where(k=>!old.TryGetValue(k,out var h)||h!=now[k]).OrderBy(k=>k).ToArray();var removed=old.Keys.Except(now.Keys,StringComparer.OrdinalIgnoreCase).ToArray();
        if(files.Length==0)return ("No changed source files. Deleted candidates: "+string.Join(", ",removed), null);
        string temp=output+"."+Guid.NewGuid().ToString("N")+".tmp";
        try { using(var zip=ZipFile.Open(temp,ZipArchiveMode.Create))foreach(var k in files){string p=Path.Combine(b,k);var entry=zip.CreateEntry("GameTool/"+k.Replace('\\','/'));using var dest=entry.Open();using var src=File.OpenRead(p);using var mem=new MemoryStream();src.CopyTo(mem);if(Convert.ToHexString(SHA256.HashData(mem.ToArray()))!=now[k])throw new IOException("Source changed: "+k);mem.Position=0;mem.CopyTo(dest);}
            using(var verify=ZipFile.OpenRead(temp)) {
                if(verify.Entries.Count!=files.Length)throw new IOException("ZIP entry count mismatch");
                foreach(var k in files){var entry=verify.GetEntry("GameTool/"+k.Replace('\\','/'))??throw new IOException("Missing ZIP entry: "+k);using var stream=entry.Open();if(Convert.ToHexString(SHA256.HashData(stream))!=now[k])throw new IOException("ZIP hash mismatch: "+k);}
            }
            File.Move(temp,output,true); }
        finally{if(File.Exists(temp))File.Delete(temp);}
        return (output+Environment.NewLine+string.Join(Environment.NewLine,files)+Environment.NewLine+"Deleted candidates (not applied): "+string.Join(", ",removed), output);
    }
}
