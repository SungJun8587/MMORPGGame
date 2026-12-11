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
        // Counts only chunks intersecting the current viewport, not the prefetch cache.
        internal (int Ready, int Total) VisibleChunkCounts()
        {
            int ready = 0, total = 0;
            foreach (var layer in layers)
            {
                var counts = layer.VisibleChunkCounts();
                ready += counts.Ready; total += counts.Total;
            }
            return (ready, total);
        }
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
            // Soft budget: bound disposal work on the render thread.
            int evictions = 0;
            while (bytes > budget && evictions < 2) {
                LandscapeGroundRegion oldest = null;
                foreach (var l in layers) if (l.OldestOutsideView < (oldest?.OldestOutsideView ?? long.MaxValue)) oldest = l;
                if (oldest == null) {
                    foreach (var l in layers) l.RelaxPrefetchProtection();
                    foreach (var l in layers) if (l.OldestOutsideView < (oldest?.OldestOutsideView ?? long.MaxValue)) oldest = l;
                    if (oldest == null) break;
                }
                oldest.EvictOldestOutsideView();
                ++evictions;
                bytes = System.Linq.Enumerable.Sum(layers,l=>l.Bytes);
            }
            long previewBudget = Math.Clamp(cfg.LandscapePreviewCacheMiB, 0, 128) * 1048576L;
            long previewBytes = System.Linq.Enumerable.Sum(layers,l=>l.PreviewBytes);
            int previewEvictions = 0;
            while (previewBytes > previewBudget && previewEvictions < 2) {
                LandscapeGroundRegion oldest = null;
                foreach (var l in layers) if (l.OldestPreview < (oldest?.OldestPreview ?? long.MaxValue)) oldest = l;
                if (oldest == null) break;
                previewBytes -= oldest.EvictPreview();
                ++previewEvictions;
            }
            int busy = System.Linq.Enumerable.Sum(layers,l=>l.PendingCount);
            // Round-robin visible requests so early layers cannot monopolize slots.
            // Fill spare slots even when only one visible layer has work.
            // Stop after a full round without a new pending request.
            int idleVisits = 0;
            for (int i = 0; i < layers.Count * limit && busy < limit && idleVisits < layers.Count; ++i) {
                var l = layers[visibleCursor]; visibleCursor = (visibleCursor + 1) % layers.Count;
                int before = l.PendingCount;
                l.Update(v, false, true);
                int delta = l.PendingCount - before;
                busy += delta;
                idleVisits = delta > 0 ? 0 : idleVisits + 1;
            }
            if (firstFrame || !VisibleReady || updateIntervalMs > 40 || previewBytes > previewBudget || bytes >= budget - limit * 4194304L) return;
            int prefetchLimit = Math.Max(1, limit - 1);
            for (int i=0;i<layers.Count && busy<prefetchLimit;i++) {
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
        private readonly List<KeyValuePair<int, Task<Bitmap>>> completedJobs = new List<KeyValuePair<int, Task<Bitmap>>>(4);
        private bool _disposed;
        private Task<Bitmap> previewJob;
        private int previewKey;
        private readonly HashSet<int> previewTried = new HashSet<int>();
        public bool Busy => _pending.Count != 0;
        public int PendingCount => _pending.Count + (previewJob == null ? 0 : 1);
        internal bool VisibleReady { get {
            foreach (int k in visibleCandidates.Get(_visibleView, _bounds))
                if (_visibleView.IntersectsWith(_bounds[k]) && !_ready.ContainsKey(k) && !(GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback && previews.ContainsKey(k)) && !TerminalFailure(k) && !missing.Contains(k)) return false;
            return true;
        } }
        internal (int Ready, int Total) VisibleChunkCounts()
        {
            int ready = 0, total = 0;
            bool allowPreview = GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback;
            foreach (int k in visibleCandidates.Get(_visibleView, _bounds))
            {
                if (!_visibleView.IntersectsWith(_bounds[k])) continue;
                ++total;
                if (_ready.ContainsKey(k) || (allowPreview && previews.ContainsKey(k))) ++ready;
            }
            return (ready, total);
        }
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
            previews.Remove(key); previewUsed.Remove(key); previewTried.Remove(key); PreviewBytes -= bytes; ReleaseImage(b); return bytes;
        }
        public long Bytes => _bytes;
        // Candidate envelopes are conservative; callers still test the exact view.
        private sealed class ChunkCandidates
        {
            private readonly List<int> keys = new List<int>();
            private RectangleF envelope;
            private bool valid;
            public List<int> Get(RectangleF view, RectangleF[] bounds)
            {
                if (valid && envelope.Contains(view)) return keys;
                envelope = view;
                envelope.Inflate(8f, 8f);
                keys.Clear();
                for (int k = 0; k < bounds.Length; ++k)
                    if (envelope.IntersectsWith(bounds[k])) keys.Add(k);
                valid = true;
                return keys;
            }
        }
        private readonly ChunkCandidates visibleCandidates = new ChunkCandidates();
        private readonly ChunkCandidates loadCandidates = new ChunkCandidates();
        private readonly RectangleF[] _bounds;
        private readonly string[] _paths;
        private readonly RectangleF _regionBounds;
        private readonly float _edgeBlendWorld;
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
        private void Remove(int k) { var b = _ready[k]; _bytes -= (long)b.Width*b.Height*4; ReleaseImage(b); evictedCount++; _ready.Remove(k); used.Remove(k); }
        public LandscapeGroundRegion(string dir) {
            _dir = dir; region = LandscapeRegion.Load(dir);
            _regionBounds = new RectangleF(region.X, region.Y, region.Width, region.Height);
            var blend = GameViewer.Core.Config.EngineConfig.Current.Graphics;
            _edgeBlendWorld = blend.EnableLandscapeEdgeBlend && float.IsFinite(blend.LandscapeEdgeBlendWorld)
                ? Math.Clamp(blend.LandscapeEdgeBlendWorld, 0f, 4f) : 0f;
            _bounds = new RectangleF[region.Count];
            _paths = new string[region.Count];
            for (int k=0;k<_bounds.Length;k++) { _bounds[k]=region.Bounds(k); _paths[k]=region.ChunkPath(_dir,k); }
        }
        private bool TerminalFailure(int k) => _failed.TryGetValue(k, out long retry) && retry == long.MaxValue;
        public void Update(ViewState v, bool firstFrame, bool visibleOnly = false)
        {
            if (_disposed) return;
            if (firstFrame && previewJob != null && previewJob.IsCompleted) {
                if (previewJob.Status == TaskStatus.RanToCompletion) {
                    var b = previewJob.Result;
                    if (!_ready.ContainsKey(previewKey) && !previews.ContainsKey(previewKey)) {
                        previews.Add(previewKey,b); previewUsed[previewKey] = System.Diagnostics.Stopwatch.GetTimestamp(); PreviewBytes += (long)b.Width*b.Height*4;
                    } else b.Dispose();
                } else { var ignored = previewJob.Exception; }
                previewJob = null;
            }
            completedJobs.Clear();
            if (firstFrame)
                foreach (var job in _pending)
                    if (job.Value.IsCompleted) { completedJobs.Add(job); break; }
            foreach (var job in completedJobs)
            {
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
            completedJobs.Clear();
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
            long retryNow = Environment.TickCount64;
            foreach (int k in loadCandidates.Get(loadView, _bounds))
            {
                var bounds = _bounds[k];
                if (!loadView.IntersectsWith(bounds) || _pending.ContainsKey(k) || _ready.ContainsKey(k) || (_failed.TryGetValue(k,out long retry) && retryNow < retry)) continue;
                float dx = bounds.Left + bounds.Width * 0.5f - centerX;
                float dy = bounds.Top + bounds.Height * 0.5f - centerY;
                float distance = dx*dx + dy*dy + (view.IntersectsWith(bounds) ? 0f : 1000000f);
                if (distance < bestDistance) { nearest = k; bestDistance = distance; }
            }
            if (nearest >= 0)
            {
                int index = nearest;
                string path = _paths[index];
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
                        try { using (var g = Graphics.FromImage(b)) { g.CompositingMode = CompositingMode.SourceCopy; g.DrawImageUnscaled(source,0,0); } ApplyOuterBlend(b, index); return b; }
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
                            ApplyOuterBlend(bitmap, index);
                            return bitmap;
                        } catch { bitmap.Dispose(); throw; }
                    }
                });
            }
        }
        // Worker-side premultiplied alpha fade, in world units. Internal tile edges stay opaque.
        private void ApplyOuterBlend(Bitmap bitmap, int index)
        {
            float fade = _edgeBlendWorld;
            if (fade <= 0f) return;
            var r = _bounds[index];
            if (r.Left >= _regionBounds.Left + fade && r.Right <= _regionBounds.Right - fade &&
                r.Top >= _regionBounds.Top + fade && r.Bottom <= _regionBounds.Bottom - fade) return;
            int w = bitmap.Width, h = bitmap.Height;
            var xAlpha = new float[w];
            for (int x = 0; x < w; x++) {
                float wx = r.Left + (x + .5f) * r.Width / w;
                xAlpha[x] = Math.Clamp(Math.Min(wx - _regionBounds.Left, _regionBounds.Right - wx) / fade, 0f, 1f);
            }
            var row = new byte[checked(w * 4)];
            var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            try {
                for (int y = 0; y < h; y++) {
                    float wy = r.Top + (y + .5f) * r.Height / h;
                    float ya = Math.Clamp(Math.Min(wy - _regionBounds.Top, _regionBounds.Bottom - wy) / fade, 0f, 1f);
                    var ptr = IntPtr.Add(data.Scan0, checked(y * data.Stride));
                    System.Runtime.InteropServices.Marshal.Copy(ptr, row, 0, row.Length);
                    for (int x = 0; x < w; x++) {
                        float a = Math.Min(xAlpha[x], ya);
                        if (a >= 1f) continue;
                        a = a * a * (3f - 2f * a);
                        int i = x * 4;
                        for (int c = 0; c < 4; c++) row[i+c] = (byte)Math.Round(row[i+c] * a);
                    }
                    System.Runtime.InteropServices.Marshal.Copy(row, 0, ptr, row.Length);
                }
            } finally { bitmap.UnlockBits(data); }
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
            // Preserve full-resolution-first order without allocating a dictionary per frame.
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            // One extra screen pixel on each side conservatively covers rounding.
            var drawView = RectangleF.FromLTRB(v.ToWorldX(-1), v.ToWorldY(-1),
                v.ToWorldX(v.Width + 1), v.ToWorldY(v.Height + 1));
            foreach (var pair in _ready)
                if (drawView.IntersectsWith(_bounds[pair.Key]))
                    DrawChunk(g, v, pair.Key, pair.Value, false, now);
            if (GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback)
                foreach (var pair in previews)
                    if (!_ready.ContainsKey(pair.Key) && _visibleView.IntersectsWith(_bounds[pair.Key]))
                        DrawChunk(g, v, pair.Key, pair.Value, true, now);
        }
        private void DrawChunk(IGfx g, ViewState v, int key, Bitmap image, bool preview, long now)
        {
            var r = _bounds[key];
            float l = (float)Math.Round(v.ToScreenX(r.Left)), t = (float)Math.Round(v.ToScreenY(r.Top));
            float right = (float)Math.Round(v.ToScreenX(r.Right)), bottom = (float)Math.Round(v.ToScreenY(r.Bottom));
            if (right <= l || bottom <= t) return;
            if (right <= 0 || bottom <= 0 || l >= v.Width || t >= v.Height) return;
            if (preview) previewUsed[key] = now;
            else used[key] = now;
            var previous = g.InterpolationMode;
            try {
                if (previous == InterpolationMode.HighQualityBilinear && (right-l > image.Width || bottom-t > image.Height))
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(image, new RectangleF(l,t,right-l,bottom-t), new RectangleF(0,0,image.Width,image.Height), GraphicsUnit.Pixel,null);
            } finally { g.InterpolationMode = previous; }
            drawn++;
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
