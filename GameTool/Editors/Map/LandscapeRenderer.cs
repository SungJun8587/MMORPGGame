using System;
using System.IO;
using System.Threading.Tasks;
using Game.MapCore;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using StbImageSharp;

namespace Game.MapEditor;
internal sealed class LandscapeRenderer : IDisposable
{
    private readonly System.Collections.Generic.List<LandscapeRendererRegion> layers=new();
    public LandscapeRenderer(string root) {
        try { foreach(var l in LandscapeCatalog.Load(root).Layers) layers.Add(new LandscapeRendererRegion(LandscapeCatalog.DirectoryFor(root,l)) { Name=l.Folder, Group=l.Group }); }
        catch(Exception ex) { Dispose(); Console.Error.WriteLine(ex.Message); }
    }
    public int TotalCount => System.Linq.Enumerable.Sum(layers,l=>l.TotalCount);
    public int ReadyCount => System.Linq.Enumerable.Sum(layers,l=>l.ReadyCount);
    public int FailedCount => System.Linq.Enumerable.Sum(layers,l=>l.FailedCount);
    public long CachedBytes => System.Linq.Enumerable.Sum(layers,l=>l.Bytes);
    public void ChooseVisibility()
    {
        using var dialog=new System.Windows.Forms.Form { Text="경관 그룹 표시 (편집기 전용)", Width=480, Height=560 };
        var list=new System.Windows.Forms.CheckedListBox { Dock=System.Windows.Forms.DockStyle.Fill, CheckOnClick=true };
        var groups=System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Distinct(System.Linq.Enumerable.Select(layers,l=>l.Group)));
        foreach(var group in groups) list.Items.Add(group,layers.Exists(l=>l.Group==group && l.Enabled));
        var ok=new System.Windows.Forms.Button { Text="적용", Dock=System.Windows.Forms.DockStyle.Bottom, DialogResult=System.Windows.Forms.DialogResult.OK };
        dialog.Controls.Add(list);dialog.Controls.Add(ok);dialog.AcceptButton=ok;
        if(dialog.ShowDialog()!=System.Windows.Forms.DialogResult.OK)return;
        foreach(var l in layers)l.Enabled=list.GetItemChecked(Array.IndexOf(groups,l.Group));
    }
    private int cursor;
    private const long Budget=64L*1024*1024;
    public void Draw(Batch b,Camera c) {
        int selected=-1;
        if(layers.Count>0 && !layers.Exists(l=>l.Busy)) { selected=cursor; cursor=(cursor+1)%layers.Count; }
        foreach(var l in layers) l.Draw(b,c);
        while(System.Linq.Enumerable.Sum(layers,l=>l.Bytes)>Budget) { LandscapeRendererRegion? oldest=null; foreach(var l in layers) if(l.OldestOffscreen(c)<(oldest?.OldestOffscreen(c)??long.MaxValue)) oldest=l; if(oldest==null)break; oldest.EvictOldest(c); }
        if(selected>=0 && layers[selected].Enabled) layers[selected].Schedule(c);
    }
    public void Dispose() { foreach(var l in layers) l.Dispose(); layers.Clear(); }
}


