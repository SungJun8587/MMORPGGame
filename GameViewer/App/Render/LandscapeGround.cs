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


    // RQ04B: bounded screen-size cache for immutable authored chunks on GDI.
    internal sealed class LandscapeScaleCache : IDisposable
    {
        private sealed class Entry {
            internal Bitmap Image;
            internal InterpolationMode Mode;
            internal long Used;
        }
        private readonly Dictionary<Bitmap, Entry> entries = new Dictionary<Bitmap, Entry>();
        private const long Limit = 48L * 1024 * 1024;
        private long bytes, clock;
        private int builds;
        internal long Hits, Misses, Builds;
        internal long Bytes => bytes;
        internal void Begin() { builds = 0; }
        internal void Remove(Bitmap source) {
            if (!entries.TryGetValue(source, out var e)) return;
            entries.Remove(source);
            bytes -= (long)e.Image.Width * e.Image.Height * 4;
            e.Image.Dispose();
        }
        internal Bitmap Get(Bitmap source, int w, int h, InterpolationMode mode) {
            if (w == source.Width && h == source.Height) return source;
            if (entries.TryGetValue(source, out var e) &&
                e.Image.Width == w && e.Image.Height == h && e.Mode == mode) {
                e.Used = ++clock; Hits++; return e.Image;
            }
            Misses++;
            long cost = (long)w * h * 4;
            if (builds >= 1 || w <= 0 || h <= 0 || cost > 4L * 1024 * 1024) return null;
            builds++;
            Bitmap scaled = null;
            try {
                scaled = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(scaled)) {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = mode;
                    g.DrawImage(source, new Rectangle(0, 0, w, h),
                        new Rectangle(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
                }
                Remove(source);
                while (bytes + cost > Limit && entries.Count > 0) {
                    Bitmap oldest = null;
                    long stamp = long.MaxValue;
                    foreach (var p in entries)
                        if (p.Value.Used < stamp) { oldest = p.Key; stamp = p.Value.Used; }
                    Remove(oldest);
                }
                entries.Add(source, new Entry { Image = scaled, Mode = mode, Used = ++clock });
                bytes += cost; Builds++;
                return scaled;
            } catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException || ex is OutOfMemoryException) {
                scaled?.Dispose();
                return null;
            }
        }
        public void Dispose() {
            foreach (var e in entries.Values) e.Image.Dispose();
            entries.Clear(); bytes = 0;
        }
    }

    internal sealed class LandscapeGround : IDisposable
    {
        private readonly LandscapeScaleCache scaleCache = new LandscapeScaleCache();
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
                    layers.Add(new LandscapeGroundRegion(directory, scaleCache));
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
        private int cursor, visibleCursor, completionCursor;
        private long spikeCount;
        private double peakIntervalMs, lastUpdateWorkMs;
        private int maintenanceLevel;
        private long lastUpdateTick;
        private double updateIntervalMs = 16.7;
        private int slowFrames;
        public void Update(ViewState v,bool firstFrame) {
            var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
            long budget = Math.Clamp(cfg.LandscapeCacheMiB, 96, 768) * 1048576L;
            int limit = Math.Clamp(cfg.LandscapeDecodeConcurrency, 1, 4);
            long tick = System.Diagnostics.Stopwatch.GetTimestamp();
            double elapsed = lastUpdateTick == 0 ? 16.7 : (tick-lastUpdateTick)*1000.0/System.Diagnostics.Stopwatch.Frequency;
            updateIntervalMs = updateIntervalMs * .9 + Math.Min(250, elapsed)*.1;
            if (elapsed > 40 && lastUpdateTick != 0) { spikeCount++; slowFrames = 8; }
            else slowFrames = Math.Max(0, slowFrames - 1);
            peakIntervalMs = Math.Max(peakIntervalMs, elapsed);
            maintenanceLevel = firstFrame ? 0 : (slowFrames > 0 || updateIntervalMs > 40 ? 2 : updateIntervalMs > 24 ? 1 : 0);
            lastUpdateTick = tick;
            // Rotate adoption priority independently of authored draw order.
            int completionSlots = maintenanceLevel == 0 ? 4 : maintenanceLevel == 1 ? 2 : 1;
            for (int i = 0; i < layers.Count; ++i) {
                var l = layers[(completionCursor + i) % layers.Count];
                int before = l.PendingCount;
                l.Update(v, true, elapsedSeconds: (float)(elapsed / 1000.0),
                    completionAllowance: completionSlots);
                completionSlots = Math.Max(0, completionSlots - Math.Max(0, before - l.PendingCount));
            }
            if (layers.Count > 0) completionCursor = (completionCursor + 1) % layers.Count;
            int evictionLimit = maintenanceLevel == 0 ? 2 : 1;
            long bytes = System.Linq.Enumerable.Sum(layers,l=>l.Bytes);
            // Soft budget: bound disposal work on the render thread.
            int evictions = 0;
            while (bytes + System.Linq.Enumerable.Sum(layers,l=>l.PendingFullBytes) > budget && evictions < evictionLimit) {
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
            while (previewBytes > previewBudget && previewEvictions < evictionLimit) {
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
            lastUpdateWorkMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (firstFrame || maintenanceLevel != 0 || lastUpdateWorkMs > 3 || !layers.TrueForAll(l => l.VisibleFullReady) || slowFrames > 0 || updateIntervalMs > 40 || previewBytes > previewBudget || bytes + System.Linq.Enumerable.Sum(layers,l=>l.PendingFullBytes) >= budget) return;
            // Reserve a slot for a newly visible chunk; single-worker mode stays demand-only.
            int prefetchLimit = limit - 1;
            for (int i=0;i<layers.Count && busy<prefetchLimit;i++) {
                var l=layers[cursor]; cursor=(cursor+1)%layers.Count;
                int before = l.PendingCount;
                long remaining = budget - System.Linq.Enumerable.Sum(layers, x => x.Bytes + x.PendingFullBytes);
                if (remaining <= 0) break;
                long previewRemaining = previewBudget - System.Linq.Enumerable.Sum(layers, x => x.PreviewBytes + x.PendingPreviewUpperBytes);
                l.Update(v,false, prefetchBudget: remaining, prefetchPreviewBudget: previewRemaining); busy += l.PendingCount - before;
            }
        }
        // RQ04C: only a proven opaque, currently drawable full chunk can hide base terrain.
        public bool Covers(float x,float y,float side, ViewState v) {
            foreach (var layer in layers)
                if (layer.Covers(x,y,side,v)) return true;
            return false;
        }
        private long nextReport;
        public void Draw(IGfx g,ViewState v) {
            scaleCache.Begin();
            long drawStart = System.Diagnostics.Stopwatch.GetTimestamp();
            long promotionBudget = (maintenanceLevel == 2 ? 2L : maintenanceLevel == 1 ? 4L : 8L) * 1024 * 1024;
            foreach(var l in layers) l.Draw(g,v, ref promotionBudget);
            if (!GameViewer.Core.Config.EngineConfig.Current.Diagnostics.EnablePerformanceLog) return;
            long now = Environment.TickCount64;
            if(now < nextReport) return;
            nextReport = now + 5000;
            LandscapeDiagnostics.Write("LANDSCAPE layers=" + layers.Count + " previewBytes=" + System.Linq.Enumerable.Sum(layers,l=>l.PreviewBytes) + " bytes=" + System.Linq.Enumerable.Sum(layers,l=>l.Bytes)
                + " scaledCacheBytes=" + scaleCache.Bytes + " scaledHits=" + scaleCache.Hits + " scaledMisses=" + scaleCache.Misses + " scaledBuilds=" + scaleCache.Builds
                + " landscapeDrawMs=" + ((System.Diagnostics.Stopwatch.GetTimestamp()-drawStart)*1000.0/System.Diagnostics.Stopwatch.Frequency).ToString("F2", System.Globalization.CultureInfo.InvariantCulture)
                + " updateIntervalMs=" + updateIntervalMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                + " peakIntervalMs=" + peakIntervalMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                + " updateWorkBeforePrefetchMs=" + lastUpdateWorkMs.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)
                + " spikeCount=" + spikeCount + " maintenanceLevel=" + maintenanceLevel
                + " pendingFullBytes=" + System.Linq.Enumerable.Sum(layers,l=>l.PendingFullBytes)
                + " pendingPreviewUpperBytes=" + System.Linq.Enumerable.Sum(layers,l=>l.PendingPreviewUpperBytes)
                + " presentedFullTextureEstimateBytes=" + System.Linq.Enumerable.Sum(layers,l=>l.PresentedTextureBytes)
                + " fullBudgetBytes=" + Math.Clamp(GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapeCacheMiB, 96, 768) * 1048576L
                + " " + string.Join(" | ",layers.ConvertAll(l=>l.Status)));
        }
        public void Dispose() { foreach(var l in layers) l.Dispose(); layers.Clear(); scaleCache.Dispose(); }
    }

    // Unique authored pixels, not repeating terrain tiles. All Bitmap ownership is on the render thread after load.
    internal sealed class LandscapeGroundRegion : IDisposable
    {
        
        private readonly LandscapeScaleCache scaleCache;
        private readonly string _dir;
        private readonly LandscapeRegion region;
        private sealed class OpaqueMarker { }
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, OpaqueMarker> opaque
            = new System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, OpaqueMarker>();
        private readonly Dictionary<int, Bitmap> _ready = new Dictionary<int, Bitmap>();
        private readonly Dictionary<int,long> _failed = new Dictionary<int,long>();
        private readonly HashSet<int> missingLogged = new HashSet<int>();
        private readonly HashSet<int> missing = new HashSet<int>();
        private readonly Dictionary<int,int> attempts = new Dictionary<int,int>();
        private int drawn;
        private readonly HashSet<int> presentedFull = new HashSet<int>();
        private int deferredPromotions;
        private long loadedCount, evictedCount, decodeTicks;
        private WeakReference<ISvImageCacheRelease> imageCache;
        private void ReleaseImage(Bitmap image)
        {
            scaleCache.Remove(image);
            try {
                if (imageCache != null && imageCache.TryGetTarget(out var cache)) cache.ReleaseCachedImage(image);
            } finally { image.Dispose(); }
        }
        private readonly Dictionary<int, long> pendingStarted = new Dictionary<int, long>();

        public string Status => Path.GetFileName(_dir) + ":ready=" + _ready.Count + "/" + region.Count + ",deferredPromotions=" + deferredPromotions + ",drawn=" + drawn + ",failed=" + _failed.Count + ",pending=" + Busy + ",loaded=" + loadedCount + ",evicted=" + evictedCount + ",loadWallMs=" + (decodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        private readonly Dictionary<int, Task<Bitmap>> _pending = new Dictionary<int, Task<Bitmap>>();
        private readonly List<KeyValuePair<int, Task<Bitmap>>> completedJobs = new List<KeyValuePair<int, Task<Bitmap>>>(4);
        private bool _disposed;
        private Task<Bitmap> previewJob;
        private int previewKey;
        private readonly HashSet<int> previewTried = new HashSet<int>();
        public bool Busy => PendingCount != 0;
        public int PendingCount => _pending.Count + (previewJob == null ? 0 : 1);
        internal bool VisibleFullReady { get {
            foreach (int k in visibleCandidates.Get(_visibleView, _bounds))
                if (!region.IsEmptyChunk(k) && _visibleView.IntersectsWith(_bounds[k]) && !_ready.ContainsKey(k) && !PreviewSufficient(k) && !TerminalFailure(k) && !missing.Contains(k)) return false;
            return true;
        } }
        internal bool VisibleReady { get {
            foreach (int k in visibleCandidates.Get(_visibleView, _bounds))
                if (!region.IsEmptyChunk(k) && _visibleView.IntersectsWith(_bounds[k]) && !_ready.ContainsKey(k) && !(GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback && previews.ContainsKey(k)) && !TerminalFailure(k) && !missing.Contains(k)) return false;
            return true;
        } }
        internal (int Ready, int Total) VisibleChunkCounts()
        {
            int ready = 0, total = 0;
            bool allowPreview = GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback;
            foreach (int k in visibleCandidates.Get(_visibleView, _bounds))
            {
                if (region.IsEmptyChunk(k) || !_visibleView.IntersectsWith(_bounds[k])) continue;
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
        public long OldestPreview { get { long t = long.MaxValue; foreach (var p in previewUsed) if ((!GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback || !_visibleView.IntersectsWith(_bounds[p.Key]) || (!preferPreview && presentedFull.Contains(p.Key))) && p.Value < t) t = p.Value; return t; } }
        public long EvictPreview() {
            int key = -1; long oldest = OldestPreview;
            foreach (var p in previewUsed) if (p.Value == oldest && (!GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback || !_visibleView.IntersectsWith(_bounds[p.Key]) || (!preferPreview && presentedFull.Contains(p.Key)))) { key = p.Key; break; }
            if (key < 0) return 0;
            var b = previews[key]; long bytes = (long)b.Width*b.Height*4;
            previews.Remove(key); previewUsed.Remove(key); previewTried.Remove(key); PreviewBytes -= bytes; ReleaseImage(b); return bytes;
        }
        public long Bytes => _bytes;
        // Reserve decoded output bytes even for completed jobs not yet adopted.
        private long ExpectedBytes(int key)
        {
            var b = _bounds[key];
            return (long)Math.Round(b.Width * region.PixelsPerUnit) *
                (long)Math.Round(b.Height * region.PixelsPerUnit) * 4L;
        }
        public long PendingFullBytes {
            get { long bytes = 0; foreach (int key in _pending.Keys) bytes += ExpectedBytes(key); return bytes; }
        }
        public long PendingPreviewUpperBytes => previewJob == null ? 0L : ExpectedBytes(previewKey);
        public long PresentedTextureBytes {
            get { long bytes = 0; foreach (int key in presentedFull)
                if (_ready.TryGetValue(key, out var b)) bytes += (long)b.Width * b.Height * 4;
                return bytes; }
        }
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
        private readonly ChunkCandidates drawCandidates = new ChunkCandidates();
        private readonly RectangleF[] _bounds;
        private readonly string[] _paths;
        private readonly RectangleF _regionBounds;
        private readonly float _edgeBlendWorld;
        private RectangleF _visibleView;
        private float _leadX, _leadY, _zoomLeadX, _zoomLeadY;
        private RectangleF _prefetchView;
        private bool _hasView;
        private bool preferPreview;
        private bool PreviewSufficient(int k) => preferPreview && previews.ContainsKey(k);
        private void UpdateLodPreference(ViewState v)
        {
            var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
            float scale = Math.Max(Math.Abs(v.ToScreenX(1)-v.ToScreenX(0)), Math.Abs(v.ToScreenY(1)-v.ToScreenY(0)));
            // Hysteresis prevents repeated promotion near the zoom boundary.
            preferPreview = cfg.LandscapePreviewFallback && cfg.LandscapePreviewCacheMiB > 0 &&
                float.IsFinite(scale) && scale > 0 && scale <= region.PixelsPerUnit * (preferPreview ? .30f : .20f);
        }
        public long OldestOutsideView {
            get { long oldest=long.MaxValue; foreach(var p in used) if(!_prefetchView.IntersectsWith(_bounds[p.Key]) && p.Value<oldest) oldest=p.Value; return oldest; }
        }
        internal void RelaxPrefetchProtection() { _prefetchView = _visibleView; }
        public void EvictOldestOutsideView() {
            long oldest=OldestOutsideView;
            if(oldest==long.MaxValue) return;
            foreach(var p in used) if(p.Value==oldest && !_prefetchView.IntersectsWith(_bounds[p.Key])) { Remove(p.Key); return; }
        }
        private void Remove(int k) { presentedFull.Remove(k); previewTried.Remove(k); var b = _ready[k]; _bytes -= (long)b.Width*b.Height*4; ReleaseImage(b); evictedCount++; _ready.Remove(k); used.Remove(k); }
        public LandscapeGroundRegion(string dir, LandscapeScaleCache scaleCache) {
            this.scaleCache = scaleCache;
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
        public void Update(ViewState v, bool firstFrame, bool visibleOnly = false, float elapsedSeconds = 1f / 60f, long prefetchBudget = long.MaxValue, long prefetchPreviewBudget = long.MaxValue, int completionAllowance = int.MaxValue)
        {
            if (_disposed) return;
            if (firstFrame) UpdateLodPreference(v);
            if (firstFrame && completionAllowance > 0 && previewJob != null && previewJob.IsCompleted) {
                if (previewJob.Status == TaskStatus.RanToCompletion) {
                    var b = previewJob.Result;
                    if (!_ready.ContainsKey(previewKey) && !previews.ContainsKey(previewKey)) {
                        previews.Add(previewKey,b); previewUsed[previewKey] = System.Diagnostics.Stopwatch.GetTimestamp(); PreviewBytes += (long)b.Width*b.Height*4;
                    } else b.Dispose();
                } else { var ignored = previewJob.Exception; }
                previewJob = null;
                completionAllowance--;
            }
            completedJobs.Clear();
            if (firstFrame && completionAllowance > 0)
                foreach (var job in _pending)
                    if (job.Value.IsCompleted) { completedJobs.Add(job); break; }
            foreach (var job in completedJobs)
            {
                int key = job.Key;
                var task = job.Value;
                if (task.Status == TaskStatus.RanToCompletion) { loadedCount++; decodeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - pendingStarted[key]; _failed.Remove(key); missing.Remove(key); attempts.Remove(key); _ready[key] = task.Result; _bytes += (long)task.Result.Width*task.Result.Height*4; used[key]=System.Diagnostics.Stopwatch.GetTimestamp();
                    // Keep the LOD fallback until its independent cache budget evicts it.
                }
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
                float dx = view.X + view.Width*.5f - _visibleView.X - _visibleView.Width*.5f;
                float dy = view.Y + view.Height*.5f - _visibleView.Y - _visibleView.Height*.5f;
                // Reset prediction on a discontinuity rather than prefetching the old direction.
                if (!_hasView || elapsedSeconds <= 0f || elapsedSeconds > .25f ||
                    Math.Abs(dx) > Math.Max(32f, view.Width*.5f) || Math.Abs(dy) > Math.Max(32f, view.Height*.5f)) {
                    _leadX = _leadY = _zoomLeadX = _zoomLeadY = 0f;
                } else {
                    float dt = Math.Max(.001f, elapsedSeconds);
                    float blend = 1f - MathF.Exp(-dt / .12f);
                    _leadX += (Math.Clamp(dx / dt, -240f, 240f) - _leadX) * blend;
                    _leadY += (Math.Clamp(dy / dt, -240f, 240f) - _leadY) * blend;
                    _zoomLeadX += (Math.Clamp((view.Width - _visibleView.Width) / dt, 0f, 240f) - _zoomLeadX) * blend;
                    _zoomLeadY += (Math.Clamp((view.Height - _visibleView.Height) / dt, 0f, 240f) - _zoomLeadY) * blend;
                }
                _hasView = true;
            }
            _visibleView = view;
            // Keep decoded chunks until the shared LRU budget requires eviction.
            var loadView = view;
            {
                float margin = Math.Clamp(GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePrefetchMargin, 12, 96);
                loadView.Inflate(margin + Math.Min(margin, _zoomLeadX * .20f), margin + Math.Min(margin, _zoomLeadY * .20f));
                var ahead = loadView;
                ahead.Offset(Math.Clamp(_leadX*.35f,-margin,margin), Math.Clamp(_leadY*.35f,-margin,margin));
                loadView = RectangleF.Union(loadView,ahead);
            }
            if (firstFrame) _prefetchView = loadView;
            else loadView = _prefetchView;
            if (visibleOnly) loadView = view;
            if(firstFrame || !loadView.IntersectsWith(_regionBounds)) return;
            int nearest = -1;
            float bestDistance = float.MaxValue;
            float centerX = view.Left + view.Width * 0.5f, centerY = view.Top + view.Height * 0.5f;
            long retryNow = Environment.TickCount64;
            foreach (int k in loadCandidates.Get(loadView, _bounds))
            {
                var bounds = _bounds[k];
                if (region.IsEmptyChunk(k) || !loadView.IntersectsWith(bounds) || _pending.ContainsKey(k) || _ready.ContainsKey(k) || PreviewSufficient(k) || (previewJob != null && previewKey == k) || (_failed.TryGetValue(k,out long retry) && retryNow < retry)) continue;
                if (!visibleOnly && ExpectedBytes(k) > prefetchBudget) continue;
                float dx = bounds.Left + bounds.Width * 0.5f - centerX;
                float dy = bounds.Top + bounds.Height * 0.5f - centerY;
                bool visible = view.IntersectsWith(bounds);
                if (!visible) {
                    dx -= Math.Clamp(_leadX * .35f, -96f, 96f);
                    dy -= Math.Clamp(_leadY * .35f, -96f, 96f);
                }
                float distance = dx*dx + dy*dy + (visible ? 0f : 1000000f);
                if (distance < bestDistance) { nearest = k; bestDistance = distance; }
            }
            if (nearest >= 0)
            {
                int index = nearest;
                string path = _paths[index];
                var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
                string previewPath = Path.Combine(Path.GetDirectoryName(path), "LOD", Path.GetFileName(path));
                if ((visibleOnly || (preferPreview && ExpectedBytes(index) <= prefetchPreviewBudget)) && cfg.LandscapePreviewFallback && cfg.LandscapePreviewCacheMiB > 0 && previewJob == null && !previews.ContainsKey(index) && previewTried.Add(index) && File.Exists(previewPath)) {
                    previewKey = index;
                    previewJob = Task.Run(() => {
                        using var source = new Bitmap(previewPath);
                        var bounds = _bounds[index];
                        int w = (int)Math.Round(bounds.Width * region.PixelsPerUnit), h = (int)Math.Round(bounds.Height * region.PixelsPerUnit);
                        if (source.Width > w || source.Height > h || Math.Abs((long)source.Width*h-(long)source.Height*w)>Math.Max(w,h))
                            throw new InvalidDataException("LOD dimensions");
                        var b = new Bitmap(source.Width,source.Height,PixelFormat.Format32bppPArgb);
                        try { using (var g = Graphics.FromImage(b)) { g.CompositingMode = CompositingMode.SourceCopy; g.DrawImageUnscaled(source,0,0); } ApplyOuterBlend(b, index); return b; }
                        catch { b.Dispose(); throw; }
                    });
                    return;
                }
                if (!File.Exists(path))
                {
                    _failed[index] = Environment.TickCount64 + 15000;
                    // Do not block startup on absent assets; retry if deployment is repaired.
                    missing.Add(index);
                    if (missingLogged.Add(index)) LandscapeDiagnostics.Write("LANDSCAPE missing chunk path=" + path);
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
                            MarkOpaque(bitmap);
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
        // Decode worker: inspect the actual post-fade alpha, never the manifest rectangle.
        private void MarkOpaque(Bitmap bitmap)
        {
            try {
                var row = new byte[checked(bitmap.Width * 4)];
                var data = bitmap.LockBits(new Rectangle(0,0,bitmap.Width,bitmap.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try {
                    for (int y=0; y<bitmap.Height; ++y) {
                        System.Runtime.InteropServices.Marshal.Copy(
                            IntPtr.Add(data.Scan0, checked(y*data.Stride)), row, 0, row.Length);
                        for (int i=3; i<row.Length; i+=4)
                            if (row[i] != 255) return;
                    }
                } finally { bitmap.UnlockBits(data); }
                opaque.Add(bitmap, new OpaqueMarker());
            } catch (Exception ex) when (ex is ArgumentException ||
                ex is System.Runtime.InteropServices.ExternalException || ex is OutOfMemoryException) {
                // Failure to prove opacity must not prevent the chunk from loading.
            }
        }
        public bool Covers(float x,float y,float side, ViewState v)
        {
            var rect = new RectangleF(x,y,side,side);
            if (!_regionBounds.Contains(rect)) return false;
            foreach (int k in visibleCandidates.Get(_visibleView, _bounds)) {
                var r = _bounds[k];
                if (!r.Contains(rect) || region.IsEmptyChunk(k) ||
                    !_ready.TryGetValue(k,out var full) || !opaque.TryGetValue(full,out _) ||
                    previews.ContainsKey(k)) continue;
                // Leave a conservative guard for rounded screen coordinates and both
                // source and scaled-cache interpolation footprints.
                float sx = Math.Abs(v.ToScreenX(r.Right)-v.ToScreenX(r.Left));
                float sy = Math.Abs(v.ToScreenY(r.Bottom)-v.ToScreenY(r.Top));
                if (!float.IsFinite(sx) || !float.IsFinite(sy) || sx < 8 || sy < 8) continue;
                float gx = Math.Max(4*r.Width/full.Width, 4*r.Width/sx);
                float gy = Math.Max(4*r.Height/full.Height, 4*r.Height/sy);
                if (rect.Left >= r.Left+gx && rect.Right <= r.Right-gx &&
                    rect.Top >= r.Top+gy && rect.Bottom <= r.Bottom-gy) return true;
            }
            return false;
        }
        public void Draw(IGfx g, ViewState v, ref long promotionBudget)
        {
            if (g is ISvImageCacheRelease cache &&
                (imageCache == null || !imageCache.TryGetTarget(out var previousCache) || !ReferenceEquals(previousCache, cache)))
            {
                presentedFull.Clear();
                imageCache = new WeakReference<ISvImageCacheRelease>(cache);
            }
            drawn = 0;
            deferredPromotions = 0;
            // Keep the authored layer order; use retained LOD while promotion is deferred.
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            // One extra screen pixel on each side conservatively covers rounding.
            var drawView = RectangleF.FromLTRB(v.ToWorldX(-1), v.ToWorldY(-1),
                v.ToWorldX(v.Width + 1), v.ToWorldY(v.Height + 1));
            bool allowPreview = GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback;
            foreach (int key in drawCandidates.Get(drawView, _bounds)) {
                if (region.IsEmptyChunk(key) || !drawView.IntersectsWith(_bounds[key])) continue;
                bool hasPreview = previews.TryGetValue(key, out var preview) && allowPreview;
                if (_ready.TryGetValue(key, out var full)) {
                    long cost = (long)full.Width * full.Height * 4;
                    bool first = !presentedFull.Contains(key);
                    // Never defer a chunk without a drawable fallback. Preserve layer order.
                    if (hasPreview && (preferPreview || (first && cost > promotionBudget))) {
                        if (!preferPreview) deferredPromotions++;
                        DrawChunk(g, v, key, preview, true, now);
                        used[key] = now;
                    } else {
                        int before = drawn;
                        DrawChunk(g, v, key, full, false, now);
                        if (drawn != before && first) {
                            presentedFull.Add(key);
                            promotionBudget = Math.Max(0L, promotionBudget - cost);
                        }
                    }
                } else if (hasPreview) DrawChunk(g, v, key, preview, true, now);
            }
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
            // RQ04E2: only an explicitly GPU-backed renderer may consume this draw.
            // A false result must leave the target untouched so the CPU fallback is safe.
            if (g is GpuGroundGfxAdapter adapter)
            {
                if (adapter.TryDrawGround(image, new RectangleF(l,t,right-l,bottom-t))) drawn++;
                return; // Entire offscreen pass is rejected on failure.
            }
            if (g is IGpuGroundGfx gpu &&
                gpu.TryDrawGround(image, new RectangleF(l,t,right-l,bottom-t)))
            {
                drawn++;
                return;
            }
            var previous = g.InterpolationMode;
            try {
                if (previous == InterpolationMode.HighQualityBilinear && (right-l > image.Width || bottom-t > image.Height))
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                Bitmap scaled = g is GdiGfx ? scaleCache.Get(image, (int)(right-l), (int)(bottom-t), g.InterpolationMode) : null;
                if (scaled != null) {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.DrawImage(scaled, new RectangleF(l,t,right-l,bottom-t), new RectangleF(0,0,scaled.Width,scaled.Height), GraphicsUnit.Pixel,null);
                } else
                    g.DrawImage(image, new RectangleF(l,t,right-l,bottom-t), new RectangleF(0,0,image.Width,image.Height), GraphicsUnit.Pixel,null);
            } finally { g.InterpolationMode = previous; }
            drawn++;
        }
        public void Dispose()
        {
            if(_disposed) return; _disposed=true;
            foreach(var b in previews.Values) ReleaseImage(b); previews.Clear(); previewUsed.Clear(); PreviewBytes=0;
            foreach(var b in _ready.Values) ReleaseImage(b); _ready.Clear(); used.Clear(); presentedFull.Clear(); _bytes=0;
            foreach (var task in _pending.Values) { _ = task.ContinueWith(t=> { if(t.Status==TaskStatus.RanToCompletion) t.Result.Dispose(); else { var ignored=t.Exception; } },TaskScheduler.Default); }
            _pending.Clear(); pendingStarted.Clear();
            if (previewJob != null) { _ = previewJob.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose(); else { var ignored = t.Exception; } }, TaskScheduler.Default); previewJob = null; }
        }
    }
}
