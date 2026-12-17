using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
using System.Text.Json.Nodes;
using Game.MapCore;

namespace Game.Tool;
internal sealed class LayerManagerDialog : Form
{
    readonly string root;
    readonly string path;
    readonly string? original;
    readonly JsonObject document;
    readonly JsonArray entries;
    readonly DataGridView grid = new() { Dock=DockStyle.Fill, AllowUserToAddRows=false, AllowUserToDeleteRows=false, MultiSelect=false, SelectionMode=DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill };
    public LayerManagerDialog(string root)
    {
        this.root=root; path=Path.Combine(root,"Layers.json");
        original=File.Exists(path)?File.ReadAllText(path):null;
        document=JsonNode.Parse(original ?? "{\"Version\":1,\"Layers\":[{\"Folder\":\"\",\"Kind\":\"Ground\"}]}") as JsonObject ?? throw new InvalidDataException("Invalid catalog");
        entries=document["Layers"] as JsonArray ?? throw new InvalidDataException("Missing Layers");
        Text="경관 레이어 관리 — 아래쪽 행이 나중에 합성됩니다"; Width=960; Height=620; StartPosition=FormStartPosition.CenterParent;
        grid.Columns.Add("folder","폴더 (빈 값 = Ground)");
        Combo("Kind",new[]{"Ground","Water","Decoration"});
        Combo("Role",new[]{"Legacy","Terrain","Road","Water","Scenery","Mixed"});
        grid.Columns.Add("group","그룹");
        var bar=new FlowLayoutPanel{Dock=DockStyle.Top,Height=45};
        void Add(string text,Action action){var b=new Button{Text=text,AutoSize=true};b.Click+=(_,_)=>{try{grid.EndEdit();action();}catch(Exception ex){MessageBox.Show(this,ex.Message,"레이어 관리");}};bar.Controls.Add(b);}
        Add("폴더 추가",AddFolder); Add("등록 해제",()=>{if(grid.CurrentRow is {} r)grid.Rows.Remove(r);});
        Add("위로",()=>MoveLayer(-1)); Add("아래로",()=>MoveLayer(1)); Add("검증 및 저장",Save);
        foreach(var node in entries){if(node is not JsonObject obj)throw new InvalidDataException("Invalid layer"); Row(obj);}
        Controls.Add(grid);Controls.Add(bar);
    }
    void Combo(string name,string[] values){var c=new DataGridViewComboBoxColumn{Name=name,HeaderText=name};c.Items.AddRange(values);grid.Columns.Add(c);}
    void Row(JsonObject obj){int i=grid.Rows.Add(obj["Folder"]?.GetValue<string>()??"",obj["Kind"]?.GetValue<string>()??"Ground",obj["Role"]?.GetValue<string>()??"Legacy",obj["Group"]?.GetValue<string>()??"General");grid.Rows[i].Tag=obj;}
    void AddFolder(){using var d=new FolderBrowserDialog{SelectedPath=root};if(d.ShowDialog(this)!=DialogResult.OK)return;string folder=Path.GetRelativePath(root,d.SelectedPath);if(folder==".")folder="";if(folder.Contains('\\')||folder.Contains('/')||folder=="..")throw new InvalidDataException("Ground 직속 폴더만 선택하세요.");Row(new JsonObject{["Folder"]=folder});}
    void MoveLayer(int delta){if(grid.CurrentRow is not {} row)return;int i=row.Index,j=i+delta;if(j<0||j>=grid.Rows.Count)return;grid.Rows.RemoveAt(i);grid.Rows.Insert(j,row);grid.CurrentCell=row.Cells[0];}
    void Save(){
        var next=new JsonArray();foreach(DataGridViewRow row in grid.Rows){var obj=(JsonObject)((JsonObject)row.Tag!).DeepClone();string[] keys={"Folder","Kind","Role","Group"};for(int i=0;i<keys.Length;i++)obj[keys[i]]=Convert.ToString(row.Cells[i].Value)?.Trim()??"";next.Add(obj);}
        var output=(JsonObject)document.DeepClone();output["Layers"]=next;
        string stage=Path.Combine(root,".validate-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(stage);
        try{string staged=Path.Combine(stage,"Layers.json");File.WriteAllText(staged,output.ToJsonString(new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
            var catalog=LandscapeCatalog.Load(stage);foreach(var layer in catalog.Layers){string dir=LandscapeCatalog.DirectoryFor(root,layer);if(!File.Exists(Path.Combine(dir,"Landscape.json")))throw new InvalidDataException("Missing manifest: "+dir);var r=LandscapeRegion.Load(dir);for(int k=0;k<r.Count;k++){if(r.IsEmptyChunk(k))continue;using var img=Image.FromFile(r.ChunkPath(dir,k));if(!r.ValidSize(k,img.Width,img.Height))throw new InvalidDataException("Invalid chunk: "+r.ChunkPath(dir,k));}}
            if(MessageBox.Show(this,"레이어 순서 및 등록 정보를 저장할까요? PNG는 삭제하지 않습니다.","확인",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
            if((File.Exists(path)?File.ReadAllText(path):null)!=original)throw new IOException("다른 작업에서 Layers.json을 변경했습니다. 다시 여세요.");
            if(File.Exists(path))File.Copy(path,path+"."+Guid.NewGuid().ToString("N")+".bak");File.Move(staged,path,true);DialogResult=DialogResult.OK;Close();
        }finally{Directory.Delete(stage,true);}
    }
}
