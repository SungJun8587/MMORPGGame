using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Drawing;
using Game.MapCore;
namespace Game.Tool;
internal static class WorldValidation
{
    static JsonObject Read(string path)=>JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    static JsonArray Rows(string root,string name)=>Read(Path.Combine(root,name+".json"))[name]!.AsArray();
    static double N(JsonNode n,string key)=>n[key]?.GetValue<double>()??0;
    static string S(JsonNode n,string key)=>n[key]?.GetValue<string>()??"";
    
    public static void Check(string source,string output,string mapName="zone1.map.json")
    {
        var errors=new List<string>();
        void Require(bool ok,string message){if(!ok)errors.Add(message);}
        var maps=Game.MapCore.MapAssetPaths.Resolve(source);
        var map=Read(Path.Combine(output,"Maps",mapName));
        var layout=Read(Path.Combine(output,"Maps",mapName.Replace(".map.json",".layout.json",StringComparison.OrdinalIgnoreCase)));
        double zone=N(map,"ZoneId"), width=N(map,"WorldWidth"), height=N(map,"WorldHeight");
        bool Inside(double x,double y)=>double.IsFinite(x)&&double.IsFinite(y)&&x>=0&&y>=0&&x<width&&y<height;
        Require(zone>0&&width>0&&height>0&&N(map,"Width")>0&&N(map,"Height")>0&&N(map,"TileSize")>0,"Map dimensions");
        Require(N(layout,"ZoneId")==zone&&N(layout,"WorldWidth")==width&&N(layout,"WorldHeight")==height&&Inside(N(layout,"SpawnX"),N(layout,"SpawnY")),"Server layout");
        var atlas=Read(Path.Combine(maps,"Atlas.json")); var sprites=atlas["Sprites"]!.AsObject();
        using(var image=Image.FromFile(Path.Combine(maps,S(atlas,"Image"))))
        foreach(var entry in sprites){var r=entry.Value!;Require(N(r,"Page")==0&&N(r,"X")>=0&&N(r,"Y")>=0&&N(r,"W")>0&&N(r,"H")>0&&N(r,"X")+N(r,"W")<=image.Width&&N(r,"Y")+N(r,"H")<=image.Height,"Atlas bounds: "+entry.Key);}
        foreach(var t in map["TileDefs"]!.AsArray())Require(sprites.ContainsKey(S(t!,"Sprite")),"Missing tile sprite: "+S(t!,"Sprite"));
        var templates=map["Templates"]!.AsObject();
        foreach(var o in map["Objects"]!.AsArray()){var t=templates[S(o!,"Template")];Require(t!=null&&sprites.ContainsKey(S(t,"Sprite")),"Missing object sprite: "+S(o!,"Template"));Require(Inside(N(o!,"X"),N(o!,"Y")),"Object outside world: "+S(o!,"Template"));}
        var npcs=Rows(output,"Npc");var spawns=Rows(output,"Spawn");var blocks=Rows(output,"Block");
        var npcIds=npcs.Select(n=>N(n!,"Id")).ToHashSet();var monsterIds=Rows(source,"Monster").Select(n=>N(n!,"Id")).ToHashSet();var spawned=spawns.Select(n=>N(n!,"MonsterId")).ToHashSet();
        Require(npcIds.Count==npcs.Count&&!npcIds.Contains(0),"Duplicate or zero NPC ID");
        foreach(var n in npcs.Concat(spawns).Where(n=>N(n!,"ZoneId")==zone))Require(Inside(N(n!,"X"),N(n!,"Y")),"NPC/spawn zone or coordinate");
        foreach(var n in spawns)Require(monsterIds.Contains(N(n!,"MonsterId"))&&N(n!,"Count")>0&&N(n!,"Radius")>=0,"Invalid monster spawn: "+N(n!,"MonsterId"));
        foreach(var b in blocks.Where(b=>N(b!,"ZoneId")==zone))Require((S(b!,"Type")=="Circle"?N(b!,"R")>0:S(b!,"Type")=="Rect"&&N(b!,"W")>0&&N(b!,"H")>0),"Invalid block geometry");
        var quests=Rows(source,"Quest").Select(n=>N(n!,"Id")).ToHashSet();
        foreach(var q in Rows(source,"QuestObjective")){var n=q!;var id=N(n,"QuestId");Require(quests.Contains(id),"Missing quest: "+id);if(S(n,"Kind")=="TalkNpc")Require(npcIds.Contains(N(n,"TargetId")),"Missing quest NPC: "+id);if(S(n,"Kind")=="Kill"&&N(n,"TargetId")>0)Require(monsterIds.Contains(N(n,"TargetId"))&&spawned.Contains(N(n,"TargetId")),"Missing quest monster spawn: "+id);if(n["ZoneId"]!=null&&N(n,"ZoneId")==zone)Require(Inside(N(n,"X"),N(n,"Y")),"Quest location: "+id);}
        string ground=Path.Combine(maps,$"Zone{zone:0}","Ground");
        if(Directory.Exists(ground)) foreach(var layer in LandscapeCatalog.Load(ground).Layers){string dir=LandscapeCatalog.DirectoryFor(ground,layer);var region=LandscapeRegion.Load(dir);for(int i=0;i<region.Count;i++){string path=region.ChunkPath(dir,i);if(!File.Exists(path)){errors.Add("Missing chunk: "+path);continue;}using var img=Image.FromFile(path);Require(region.ValidSize(i,img.Width,img.Height),"Chunk dimensions: "+path);}}
        if(errors.Count>0)throw new InvalidDataException(string.Join(Environment.NewLine,errors.Take(30))+ $"\nTotal errors: {errors.Count}");
        File.WriteAllText(Path.Combine(output,"Validation.txt"),"PASS: map dimensions, used sprite references, atlas bounds, NPC/spawn IDs, quest references, block geometry, landscape chunks.\nNot tested: runtime, workbook roundtrip, reachability, full collision equivalence.");
    }
}
