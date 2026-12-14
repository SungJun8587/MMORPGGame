using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Game.MapCore;
namespace Game.Tool;
internal static class ChunkIntegrityAudit
{
    internal static void Scan(string root, Action<string,string,string> add)
    {
        if(!Directory.Exists(root)){add(root,"경관 폴더 없음 (선택 리소스)","INFO");return;}
        var catalog=LandscapeCatalog.Load(root);
        var registered=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hashes=new Dictionary<string,string>(StringComparer.Ordinal);
        int total=0, declaredEmpty=0, fullCount=0, lodCount=0; long fullBytes=0, lodBytes=0;
        foreach(var layer in catalog.Layers)
        {
            var dir=LandscapeCatalog.DirectoryFor(root,layer); registered.Add(Path.GetFullPath(dir));
            try
            {
                if(!File.Exists(Path.Combine(dir,"Landscape.json"))) {add(dir,"Landscape.json 누락 (레거시 기본값 사용 여부 확인)","WARN"); if(layer.Folder.Length!=0)continue;}
                var region=LandscapeRegion.Load(dir);
                add(dir,$"Group={layer.Group}, Role={layer.Role}, chunks={region.Count}","INFO");
                total+=region.Count;
                for(int i=0;i<region.Count;i++)
                {
                    if(region.IsEmptyChunk(i)) declaredEmpty++;
                    var path=region.ChunkPath(dir,i); var lod=Path.Combine(dir,"LOD",Path.GetFileName(path));
                    try
                    {
                        if(region.IsEmptyChunk(i) && !File.Exists(path) && !File.Exists(lod)){add(path,"Declared empty chunk","INFO");continue;}
                        if(region.IsEmptyChunk(i)) add(path,"Declared empty but image exists: verify metadata","WARN");
                        if(!File.Exists(path)){add(path,File.Exists(lod)?"원본 누락 / LOD 존재":"파일 누락 또는 의도적 생략 (확인 필요)","WARN");continue;}
                        using var image=new Bitmap(path);
                        fullCount++; fullBytes+=(long)image.Width*image.Height*4;
                        if(!region.ValidSize(i,image.Width,image.Height))add(path,"청크 해상도 불일치","ERROR");
                        using(var stream=File.OpenRead(path)) {var hash=Convert.ToHexString(SHA256.HashData(stream)); if(hashes.TryGetValue(hash,out var first))add(path,"동일 파일 해시: "+first,"INFO");else hashes.Add(hash,path);}
                        bool empty=true, uniform=true; int firstPixel=image.GetPixel(0,0).ToArgb();
                        for(int y=0;y<image.Height&&(empty||uniform);y++)for(int x=0;x<image.Width&&(empty||uniform);x++){var c=image.GetPixel(x,y);if(c.A!=0)empty=false;if(c.ToArgb()!=firstPixel)uniform=false;}
                        if(empty)add(path,"완전 투명 청크 (파일 존재)","INFO");else if(uniform)add(path,"단색 청크 (의도 확인)","WARN");
                        if(!File.Exists(lod)){add(lod,"LOD 없음 (선택 리소스)","INFO");continue;}
                        using var small=new Bitmap(lod);
                        lodCount++; lodBytes+=(long)small.Width*small.Height*4;
                        if(small.Width>1024||small.Height>1024||small.Width>image.Width||small.Height>image.Height||Math.Abs((double)small.Width*image.Height-(double)small.Height*image.Width)>Math.Max(image.Width,image.Height))add(lod,"LOD 크기 또는 종횡비 불일치","WARN");
                        using var scaled=new Bitmap(image,small.Size);
                        double diff=0; int samples=0;
                        for(int y=0;y<small.Height;y+=4)for(int x=0;x<small.Width;x+=4){var a=scaled.GetPixel(x,y);var b=small.GetPixel(x,y);diff+=Math.Abs(a.A-b.A)+(Math.Abs(a.R*a.A/255-b.R*b.A/255)+Math.Abs(a.G*a.A/255-b.G*b.A/255)+Math.Abs(a.B*a.A/255-b.B*b.A/255));samples++;}
                        if(samples>0&&diff/(4*samples)>20)add(lod,"원본과 LOD 색상/알파 차이 큼 (표본 검사)","WARN");
                    }catch(Exception ex){add(path,ex.Message,"ERROR");}
                }
            }catch(Exception ex){add(dir,ex.Message,"ERROR");}
        }
        add(root,$"청크 요약: 전체={total}, 선언된 빈 청크={declaredEmpty}, 원본 디코딩={fullCount}, LOD 디코딩={lodCount}, 원본 RGBA MiB={fullBytes/1048576.0:F1}, LOD RGBA MiB={lodBytes/1048576.0:F1}","INFO");
        foreach(var dir in Directory.GetDirectories(root))if(File.Exists(Path.Combine(dir,"Landscape.json"))&&!registered.Contains(Path.GetFullPath(dir)))add(dir,"카탈로그 미등록: 동적 참조 확인 전 삭제 금지","INFO");
    }
}
