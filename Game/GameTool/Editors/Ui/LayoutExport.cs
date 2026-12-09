using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
namespace Game.Tool;
internal static class LayoutExport
{
    internal static void Write(Form owner,string name,JsonObject section)
    {
        using var dialog=new SaveFileDialog{Filter="JSON|*.json",FileName=name+".json"};
        if(dialog.ShowDialog(owner)!=DialogResult.OK)return;
        if(!string.Equals(Path.GetFileName(dialog.FileName),name+".json",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("파일 이름은 "+name+".json 이어야 합니다.");
        var root=new JsonObject{["Version"]=1,[name]=section.DeepClone()};
        string temp=dialog.FileName+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(temp,root.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));if(File.Exists(dialog.FileName))File.Copy(dialog.FileName,dialog.FileName+".gt06d.bak",true);File.Move(temp,dialog.FileName,true);}
        finally{if(File.Exists(temp))File.Delete(temp);}
        MessageBox.Show(owner,"내보내기 완료. GameViewer 실행 폴더의 GameData/UI에 배포하세요.");
    }
}
