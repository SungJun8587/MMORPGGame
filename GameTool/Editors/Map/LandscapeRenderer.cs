using System;
using System.IO;
using System.Collections.Generic;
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
    private readonly List<(LandscapeRendererRegion Layer, int Index, long Used)> evictionCandidates = new();
    private const long Budget=64L*1024*1024;
    public void Draw(Batch b,Camera c) {
        foreach(var l in layers) l.Draw(b,c);
        long bytes = CachedBytes;
        if (bytes > Budget)
        {
            evictionCandidates.Clear();
            foreach (var l in layers) l.CollectOffscreen(c, evictionCandidates);
            evictionCandidates.Sort((a,z) => a.Used.CompareTo(z.Used));
            foreach (var entry in evictionCandidates)
            {
                if (bytes <= Budget) break;
                bytes -= entry.Layer.Evict(entry.Index);
            }
            evictionCandidates.Clear();
        }
        if (layers.Count == 0 || layers.Exists(l => l.Busy)) return;
        // Skip disabled or fully loaded layers without waiting another frame.
        for (int n = 0; n < layers.Count; n++)
        {
            var layer = layers[cursor];
            cursor = (cursor + 1) % layers.Count;
            if (layer.Enabled && layer.Schedule(c)) break;
        }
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
    private readonly List<int> _visible = new();
    private readonly bool[] _inView;
    private readonly bool[] _empty;
    private bool _viewValid;
    private (float Left, float Top, float Right, float Bottom) _view;
    private void UpdateView(Camera camera)
    {
        camera.Bounds(out float left, out float top, out float right, out float bottom);
        var view = (left, top, right, bottom);
        if (_viewValid && _view == view) return;
        _view = view; _viewValid = true;
        foreach (int i in _visible) _inView[i] = false;
        _visible.Clear();
        for (int i = 0; i < _textures.Length; i++)
        {
            if (_empty[i]) continue;
            var r = region.Bounds(i);
            if (r.Right <= left || r.Left >= right || r.Bottom <= top || r.Top >= bottom) continue;
            _visible.Add(i); _inView[i] = true;
        }
    }
    public void CollectOffscreen(Camera camera, List<(LandscapeRendererRegion Layer, int Index, long Used)> entries)
    {
        if (Enabled) UpdateView(camera);
        for (int i = 0; i < used.Length; i++)
            if (_textures[i] != 0 && (!Enabled || !_inView[i])) entries.Add((this, i, used[i]));
    }
    private long Size(int i) {var r=region.Bounds(i);return (long)(r.Width*region.PixelsPerUnit)*(long)(r.Height*region.PixelsPerUnit)*4;}
    public long Evict(int i)
    {
        if (_textures[i] == 0) return 0;
        long size = Size(i);
        GL.DeleteTexture(_textures[i]); _textures[i] = 0; ReadyCount--; Bytes -= size;
        return size;
    }
    public int TotalCount { get; }
    private readonly bool[] _failed;
    private Task<ImageResult>? _pending;
    private int _index;
    public bool Busy => _pending != null;
    public int ReadyCount { get; private set; }
    public int FailedCount { get; private set; }
    public LandscapeRendererRegion(string directory) { _directory = directory; region=LandscapeRegion.Load(directory); _textures=new int[region.Count]; _failed=new bool[region.Count]; used=new long[region.Count]; _inView=new bool[region.Count]; _empty=new bool[region.Count];
        for (int i=0;i<region.Count;i++) { _empty[i]=region.IsEmptyChunk(i); if (!_empty[i]) TotalCount++; }
    }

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
        UpdateView(camera);
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (int i in _visible)
        {
            var r = region.Bounds(i);
            if (_textures[i] != 0)
            {
                used[i]=now;
                batch.Texture(_textures[i]);
                batch.Sprite(r.X, r.Y, r.Width, r.Height, 0, 0, 1, 1, new Color4(1f,1f,1f,1f));
            }
        }
        batch.Flush();
        batch.Texture(0);
    }
    public bool Schedule(Camera camera)
    {
        if (Busy || !Enabled) return false;
        UpdateView(camera);
        foreach (int i in _visible)
        {
            if (_textures[i] != 0 || _failed[i]) continue;
            _index=i; string path=region.ChunkPath(_directory,i);
            _pending=Task.Run(()=> { using var stream=File.OpenRead(path); return ImageResult.FromStream(stream,ColorComponents.RedGreenBlueAlpha); });
            return true;
        }
        return false;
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
