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
        private int cursor, visibleCursor;
        private long lastUpdateTick;
        private double updateIntervalMs = 16.7;
        public void Update(ViewState v,bool firstFrame) {
            var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
            long budget = Math.Clamp(cfg.LandscapeCacheMiB, 96, 768) * 1048576L;
            int limit = Math.Clamp(cfg.LandscapeDecodeConcurrency, 1, 4);
            long tick = System.Diagnostics.Stopwatch.GetTimestamp();
            if (lastUpdateTick != 0) updateIntervalMs = updateIntervalMs * .9 + Math.Min(250, (tick-lastUpdateTick)*1000.0/System.Diagnostics.Stopwatch.Frequency)*.1;
            lastUpdateTick = tick;
            foreach (var l in layers) l.Update(v,true);
            long bytes = System.Linq.Enumerable.Sum(layers,l=>l.Bytes);
            while (bytes > budget) {
                LandscapeGroundRegion oldest = null;
                foreach (var l in layers) if (l.OldestOutsideView < (oldest?.OldestOutsideView ?? long.MaxValue)) oldest = l;
                if (oldest == null) {
                    foreach (var l in layers) l.RelaxPrefetchProtection();
                    foreach (var l in layers) if (l.OldestOutsideView < (oldest?.OldestOutsideView ?? long.MaxValue)) oldest = l;
                    if (oldest == null) break;
                }
                oldest.EvictOldestOutsideView();
                bytes = System.Linq.Enumerable.Sum(layers,l=>l.Bytes);
            }
            long previewBudget = Math.Clamp(cfg.LandscapePreviewCacheMiB, 0, 128) * 1048576L;
            long previewBytes = System.Linq.Enumerable.Sum(layers,l=>l.PreviewBytes);
            while (previewBytes > previewBudget) {
                LandscapeGroundRegion oldest = null;
                foreach (var l in layers) if (l.OldestPreview < (oldest?.OldestPreview ?? long.MaxValue)) oldest = l;
                if (oldest == null) break;
                previewBytes -= oldest.EvictPreview();
            }
            int busy = System.Linq.Enumerable.Sum(layers,l=>l.PendingCount);
            // Round-robin visible requests so early layers cannot monopolize slots.
            for (int i=0;i<layers.Count && busy<limit;i++) {
                var l=layers[visibleCursor]; visibleCursor=(visibleCursor+1)%layers.Count;
                int before = l.PendingCount;
                l.Update(v,false,true); busy += l.PendingCount - before;
            }
            if (firstFrame || !VisibleReady || updateIntervalMs > 40 || bytes >= budget - limit * 4194304L) return;
            for (int i=0;i<layers.Count && busy<limit;i++) {
                var l=layers[cursor]; cursor=(cursor+1)%layers.Count;
                int before = l.PendingCount;
                l.Update(v,false); busy += l.PendingCount - before;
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
            LandscapeDiagnostics.Write("LANDSCAPE layers=" + layers.Count + " previewBytes=" + System.Linq.Enumerable.Sum(layers,l=>l.PreviewBytes) + " bytes=" + System.Linq.Enumerable.Sum(layers,l=>l.Bytes) + " " + string.Join(" | ",layers.ConvertAll(l=>l.Status)));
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
        private readonly Dictionary<int, long> pendingStarted = new Dictionary<int, long>();

        public string Status => Path.GetFileName(_dir) + ":ready=" + _ready.Count + "/" + region.Count + ",drawn=" + drawn + ",failed=" + _failed.Count + ",pending=" + Busy + ",loaded=" + loadedCount + ",evicted=" + evictedCount + ",loadWallMs=" + (decodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        private readonly Dictionary<int, Task<Bitmap>> _pending = new Dictionary<int, Task<Bitmap>>();
        private bool _disposed;
        private Task<Bitmap> previewJob;
        private int previewKey;
        private readonly HashSet<int> previewTried = new HashSet<int>();
        public bool Busy => _pending.Count != 0;
        public int PendingCount => _pending.Count + (previewJob == null ? 0 : 1);
        internal bool VisibleReady { get {
            for (int k = 0; k < _bounds.Length; k++)
                if (_visibleView.IntersectsWith(_bounds[k]) && !_ready.ContainsKey(k) && !(GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback && previews.ContainsKey(k)) && !TerminalFailure(k) && !missing.Contains(k)) return false;
            return true;
        } }
        private readonly Dictionary<int,long> used = new Dictionary<int,long>();
        private long _bytes;
        private readonly Dictionary<int, Bitmap> previews = new Dictionary<int, Bitmap>();
        private readonly Dictionary<int, long> previewUsed = new Dictionary<int, long>();
        public long PreviewBytes { get; private set; }
        public long OldestPreview { get { long t = long.MaxValue; foreach (var p in previewUsed) if (p.Value < t) t = p.Value; return t; } }
        public long EvictPreview() {
            int key = -1; long oldest = OldestPreview;
            foreach (var p in previewUsed) if (p.Value == oldest) { key = p.Key; break; }
            if (key < 0) return 0;
            var b = previews[key]; long bytes = (long)b.Width*b.Height*4;
            previews.Remove(key); previewUsed.Remove(key); PreviewBytes -= bytes; ReleaseImage(b); return bytes;
        }
        private void RememberPreview(int key, Bitmap source) {
            var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
            if (!cfg.LandscapePreviewFallback || cfg.LandscapePreviewCacheMiB <= 0 || previews.ContainsKey(key)) return;
            var b = new Bitmap(Math.Max(1, source.Width/4), Math.Max(1, source.Height/4), PixelFormat.Format32bppPArgb);
            try {
                using (var g = Graphics.FromImage(b)) { g.CompositingMode = CompositingMode.SourceCopy; g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(source, new Rectangle(0,0,b.Width,b.Height)); }
                previews.Add(key,b); previewUsed[key] = System.Diagnostics.Stopwatch.GetTimestamp(); PreviewBytes += (long)b.Width*b.Height*4;
            } catch { b.Dispose(); throw; }
        }
        public long Bytes => _bytes;
        private readonly RectangleF[] _bounds;
        private readonly RectangleF _regionBounds;
        private RectangleF _visibleView;
        private float _leadX, _leadY, _zoomLeadX, _zoomLeadY;
        private RectangleF _prefetchView;
        private bool _hasView;
        public long OldestOutsideView {
            get { long oldest=long.MaxValue; foreach(var p in used) if(!_prefetchView.IntersectsWith(_bounds[p.Key]) && p.Value<oldest) oldest=p.Value; return oldest; }
        }
        internal void RelaxPrefetchProtection() { _prefetchView = _visibleView; }
        public void EvictOldestOutsideView() {
            long oldest=OldestOutsideView;
            if(oldest==long.MaxValue) return;
            foreach(var p in used) if(p.Value==oldest && !_prefetchView.IntersectsWith(_bounds[p.Key])) { Remove(p.Key); return; }
        }
        private void Remove(int k) { var b = _ready[k]; try { RememberPreview(k,b); } catch (Exception ex) { LandscapeDiagnostics.Write("LANDSCAPE preview failed: " + ex.Message); } _bytes -= (long)b.Width*b.Height*4; ReleaseImage(b); evictedCount++; _ready.Remove(k); used.Remove(k); }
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
            if (previewJob != null && previewJob.IsCompleted) {
                if (previewJob.Status == TaskStatus.RanToCompletion) {
                    var b = previewJob.Result;
                    if (!_ready.ContainsKey(previewKey) && !previews.ContainsKey(previewKey)) {
                        previews.Add(previewKey,b); previewUsed[previewKey] = System.Diagnostics.Stopwatch.GetTimestamp(); PreviewBytes += (long)b.Width*b.Height*4;
                    } else b.Dispose();
                } else { var ignored = previewJob.Exception; }
                previewJob = null;
            }
            foreach (var job in new List<KeyValuePair<int, Task<Bitmap>>>(_pending))
            {
                if (!job.Value.IsCompleted) continue;
                int key = job.Key;
                var task = job.Value;
                if (task.Status == TaskStatus.RanToCompletion) { loadedCount++; decodeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - pendingStarted[key]; _failed.Remove(key); missing.Remove(key); attempts.Remove(key); _ready[key] = task.Result; _bytes += (long)task.Result.Width*task.Result.Height*4; used[key]=System.Diagnostics.Stopwatch.GetTimestamp(); }
                else {
                    attempts.TryGetValue(key, out int count);
                    attempts[key] = ++count;
                    _failed[key] = count >= 3 ? long.MaxValue : Environment.TickCount64 + 10000;
                    LandscapeDiagnostics.Write("LANDSCAPE chunk failed path=" + region.ChunkPath(_dir,key) + " attempt=" + count + " error=" + task.Exception?.GetBaseException().Message);
                }
                _pending.Remove(key); pendingStarted.Remove(key);
            }
            var view = RectangleF.FromLTRB(v.ToWorldX(0), v.ToWorldY(0), v.ToWorldX(v.Width), v.ToWorldY(v.Height));
            if (firstFrame) {
                if (_hasView) {
                    _leadX = _leadX * .85f + Math.Clamp(view.X + view.Width*.5f - _visibleView.X - _visibleView.Width*.5f, -8f, 8f) * .15f;
                    _zoomLeadX = _zoomLeadX * .8f + Math.Clamp(view.Width - _visibleView.Width, 0f, 24f) * .2f;
                    _zoomLeadY = _zoomLeadY * .8f + Math.Clamp(view.Height - _visibleView.Height, 0f, 24f) * .2f;
                    _leadY = _leadY * .85f + Math.Clamp(view.Y + view.Height*.5f - _visibleView.Y - _visibleView.Height*.5f, -8f, 8f) * .15f;
                }
                _hasView = true;
            }
            _visibleView = view;
            // Keep decoded chunks until the shared LRU budget requires eviction.
            var loadView = view;
            {
                float margin = Math.Clamp(GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePrefetchMargin, 12, 96);
                loadView.Inflate(margin + Math.Min(margin, _zoomLeadX * 12f), margin + Math.Min(margin, _zoomLeadY * 12f));
                var ahead = loadView;
                ahead.Offset(Math.Clamp(_leadX*24f,-margin,margin), Math.Clamp(_leadY*24f,-margin,margin));
                loadView = RectangleF.Union(loadView,ahead);
            }
            _prefetchView = loadView;
            if (visibleOnly) loadView = view;
            if(firstFrame || !loadView.IntersectsWith(_regionBounds)) return;
            int nearest = -1;
            float bestDistance = float.MaxValue;
            float centerX = view.Left + view.Width * 0.5f, centerY = view.Top + view.Height * 0.5f;
            for (int k=0;k<region.Count;k++)
            {
                var bounds = _bounds[k];
                if (_pending.ContainsKey(k) || _ready.ContainsKey(k) || (_failed.TryGetValue(k,out long retry) && Environment.TickCount64 < retry) || !loadView.IntersectsWith(bounds)) continue;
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
                var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
                string previewPath = Path.Combine(Path.GetDirectoryName(path), "LOD", Path.GetFileName(path));
                if (visibleOnly && cfg.LandscapePreviewFallback && cfg.LandscapePreviewCacheMiB > 0 && previewJob == null && !previews.ContainsKey(index) && previewTried.Add(index) && File.Exists(previewPath)) {
                    previewKey = index;
                    previewJob = Task.Run(() => {
                        using var source = new Bitmap(previewPath);
                        if (source.Width > 1024 || source.Height > 1024) throw new InvalidDataException("LOD dimensions");
                        var b = new Bitmap(source.Width,source.Height,PixelFormat.Format32bppPArgb);
                        try { using var g = Graphics.FromImage(b); g.CompositingMode = CompositingMode.SourceCopy; g.DrawImageUnscaled(source,0,0); return b; }
                        catch { b.Dispose(); throw; }
                    });
                    return;
                }
                pendingStarted[index] = System.Diagnostics.Stopwatch.GetTimestamp();
                _pending[index]=Task.Run(() => {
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
            // Draw only one resolution per chunk, preserving authored layer order and alpha.
            var images = new Dictionary<int, Bitmap>(_ready);
            if (GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback)
                foreach (var p in previews) if (!images.ContainsKey(p.Key) && _visibleView.IntersectsWith(_bounds[p.Key])) images.Add(p.Key,p.Value);
            foreach(var pair in images)
            {
                var r=_bounds[pair.Key];
                float l=(float)Math.Round(v.ToScreenX(r.Left)), t=(float)Math.Round(v.ToScreenY(r.Top));
                float right=(float)Math.Round(v.ToScreenX(r.Right)), bottom=(float)Math.Round(v.ToScreenY(r.Bottom));
                if(right<=l || bottom<=t) continue;
                if(right<=0 || bottom<=0 || l>=v.Width || t>=v.Height) continue;
                if (_ready.ContainsKey(pair.Key)) used[pair.Key]=System.Diagnostics.Stopwatch.GetTimestamp();
                else previewUsed[pair.Key]=System.Diagnostics.Stopwatch.GetTimestamp();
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
            foreach(var b in previews.Values) ReleaseImage(b); previews.Clear(); previewUsed.Clear(); PreviewBytes=0;
            foreach(var b in _ready.Values) ReleaseImage(b); _ready.Clear(); used.Clear(); _bytes=0;
            foreach (var task in _pending.Values) { _ = task.ContinueWith(t=> { if(t.Status==TaskStatus.RanToCompletion) t.Result.Dispose(); else { var ignored=t.Exception; } },TaskScheduler.Default); }
            _pending.Clear(); pendingStarted.Clear();
            if (previewJob != null) { _ = previewJob.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose(); else { var ignored = t.Exception; } }, TaskScheduler.Default); previewJob = null; }
        }
    }
}