// CPU decoding on a worker; texture ownership stays on the editor GL thread.
internal sealed class LandscapeRendererRegion : IDisposable
{
    public string Name {get;init;}="";
    public string Group {get;init;}="General";
    public bool Enabled {get;set;}=true;
    private readonly string _directory;
    private readonly LandscapeRegion region;
    private readonly int[] _textures;
    private readonly long[] used;
    public long Bytes {get;private set;}
    private bool Visible(int i, Camera camera) {
        camera.Bounds(out float left, out float top, out float right, out float bottom);
        var r = region.Bounds(i);
        return r.Right > left && r.Left < right && r.Bottom > top && r.Top < bottom;
    }
    public long OldestOffscreen(Camera camera) { long t=long.MaxValue; for(int i=0;i<used.Length;i++) if(_textures[i]!=0 && (!Enabled || !Visible(i,camera))) t=Math.Min(t,used[i]); return t; }
    private long Size(int i) {var r=region.Bounds(i);return (long)(r.Width*region.PixelsPerUnit)*(long)(r.Height*region.PixelsPerUnit)*4;}
    private void Remove(int i) {GL.DeleteTexture(_textures[i]);_textures[i]=0;ReadyCount--;Bytes-=Size(i);}
    public void EvictOldest(Camera camera){long t=OldestOffscreen(camera);for(int i=0;i<used.Length;i++)if(_textures[i]!=0&&used[i]==t&&(!Enabled || !Visible(i,camera))){Remove(i);return;}}
    public int TotalCount { get { int count=0; for(int i=0;i<region.Count;i++) if(!region.IsEmptyChunk(i)) count++; return count; } }
    private readonly bool[] _failed;
    private Task<ImageResult>? _pending;
    private int _index;
    public bool Busy => _pending != null;
    public int ReadyCount { get; private set; }
    public int FailedCount { get; private set; }
    public LandscapeRendererRegion(string directory) { _directory = directory; region=LandscapeRegion.Load(directory); _textures=new int[region.Count]; _failed=new bool[region.Count]; used=new long[region.Count]; }

    public void Draw(Batch batch, Camera camera)
    {
        if (_pending != null && _pending.IsCompleted)
        {
            int id = 0;
            try
            {
                var img = _pending.GetAwaiter().GetResult();
                GL.GetInteger(GetPName.MaxTextureSize, out int maxTexture);
                if (img.Width > maxTexture || img.Height > maxTexture) throw new InvalidDataException("Landscape exceeds GPU texture limit");
                if (!region.ValidSize(_index, img.Width, img.Height))
                    throw new InvalidDataException("Unexpected landscape dimensions");
                id = GL.GenTexture();
                GL.ActiveTexture(TextureUnit.Texture0);
                GL.BindTexture(TextureTarget.Texture2D, id);
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, img.Width, img.Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, img.Data);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
                _textures[_index] = id; id = 0; ReadyCount++; Bytes+=Size(_index); used[_index]=System.Diagnostics.Stopwatch.GetTimestamp();
            }
            catch (Exception ex)
            {
                if (id != 0) GL.DeleteTexture(id);
                _failed[_index] = true; FailedCount++;
                Console.Error.WriteLine($"Landscape chunk {_index}: {ex.Message}");
            }
            finally { _pending = null; }
        }
        if(!Enabled)return;
        camera.Bounds(out float left, out float top, out float right, out float bottom);
        for (int i = 0; i < _textures.Length; i++)
        {
            var r = region.Bounds(i);
            if (r.Right <= left-64 || r.Left >= right+64 || r.Bottom <= top-64 || r.Top >= bottom+64) {
                // Keep offscreen textures until the shared LRU budget requires eviction.
                continue;
            }
            if (r.Right <= left || r.Left >= right || r.Bottom <= top || r.Top >= bottom) continue;
            if (_textures[i] != 0)
            {
                used[i]=System.Diagnostics.Stopwatch.GetTimestamp();
                batch.Texture(_textures[i]);
                batch.Sprite(r.X, r.Y, r.Width, r.Height, 0, 0, 1, 1, new Color4(1f,1f,1f,1f));
            }
        }
        batch.Flush();
        batch.Texture(0);
    }
    public void Schedule(Camera camera)
    {
        if(Busy) return;
        camera.Bounds(out float left,out float top,out float right,out float bottom);
        for(int i=0;i<_textures.Length;i++) {
            var r=region.Bounds(i);
            if(region.IsEmptyChunk(i) || _textures[i]!=0 || _failed[i] || r.Right<=left || r.Left>=right || r.Bottom<=top || r.Top>=bottom) continue;
            _index=i; string path=region.ChunkPath(_directory,i);
            _pending=Task.Run(()=> { using var stream=File.OpenRead(path); return ImageResult.FromStream(stream,ColorComponents.RedGreenBlueAlpha); });
            break;
        }
    }
    public void Dispose()
    {
        foreach (int id in _textures) if (id != 0) GL.DeleteTexture(id);
        Array.Clear(_textures, 0, _textures.Length);
        // Worker owns only managed decoded pixels. Observe faults without blocking shutdown.
        if (_pending != null) _ = _pending.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        _pending = null;
    }
}
