using System;
using Game.MapCore;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;

namespace GameViewer.App.Render
{
    // Shared by GameViewer and RenderSnapshot; no dependency on WinForms GameCanvas.
    internal static class LandscapeDiagnostics
    {
        internal static Action<string> Sink { get; set; }
        internal static void Write(string message) => Sink?.Invoke(message);
    }

    internal sealed class LandscapeGround : IDisposable
    {
        private readonly List<LandscapeGroundRegion> layers=new List<LandscapeGroundRegion>();
        public LandscapeGround(string root) {
            LandscapeDiagnostics.Write("LANDSCAPE root=" + Path.GetFullPath(root) + " exists=" + Directory.Exists(root));
            if (!Directory.Exists(root)) LandscapeDiagnostics.Write("LANDSCAPE root failed: " + Path.GetFullPath(root));
            // Read the authored layer order directly when the shared catalog rejects it.
            var directories = new List<string>();
            try {
                var catalog = LandscapeCatalog.Load(root);
                foreach (var layer in catalog.Layers)
                    directories.Add(LandscapeCatalog.DirectoryFor(root, layer));
            }
            catch (Exception ex) {
                LandscapeDiagnostics.Write("LANDSCAPE catalog failed: " + ex.Message);
                try {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Layers.json")));
                    foreach (var layer in doc.RootElement.GetProperty("Layers").EnumerateArray()) {
                        string folder = layer.GetProperty("Folder").GetString();
                        if (string.IsNullOrWhiteSpace(folder) || folder == "." || folder == ".." || folder.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
                            throw new InvalidDataException("Invalid landscape folder: " + folder);
                        directories.Add(Path.Combine(root, folder));
                    }
                    if (directories.Count == 0) throw new InvalidDataException("Empty landscape catalog");
                    LandscapeDiagnostics.Write("LANDSCAPE authored layer recovery count=" + directories.Count);
                }
                catch (Exception recoveryError) {
                    directories.Clear();
                    LandscapeDiagnostics.Write("LANDSCAPE authored layer recovery failed: " + recoveryError.Message);
                    string remaster = Path.Combine(root, "RemasterWorld");
                    if (File.Exists(Path.Combine(remaster, "Landscape.json"))) directories.Add(remaster);
                    else if (File.Exists(Path.Combine(root, "Landscape.json"))) directories.Add(root);
                }
            }
            foreach (string directory in directories) {
                try {
                    if (!File.Exists(Path.Combine(directory, "Landscape.json")))
                        throw new FileNotFoundException("Landscape.json missing", directory);
                    layers.Add(new LandscapeGroundRegion(directory));
                }
                catch (Exception ex) { LandscapeDiagnostics.Write("LANDSCAPE layer failed folder=" + directory + " error=" + ex.Message); }
            }
        }
        internal bool VisibleReady => layers.Count > 0 && layers.TrueForAll(l => l.VisibleReady);
        private int cursor;
        private const long Budget = 96L * 1024 * 1024;
        public void Update(ViewState v,bool firstFrame) {
            foreach(var l in layers) l.Update(v,true);
            while (System.Linq.Enumerable.Sum(layers,l=>l.Bytes) > Budget) { LandscapeGroundRegion oldest=null; foreach(var l in layers) if(l.OldestOutsideView < (oldest?.OldestOutsideView ?? long.MaxValue)) oldest=l; if(oldest==null) break; oldest.EvictOldestOutsideView(); }
            if(layers.Count==0 || layers.Exists(l=>l.Busy)) return;
            // Visible chunks take precedence over speculative prefetch, even when
            // the soft cache budget is reached. Outside-view eviction remains active.
            foreach(var l in layers) {
                l.Update(v,false,true); if(l.Busy) return;
            }
            if(firstFrame || System.Linq.Enumerable.Sum(layers,l=>l.Bytes) >= Budget - 4194304) return;
            for(int i=0;i<layers.Count;i++) {
                var l=layers[cursor]; cursor=(cursor+1)%layers.Count;
                l.Update(v,false); if(l.Busy) break;
            }
        }
        public bool Covers(float x,float y,float side)=>false;
        private long nextReport;
        public void Draw(IGfx g,ViewState v) {
            foreach(var l in layers) l.Draw(g,v);
            if (!GameViewer.Core.Config.EngineConfig.Current.Diagnostics.EnablePerformanceLog) return;
            long now = Environment.TickCount64;
            if(now < nextReport) return;
            nextReport = now + 5000;
            LandscapeDiagnostics.Write("LANDSCAPE layers=" + layers.Count + " bytes=" + System.Linq.Enumerable.Sum(layers,l=>l.Bytes) + " " + string.Join(" | ",layers.ConvertAll(l=>l.Status)));
        }
        public void Dispose() { foreach(var l in layers) l.Dispose(); layers.Clear(); }
    }

