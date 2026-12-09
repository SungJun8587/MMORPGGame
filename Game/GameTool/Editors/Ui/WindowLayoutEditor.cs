using System;
using System.IO;
using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using System.Linq;
namespace Game.Tool;
internal sealed class WindowLayoutEditor : Form
{
    readonly DataGridView table = new(){Dock=DockStyle.Fill,AllowUserToAddRows=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill};
    readonly Label status = new(){Dock=DockStyle.Bottom,Height=40};
    readonly string[] ids={"hero","inventory","enhance","skillbook","pet","quest","attendance","growth","shop","mail","power","settings2"};
    JsonObject root=new(); string? path; bool dirty, loading;
    public WindowLayoutEditor(){Text="GameTool | 기능창 레이아웃";Width=1050;Height=650;
        var bar=new FlowLayoutPanel{Dock=DockStyle.Top,Height=45};
        void Add(string title,Action action){var b=new Button{Text=title,AutoSize=true};b.Click+=(_,_)=>{try{action();}catch(Exception ex){MessageBox.Show(this,ex.Message);}};bar.Controls.Add(b);}
        Add("설정 열기",Open);Add("기본 레이아웃 내보내기",ExportDefaults);Add("저장",Save);Add("위로",()=>MoveSelectedRow(-1));Add("아래로",()=>MoveSelectedRow(1));
        table.Columns.Add(new DataGridViewTextBoxColumn{Name="Id",HeaderText="창 ID",ReadOnly=true});
        foreach(var k in new[]{"X","Y","Order"})table.Columns.Add(new DataGridViewTextBoxColumn{Name=k,HeaderText=k});
        foreach(var k in new[]{"Pinned","Locked"})table.Columns.Add(new DataGridViewCheckBoxColumn{Name=k,HeaderText=k});
        table.CurrentCellDirtyStateChanged+=(_,_)=>{if(table.IsCurrentCellDirty)table.CommitEdit(DataGridViewDataErrorContexts.Commit);};
        table.CellValueChanged+=(_,_)=>{if(!loading)dirty=true;};
        Controls.Add(table);Controls.Add(status);Controls.Add(bar);table.Enabled=false;
        status.Text="X/Y: UI 논리 좌표 (빈칸=기본). Order/Locked: 제작용, 현재 클라이언트 미적용.";
        FormClosing+=(_,e)=>{if(!ConfirmDiscard())e.Cancel=true;};
    }
    bool ConfirmDiscard()=>!dirty||MessageBox.Show(this,"저장하지 않은 변경을 버릴까요?","확인",MessageBoxButtons.YesNo)==DialogResult.Yes;
    void Open(){if(!ConfirmDiscard())return;using var d=new OpenFileDialog{Filter="JSON|*.json"};if(d.ShowDialog(this)!=DialogResult.OK)return;
        var next=JsonNode.Parse(File.ReadAllText(d.FileName)) as JsonObject??throw new InvalidDataException("JSON object required");
        if(next["WindowLayout"] is null)next["WindowLayout"]=new JsonObject();
        var layout=next["WindowLayout"] as JsonObject??throw new InvalidDataException("Invalid WindowLayout");
        if(layout["Windows"] is null)layout["Windows"]=new JsonObject();
        var windows=layout["Windows"] as JsonObject??throw new InvalidDataException("Invalid Windows");
        var rows=windows.Select(p=>(p.Key,Entry:p.Value as JsonObject??throw new InvalidDataException("Invalid window: "+p.Key))).OrderBy(p=>p.Entry["Order"]?.GetValue<int>()??int.MaxValue).ToArray();
        loading=true;try{table.Rows.Clear();foreach(var p in rows)AddRow(p.Key,p.Entry);foreach(var id in ids.Where(id=>!windows.ContainsKey(id)))AddRow(id,new JsonObject());root=next;path=d.FileName;table.Enabled=true;dirty=false;}finally{loading=false;}}
    void AddRow(string id,JsonObject e)=>table.Rows.Add(id,e["X"]?.ToString(),e["Y"]?.ToString(),e["Order"]?.ToString(),e["Pinned"]?.GetValue<bool>()??false,e["Locked"]?.GetValue<bool>()??false);
    void MoveSelectedRow(int delta){if(path==null||table.CurrentRow==null)return;table.EndEdit();int i=table.CurrentRow.Index,j=i+delta;if(j<0||j>=table.Rows.Count)return;var row=table.Rows[i];table.Rows.RemoveAt(i);table.Rows.Insert(j,row);for(int k=0;k<table.Rows.Count;k++)table.Rows[k].Cells["Order"].Value=k;table.CurrentCell=row.Cells[0];dirty=true;}
    static float? Coordinate(object? value){var s=Convert.ToString(value);if(string.IsNullOrWhiteSpace(s))return null;if(!float.TryParse(s,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out float n)||!float.IsFinite(n)||n<0||n>100000)throw new InvalidDataException("X/Y: 0~100000 또는 빈칸");return n;}
    void Save()=>SaveCore(false);
    void ExportDefaults()=>SaveCore(true);
    void SaveCore(bool export){if(path==null)return;table.EndEdit();var next=(JsonObject)root.DeepClone();var windows=(JsonObject)next["WindowLayout"]!["Windows"]!;
        foreach(DataGridViewRow row in table.Rows){string id=(string)row.Cells["Id"].Value;var x=Coordinate(row.Cells["X"].Value);var y=Coordinate(row.Cells["Y"].Value);if(x.HasValue!=y.HasValue)throw new InvalidDataException(id+": X/Y 모두 입력하거나 모두 비우세요.");string? s=Convert.ToString(row.Cells["Order"].Value);int? order=null;if(!string.IsNullOrWhiteSpace(s)){if(!int.TryParse(s,out int n)||n<0)throw new InvalidDataException(id+": Order must be nonnegative");order=n;}var e=windows[id] as JsonObject??new JsonObject();e["X"]=x.HasValue?JsonValue.Create(x.Value):null;e["Y"]=y.HasValue?JsonValue.Create(y.Value):null;e["Order"]=order.HasValue?JsonValue.Create(order.Value):null;e["Pinned"]=Convert.ToBoolean(row.Cells["Pinned"].Value);e["Locked"]=Convert.ToBoolean(row.Cells["Locked"].Value);if(!windows.ContainsKey(id))windows[id]=e;}
        if(export){LayoutExport.Write(this,"WindowLayout",(JsonObject)next["WindowLayout"]!);return;}
        using var d=new SaveFileDialog{Filter="JSON|*.json",FileName=Path.GetFileName(path)};if(d.ShowDialog(this)!=DialogResult.OK)return;string temp=d.FileName+"."+Guid.NewGuid().ToString("N")+".tmp";try{File.WriteAllText(temp,next.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));if(File.Exists(d.FileName))File.Copy(d.FileName,d.FileName+".gt06c.bak",true);File.Move(temp,d.FileName,true);root=next;path=d.FileName;dirty=false;status.Text="저장 완료. GameViewer 종료 상태에서 적용하세요.";}finally{if(File.Exists(temp))File.Delete(temp);}}
}