    // Unique authored pixels, not repeating terrain tiles. All Bitmap ownership is on the render thread after load.
    internal sealed class LandscapeGroundRegion : IDisposable
    {
        
        private readonly string _dir;
        private readonly LandscapeRegion region;
        private readonly Dictionary<int, Bitmap> _ready = new Dictionary<int, Bitmap>();
        private readonly Dictionary<int,long> _failed = new Dictionary<int,long>();
        private readonly HashSet<int> missingLogged = new HashSet<int>();
        private readonly HashSet<int> missing = new HashSet<int>();
        private readonly Dictionary<int,int> attempts = new Dictionary<int,int>();
        private int drawn;
        private long loadedCount, evictedCount, decodeTicks;
        private WeakReference<ISvImageCacheRelease> imageCache;
        private void ReleaseImage(Bitmap image)
        {
            try {
                if (imageCache != null && imageCache.TryGetTarget(out var cache)) cache.ReleaseCachedImage(image);
            } finally { image.Dispose(); }
        }
        private long pendingStarted;

        public string Status => Path.GetFileName(_dir) + ":ready=" + _ready.Count + "/" + region.Count + ",drawn=" + drawn + ",failed=" + _failed.Count + ",pending=" + Busy + ",loaded=" + loadedCount + ",evicted=" + evictedCount + ",loadWallMs=" + (decodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        private Task<Bitmap> _pending;
        private int _pendingKey;
        private bool _disposed;
        public bool Busy => _pending != null;
        internal bool VisibleReady { get {
            for (int k = 0; k < _bounds.Length; k++)
                if (_visibleView.IntersectsWith(_bounds[k]) && !_ready.ContainsKey(k) && !TerminalFailure(k) && !missing.Contains(k)) return false;
            return true;
        } }
        private readonly Dictionary<int,long> used = new Dictionary<int,long>();
        private long _bytes;
        public long Bytes => _bytes;
        private readonly RectangleF[] _bounds;
        private readonly RectangleF _regionBounds;
        private RectangleF _visibleView;
        public long OldestOutsideView {
            get { long oldest=long.MaxValue; foreach(var p in used) if(!_visibleView.IntersectsWith(_bounds[p.Key]) && p.Value<oldest) oldest=p.Value; return oldest; }
        }
        public void EvictOldestOutsideView() {
            long oldest=OldestOutsideView;
            if(oldest==long.MaxValue) return;
            foreach(var p in used) if(p.Value==oldest && !_visibleView.IntersectsWith(_bounds[p.Key])) { Remove(p.Key); return; }
        }
        private void Remove(int k) { var b = _ready[k]; _bytes -= (long)b.Width*b.Height*4; ReleaseImage(b); evictedCount++; _ready.Remove(k); used.Remove(k); }
        private readonly List<int> evict = new List<int>();
        public LandscapeGroundRegion(string dir) {
            _dir = dir; region = LandscapeRegion.Load(dir);
            _regionBounds = new RectangleF(region.X, region.Y, region.Width, region.Height);
            _bounds = new RectangleF[region.Count];
            for (int k=0;k<_bounds.Length;k++) _bounds[k]=region.Bounds(k);
        }
        private bool TerminalFailure(int k) => _failed.TryGetValue(k, out long retry) && retry == long.MaxValue;
        public void Update(ViewState v, bool firstFrame, bool visibleOnly = false)
        {
            if (_disposed) return;
            if (_pending != null && _pending.IsCompleted)
            {
                if (_pending.Status == TaskStatus.RanToCompletion) { loadedCount++; decodeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - pendingStarted; _failed.Remove(_pendingKey); missing.Remove(_pendingKey); attempts.Remove(_pendingKey); _ready[_pendingKey] = _pending.Result; _bytes += (long)_pending.Result.Width*_pending.Result.Height*4; used[_pendingKey]=System.Diagnostics.Stopwatch.GetTimestamp(); }
                else {
                    attempts.TryGetValue(_pendingKey, out int count);
                    attempts[_pendingKey] = ++count;
                    _failed[_pendingKey] = count >= 3 ? long.MaxValue : Environment.TickCount64 + 10000;
                    LandscapeDiagnostics.Write("LANDSCAPE chunk failed path=" + region.ChunkPath(_dir,_pendingKey) + " attempt=" + count + " error=" + _pending.Exception?.GetBaseException().Message);
                }
                _pending = null;
            }
            var view = RectangleF.FromLTRB(v.ToWorldX(0), v.ToWorldY(0), v.ToWorldX(v.Width), v.ToWorldY(v.Height));
            _visibleView = view;
            // Retain a one-chunk margin; release distant bitmaps on the render thread.
            var keep=view; keep.Inflate(64,64);
            evict.Clear();
            foreach(var pair in _ready) if(!keep.IntersectsWith(_bounds[pair.Key])) evict.Add(pair.Key);
            foreach(int key in evict) Remove(key);
            // Prefetch a small margin inside the existing retention margin.
            var loadView = view; if (!visibleOnly) loadView.Inflate(12,12);
            if(firstFrame || _pending != null || !loadView.IntersectsWith(_regionBounds)) return;
            int nearest = -1;
            float bestDistance = float.MaxValue;
            float centerX = view.Left + view.Width * 0.5f, centerY = view.Top + view.Height * 0.5f;
            for (int k=0;k<region.Count;k++)
            {
                var bounds = _bounds[k];
                if (_ready.ContainsKey(k) || (_failed.TryGetValue(k,out long retry) && Environment.TickCount64 < retry) || !loadView.IntersectsWith(bounds)) continue;
                float dx = bounds.Left + bounds.Width * 0.5f - centerX;
                float dy = bounds.Top + bounds.Height * 0.5f - centerY;
                float distance = dx*dx + dy*dy + (view.IntersectsWith(bounds) ? 0f : 1000000f);
                if (distance < bestDistance) { nearest = k; bestDistance = distance; }
            }
            if (nearest >= 0)
            {
                int index = nearest;
                string path = region.ChunkPath(_dir,index);
                if (!File.Exists(path))
                {
                    _failed[index] = Environment.TickCount64 + 15000;
                    // Do not block startup on absent assets; retry if deployment is repaired.
                    missing.Add(index);
                    if (missingLogged.Add(index)) LandscapeDiagnostics.Write("LANDSCAPE missing chunk path=" + path);
                    return;
                }
                _pendingKey=index;
                pendingStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                _pending=Task.Run(() => {
                    using (var source = new Bitmap(path))
                    {
                        if (!region.ValidSize(index,source.Width,source.Height))
                            throw new InvalidDataException("Landscape chunk dimensions");
                        var bitmap = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppPArgb);
                        try {
                            using (var graphics = Graphics.FromImage(bitmap)) {
                                graphics.CompositingMode = CompositingMode.SourceCopy;
                                graphics.DrawImageUnscaled(source, 0, 0);
                            }
                            return bitmap;
                        } catch { bitmap.Dispose(); throw; }
                    }
                });
            }
        }
        public bool Covers(float x,float y,float side)
        {
            var rect=new RectangleF(x,y,side,side);
            if (!new RectangleF(region.X,region.Y,region.Width,region.Height).Contains(rect)) return false;
            for(int k=0;k<region.Count;k++)
                if (rect.IntersectsWith(_bounds[k]) && !_ready.ContainsKey(k)) return false;
            return true;
        }
        public void Draw(IGfx g, ViewState v)
        {
            if (g is ISvImageCacheRelease cache &&
                (imageCache == null || !imageCache.TryGetTarget(out var previousCache) || !ReferenceEquals(previousCache, cache)))
                imageCache = new WeakReference<ISvImageCacheRelease>(cache);
            drawn = 0;
            foreach(var pair in _ready)
            {
                var r=_bounds[pair.Key];
                float l=(float)Math.Round(v.ToScreenX(r.Left)), t=(float)Math.Round(v.ToScreenY(r.Top));
                float right=(float)Math.Round(v.ToScreenX(r.Right)), bottom=(float)Math.Round(v.ToScreenY(r.Bottom));
                if(right<=l || bottom<=t) continue;
                if(right<=0 || bottom<=0 || l>=v.Width || t>=v.Height) continue;
                used[pair.Key]=System.Diagnostics.Stopwatch.GetTimestamp();
                var previous = g.InterpolationMode;
                try {
                    if(previous == InterpolationMode.HighQualityBilinear && (right-l > pair.Value.Width || bottom-t > pair.Value.Height))
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(pair.Value,new RectangleF(l,t,right-l,bottom-t),new RectangleF(0,0,pair.Value.Width,pair.Value.Height),GraphicsUnit.Pixel,null);
                } finally { g.InterpolationMode = previous; }
                drawn++;
            }
        }
        public void Dispose()
        {
            if(_disposed) return; _disposed=true;
            foreach(var b in _ready.Values) ReleaseImage(b); _ready.Clear(); used.Clear(); _bytes=0;
            if(_pending!=null) { _ = _pending.ContinueWith(t=> { if(t.Status==TaskStatus.RanToCompletion) t.Result.Dispose(); else { var ignored=t.Exception; } },TaskScheduler.Default); _pending=null; }
        }
    }
}
