using System;
using Game.MapCore;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using System.Threading;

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
        // RQ05B: mirror edge texels for GDI+ interpolation instead of sampling transparent exterior.
        private readonly ImageAttributes edgeSampling = CreateEdgeSampling();
        private static ImageAttributes CreateEdgeSampling() {
            var attributes = new ImageAttributes();
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            return attributes;
        }
        internal ImageAttributes EdgeSampling => edgeSampling;
        private const long Limit = 256L * 1024 * 1024;
        private long bytes, clock;
        private int builds;
        internal long Hits, Misses, Builds, ZoomBuildDeferrals;
        internal long MissNoEntry, MissSize, MissMode, MissBuildCap, MissCostCap;
        private float lastScaleX, lastScaleY;
        private long stableSince;
        private bool scaleStable;
        internal long Bytes => bytes;
        internal void Begin(ViewState v) {
            builds = 0;
            float sx = v.ToScreenX(1f) - v.ToScreenX(0f);
            float sy = v.ToScreenY(1f) - v.ToScreenY(0f);
            long now = Environment.TickCount64;
            if (!float.IsFinite(sx) || !float.IsFinite(sy) || sx <= 0f || sy <= 0f) {
                lastScaleX = lastScaleY = 0f;
                scaleStable = false;
                return;
            }
            if (lastScaleX <= 0f || lastScaleY <= 0f) {
                lastScaleX = sx; lastScaleY = sy;
                stableSince = now;
            } else if (Math.Abs(sx - lastScaleX) > lastScaleX * .001f ||
                       Math.Abs(sy - lastScaleY) > lastScaleY * .001f) {
                lastScaleX = sx; lastScaleY = sy;
                stableSince = now;
            }
            scaleStable = now - stableSince >= 150;
        }
        internal void Remove(Bitmap source) {
            if (!entries.TryGetValue(source, out var e)) return;
            entries.Remove(source);
            bytes -= (long)e.Image.Width * e.Image.Height * 4;
            e.Image.Dispose();
        }
        internal Bitmap Get(Bitmap source, int w, int h, InterpolationMode mode)
        {
            if (w == source.Width && h == source.Height) return source;
            if (entries.TryGetValue(source, out var e))
            {
                if (e.Mode == mode && Math.Abs(e.Image.Width - w) <= 2 && Math.Abs(e.Image.Height - h) <= 2)
                {
                    e.Used = ++clock; Hits++; return e.Image;
                }
                if (e.Mode != mode) MissMode++; else MissSize++;
            }
            else MissNoEntry++;
            Misses++;
            if (!scaleStable) { ZoomBuildDeferrals++; return null; }
            long cost = (long)w * h * 4;
            if (w <= 0 || h <= 0 || cost > 4L * 1024 * 1024) { MissCostCap++; return null; }
            if (builds >= 1) { MissBuildCap++; return null; }
            builds++;
            Bitmap scaled = null;
            try {
                scaled = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(scaled)) {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = mode;
                    g.DrawImage(source, new Rectangle(0, 0, w, h),
                        0, 0, source.Width, source.Height, GraphicsUnit.Pixel, edgeSampling);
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
            edgeSampling.Dispose();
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
        internal LandscapeChunkCatalog[] OpenUnifiedCatalogs()
        {
            var catalogs = new List<LandscapeChunkCatalog>();
            try
            {
                foreach (var layer in layers) catalogs.Add(layer.OpenUnifiedCatalog());
                return catalogs.ToArray();
            }
            catch
            {
                foreach (var catalog in catalogs) catalog.Dispose();
                throw;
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
        private long nextSlowDirectionalDecode;
        public void Update(ViewState v,bool firstFrame, bool warming = false) {
            var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
            long budget = Math.Clamp(cfg.LandscapeCacheMiB, 96, 768) * 1048576L;
            int limit = Math.Clamp(cfg.LandscapeDecodeConcurrency, 1, 4);
            long tick = System.Diagnostics.Stopwatch.GetTimestamp();
            double elapsed = lastUpdateTick == 0 ? 16.7 : (tick-lastUpdateTick)*1000.0/System.Diagnostics.Stopwatch.Frequency;
            updateIntervalMs = updateIntervalMs * .9 + Math.Min(250, elapsed)*.1;
            if (elapsed > 40 && lastUpdateTick != 0) { spikeCount++; slowFrames = 8; }
            else slowFrames = Math.Max(0, slowFrames - 1);
            peakIntervalMs = Math.Max(peakIntervalMs, elapsed);
            maintenanceLevel = firstFrame || warming ? 0 : (slowFrames > 0 || updateIntervalMs > 40 ? 2 : updateIntervalMs > 24 ? 1 : 0);
            lastUpdateTick = tick;
            // Rotate adoption priority independently of authored draw order.
            int completionSlots = warming ? limit : maintenanceLevel == 0 ? 4 : maintenanceLevel == 1 ? 2 : 1;
            for (int i = 0; i < layers.Count; ++i) {
                var l = layers[(completionCursor + i) % layers.Count];
                int before = l.PendingCount;
                l.Update(v, true, elapsedSeconds: (float)(elapsed / 1000.0),
                    completionAllowance: completionSlots, allowMultipleCompletions: warming);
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
            // During hidden loading, prioritize missing coverage across layers
            // before full-resolution promotions on layers already present.
            // A second pass can use otherwise idle slots; never raise configured concurrency.
            int phases = warming ? 2 : 1;
            for (int phase = 0; phase < phases && busy < limit; ++phase)
            {
                int idleVisits = 0;
                for (int i = 0; i < layers.Count * limit && busy < limit && idleVisits < layers.Count; ++i) {
                    var l = layers[visibleCursor]; visibleCursor = (visibleCursor + 1) % layers.Count;
                    if (warming && phase == 0 && l.VisibleReady) { ++idleVisits; continue; }
                    int before = l.PendingCount;
                    l.Update(v, false, true);
                    int delta = l.PendingCount - before;
                    busy += delta;
                    idleVisits = delta > 0 ? 0 : idleVisits + 1;
                }
            }
            lastUpdateWorkMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (warming || firstFrame || lastUpdateWorkMs > 3 || !layers.TrueForAll(l => l.VisibleFullReady) ||
                previewBytes > previewBudget || bytes + System.Linq.Enumerable.Sum(layers,l=>l.PendingFullBytes) >= budget) return;
            bool slowPrefetch = maintenanceLevel != 0 || slowFrames > 0 || updateIntervalMs > 40;
            if (slowPrefetch && (tick < nextSlowDirectionalDecode || busy >= limit - 1)) return;
            if (slowPrefetch) nextSlowDirectionalDecode = tick + System.Diagnostics.Stopwatch.Frequency / 4;
            // Reserve a slot for a newly visible chunk; single-worker mode stays demand-only.
            int prefetchLimit = limit - 1;
            long remaining = budget - System.Linq.Enumerable.Sum(layers, x => x.Bytes + x.PendingFullBytes);
            long previewRemaining = previewBudget - System.Linq.Enumerable.Sum(layers, x => x.PreviewBytes + x.PendingPreviewUpperBytes);
            long prefetchStart = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i=0;i<layers.Count && busy<prefetchLimit && remaining>0;i++) {
                // Do not spend the next visible-frame budget scanning optional work.
                if ((System.Diagnostics.Stopwatch.GetTimestamp() - prefetchStart) * 1000.0 /
                    System.Diagnostics.Stopwatch.Frequency >= (slowPrefetch ? 0.75 : 1.5)) break;
                var l=layers[cursor]; cursor=(cursor+1)%layers.Count;
                int before = l.PendingCount;
                long fullBefore = l.Bytes + l.PendingFullBytes;
                long previewBefore = l.PreviewBytes + l.PendingPreviewUpperBytes;
                l.Update(v,false, prefetchBudget: remaining, prefetchPreviewBudget: previewRemaining, directionalOnly: slowPrefetch);
                remaining -= l.Bytes + l.PendingFullBytes - fullBefore;
                previewRemaining -= l.PreviewBytes + l.PendingPreviewUpperBytes - previewBefore;
                int added = l.PendingCount - before;
                busy += added;
                if (slowPrefetch && added > 0) break;
            }
        }
        // RQ04C: only a proven opaque, currently drawable full chunk can hide base terrain.
        public bool Covers(float x,float y,float side, ViewState v) {
            foreach (var layer in layers)
                if (layer.Covers(x,y,side,v)) return true;
            return false;
        }
        private long nextReport;
        private int promotionCursor;
        private long lodCpuPasses, lodGpuPasses;
        private double lodPeakDrawMs;
        public void Draw(IGfx g,ViewState v) {
            scaleCache.Begin(v);
            long drawStart = System.Diagnostics.Stopwatch.GetTimestamp();
            long promotionBudget = (maintenanceLevel == 2 ? 2L : maintenanceLevel == 1 ? 4L : 8L) * 1024 * 1024;
            bool promotionStarted = false;
            // RQ09E: select the first optional promotion without changing painter order.
            int selectedLayer = -1, selectedKey = -1;
            for (int offset = 0; offset < layers.Count; ++offset) {
                int index = (promotionCursor + offset) % layers.Count;
                if (layers[index].TrySelectPromotion(v, out selectedKey)) {
                    selectedLayer = index;
                    promotionCursor = (index + 1) % layers.Count;
                    break;
                }
            }
            for (int i = 0; i < layers.Count; ++i)
            {
                if (g is GpuGroundGfxAdapter unified && unified.HasUnifiedLayers)
                    unified.DrawUnifiedLayer(i, v);
                else
                    layers[i].Draw(g, v, ref promotionBudget, ref promotionStarted,
                        i == selectedLayer ? selectedKey : -1, maintenanceLevel == 2);
            }
            if (g is GpuGroundGfxAdapter) lodGpuPasses++; else lodCpuPasses++;
            double drawMs = (System.Diagnostics.Stopwatch.GetTimestamp()-drawStart)*1000.0/System.Diagnostics.Stopwatch.Frequency;
            lodPeakDrawMs = Math.Max(lodPeakDrawMs, drawMs);
            if (!GameViewer.Core.Config.EngineConfig.Current.Diagnostics.EnablePerformanceLog) return;
            long now = Environment.TickCount64;
            if(now < nextReport) return;
            nextReport = now + 5000;
            long waitSamples = System.Linq.Enumerable.Sum(layers,l=>l.LodWaitSamples);
            long waitTicks = System.Linq.Enumerable.Sum(layers,l=>l.LodWaitTicks);
            long maxWait = 0;
            foreach (var layer in layers) maxWait = Math.Max(maxWait, layer.LodMaxWaitTicks);
            double hitRatio = scaleCache.Hits + scaleCache.Misses == 0 ? 0 :
                100.0 * scaleCache.Hits / (scaleCache.Hits + scaleCache.Misses);
            LandscapeDiagnostics.Write("RQ09F LOD cpuPasses=" + lodCpuPasses + " gpuPassAttempts=" + lodGpuPasses
                + " promotions=" + System.Linq.Enumerable.Sum(layers,l=>l.LodPromotions)
                + " demotions=" + System.Linq.Enumerable.Sum(layers,l=>l.LodDemotions)
                + " switches=" + System.Linq.Enumerable.Sum(layers,l=>l.LodSwitches)
                + " deferredAttempts=" + System.Linq.Enumerable.Sum(layers,l=>l.LodDeferredAttempts)
                + " waitSamples=" + waitSamples
                + " avgWaitMs=" + (waitSamples == 0 ? 0 : waitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / waitSamples).ToString("F2", System.Globalization.CultureInfo.InvariantCulture)
                + " maxWaitMs=" + (maxWait * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F2", System.Globalization.CultureInfo.InvariantCulture)
                + " scaleHitPct=" + hitRatio.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)
                + " peakDrawMs=" + lodPeakDrawMs.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            LandscapeDiagnostics.Write("LANDSCAPE layers=" + layers.Count + " previewBytes=" + System.Linq.Enumerable.Sum(layers,l=>l.PreviewBytes) + " bytes=" + System.Linq.Enumerable.Sum(layers,l=>l.Bytes)
                + " scaledCacheBytes=" + scaleCache.Bytes + " scaledHits=" + scaleCache.Hits + " scaledMisses=" + scaleCache.Misses + " scaledBuilds=" + scaleCache.Builds + " zoomBuildDeferrals=" + scaleCache.ZoomBuildDeferrals
                + " missNoEntry=" + scaleCache.MissNoEntry + " missSize=" + scaleCache.MissSize
                + " missMode=" + scaleCache.MissMode + " missBuildCap=" + scaleCache.MissBuildCap
                + " missCostCap=" + scaleCache.MissCostCap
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
        private long lodPromotions, lodDemotions, lodSwitches, lodDeferredAttempts;
        private long lodWaitSamples, lodWaitTicks, lodMaxWaitTicks;
        private readonly Dictionary<int,long> lodWaiting = new Dictionary<int,long>();
        private readonly Dictionary<int,long> gpuPromotionWaiting = new Dictionary<int,long>();
        public long LodPromotions => lodPromotions;
        public long LodDemotions => lodDemotions;
        public long LodSwitches => lodSwitches;
        public long LodDeferredAttempts => lodDeferredAttempts;
        public long LodWaitSamples => lodWaitSamples;
        public long LodWaitTicks => lodWaitTicks;
        public long LodMaxWaitTicks => lodMaxWaitTicks;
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

        public string Status => Path.GetFileName(_dir) + ":ready=" + _ready.Count + "/" + region.Count + ",lodPromotions=" + lodPromotions + ",lodDemotions=" + lodDemotions + ",lodSwitches=" + lodSwitches + ",lodDeferredAttempts=" + lodDeferredAttempts + ",lodWaiting=" + lodWaiting.Count + ",deferredPromotions=" + deferredPromotions + ",drawn=" + drawn + ",failed=" + _failed.Count + ",pending=" + Busy + ",loaded=" + loadedCount + ",evicted=" + evictedCount + ",loadWallMs=" + (decodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        private readonly Dictionary<int, Task<Bitmap>> _pending = new Dictionary<int, Task<Bitmap>>();
        private readonly List<KeyValuePair<int, Task<Bitmap>>> completedJobs = new List<KeyValuePair<int, Task<Bitmap>>>(4);
        private bool _disposed;
        private readonly CancellationTokenSource decodeLifetime = new CancellationTokenSource();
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
        private float _prefetchOffsetX, _prefetchOffsetY;
        private RectangleF _prefetchView;
        private bool _hasView;
        private bool preferPreview;
        private bool lodInitialized;
        private float previewDwellSeconds;
        private bool PreviewSufficient(int k) => preferPreview && previews.ContainsKey(k);
        private void UpdateLodPreference(ViewState v, float elapsedSeconds)
        {
            var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
            if (!cfg.LandscapePreviewFallback || cfg.LandscapePreviewCacheMiB <= 0)
            {
                preferPreview = false;
                gpuPromotionWaiting.Clear(); lodWaiting.Clear();
                lodInitialized = false;
                previewDwellSeconds = 0f;
                return;
            }
            float scale = Math.Max(Math.Abs(v.ToScreenX(1)-v.ToScreenX(0)), Math.Abs(v.ToScreenY(1)-v.ToScreenY(0)));
            if (!float.IsFinite(scale) || scale <= 0f || region.PixelsPerUnit <= 0)
            {
                previewDwellSeconds = 0f;
                return;
            }
            float ratio = scale / region.PixelsPerUnit;
            // RQ09A: retain spatial hysteresis and require sustained zoom-out.
            // First valid view and zoom-in remain immediate.
            if (!lodInitialized)
            {
                lodInitialized = true;
                preferPreview = ratio <= .20f;
                return;
            }
            if (preferPreview)
            {
                if (ratio > .30f) { preferPreview = false; lodSwitches++; }
                previewDwellSeconds = 0f;
                return;
            }
            if (ratio > .20f || !float.IsFinite(elapsedSeconds) ||
                elapsedSeconds <= 0f || elapsedSeconds > .25f)
            {
                previewDwellSeconds = 0f;
                return;
            }
            previewDwellSeconds += Math.Min(elapsedSeconds, .05f);
            if (previewDwellSeconds >= .18f)
            {
                preferPreview = true;
                lodSwitches++;
                gpuPromotionWaiting.Clear(); lodWaiting.Clear();
                previewDwellSeconds = 0f;
            }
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
        private void Remove(int k) { gpuPromotionWaiting.Remove(k); lodWaiting.Remove(k); presentedFull.Remove(k); previewTried.Remove(k); var b = _ready[k]; _bytes -= (long)b.Width*b.Height*4; ReleaseImage(b); evictedCount++; _ready.Remove(k); used.Remove(k); }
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
        // Apply the identical authored feather on background workers.
        // Bounds and blend parameters are immutable for this region.
        internal LandscapeChunkCatalog OpenUnifiedCatalog()
            => LandscapeChunkCatalog.OpenPng(_dir, 3, ApplyOuterBlend);
        private bool TerminalFailure(int k) => _failed.TryGetValue(k, out long retry) && retry == long.MaxValue;
        public void Update(ViewState v, bool firstFrame, bool visibleOnly = false, float elapsedSeconds = 1f / 60f, long prefetchBudget = long.MaxValue, long prefetchPreviewBudget = long.MaxValue, int completionAllowance = int.MaxValue, bool allowMultipleCompletions = false, bool directionalOnly = false)
        {
            if (_disposed) return;
            if (firstFrame) UpdateLodPreference(v, elapsedSeconds);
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
            {
                var currentView = RectangleF.FromLTRB(v.ToWorldX(0), v.ToWorldY(0), v.ToWorldX(v.Width), v.ToWorldY(v.Height));
                int adoptionLimit = allowMultipleCompletions ? Math.Min(completionAllowance, 4) : 1;
                for (int slot = 0; slot < adoptionLimit; ++slot) {
                int selected = -1;
                bool selectedVisible = false;
                float bestCompletedDistance = float.MaxValue;
                foreach (var job in _pending)
                {
                    if (!job.Value.IsCompleted || completedJobs.Exists(x => x.Key == job.Key)) continue;
                    var bounds = _bounds[job.Key];
                    bool visible = currentView.IntersectsWith(bounds);
                    float dx = bounds.X + bounds.Width * .5f - currentView.X - currentView.Width * .5f;
                    float dy = bounds.Y + bounds.Height * .5f - currentView.Y - currentView.Height * .5f;
                    float distance = dx * dx + dy * dy;
                    if (selected < 0 || (visible && !selectedVisible) ||
                        (visible == selectedVisible && distance < bestCompletedDistance))
                    {
                        selected = job.Key;
                        selectedVisible = visible;
                        bestCompletedDistance = distance;
                    }
                }
                if (selected < 0) break;
                completedJobs.Add(new KeyValuePair<int, Task<Bitmap>>(selected, _pending[selected]));
                }
            }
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
                if (!_hasView || !float.IsFinite(elapsedSeconds) || !float.IsFinite(dx) || !float.IsFinite(dy) || elapsedSeconds <= 0f || elapsedSeconds > .25f ||
                    Math.Abs(dx) > Math.Max(32f, view.Width*.5f) || Math.Abs(dy) > Math.Max(32f, view.Height*.5f)) {
                    _leadX = _leadY = _zoomLeadX = _zoomLeadY = 0f;
                } else {
                    float dt = Math.Max(.001f, elapsedSeconds);
                    float blend = 1f - MathF.Exp(-dt / .12f);
                    // RQ04F4: ignore subpixel camera drift and discard stale lead on reversal.
                    float vx = Math.Abs(dx) < .05f ? 0f : Math.Clamp(dx / dt, -240f, 240f);
                    float vy = Math.Abs(dy) < .05f ? 0f : Math.Clamp(dy / dt, -240f, 240f);
                    if (vx * _leadX + vy * _leadY < 0f && vx * vx + vy * vy >= 16f)
                        _leadX = _leadY = 0f;
                    _leadX += (vx - _leadX) * blend;
                    _leadY += (vy - _leadY) * blend;
                    if (_leadX * _leadX + _leadY * _leadY < 4f)
                        _leadX = _leadY = 0f;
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
                // Bound the total directional lead by the configured margin.
                float speed = MathF.Sqrt(_leadX * _leadX + _leadY * _leadY);
                float leadDistance = GameViewer.Core.Logic.RenderWorkPolicy.DirectionalLead(margin, speed);
                _prefetchOffsetX = speed > 0f ? _leadX / speed * leadDistance : 0f;
                _prefetchOffsetY = speed > 0f ? _leadY / speed * leadDistance : 0f;
                ahead.Offset(_prefetchOffsetX, _prefetchOffsetY);
                loadView = RectangleF.Union(loadView,ahead);
            }
            if (firstFrame) _prefetchView = loadView;
            else loadView = _prefetchView;
            if (visibleOnly) loadView = view;
            if (directionalOnly)
            {
                if (_prefetchOffsetX == 0f && _prefetchOffsetY == 0f) return;
                var projected = view; projected.Offset(_prefetchOffsetX, _prefetchOffsetY);
                loadView = RectangleF.Union(view, projected);
            }
            if(firstFrame || !loadView.IntersectsWith(_regionBounds)) return;
            int nearest = -1;
            float bestDistance = float.MaxValue;
            int bestPriority = int.MaxValue;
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
                if (directionalOnly && (visible || dx * _prefetchOffsetX + dy * _prefetchOffsetY <= 0f)) continue;
                if (!visible) {
                    dx -= _prefetchOffsetX;
                    dy -= _prefetchOffsetY;
                }
                // RQ04F2: strict priority, independent of world coordinate scale.
                // Missing visible coverage precedes upgrades of an existing preview.
                int priority = visible ? (previews.ContainsKey(k) ? 1 : 0) : 2;
                float distance = dx*dx + dy*dy;
                if (priority < bestPriority || (priority == bestPriority && distance < bestDistance)) {
                    nearest = k; bestPriority = priority; bestDistance = distance;
                }
            }
            if (nearest >= 0)
            {
                int index = nearest;
                string path = _paths[index];
                var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
                string previewPath = Path.Combine(Path.GetDirectoryName(path), "LOD", Path.GetFileName(path));
                if ((visibleOnly || ExpectedBytes(index) <= prefetchPreviewBudget) && cfg.LandscapePreviewFallback && cfg.LandscapePreviewCacheMiB > 0 && previewJob == null && !previews.ContainsKey(index) && previewTried.Add(index) && File.Exists(previewPath)) {
                    previewKey = index;
                    var previewToken = decodeLifetime.Token;
                    previewJob = Task.Run(() => {
                        previewToken.ThrowIfCancellationRequested();
                        using var source = new Bitmap(previewPath);
                        var bounds = _bounds[index];
                        int w = (int)Math.Round(bounds.Width * region.PixelsPerUnit), h = (int)Math.Round(bounds.Height * region.PixelsPerUnit);
                        if (source.Width > w || source.Height > h || Math.Abs((long)source.Width*h-(long)source.Height*w)>Math.Max(w,h))
                            throw new InvalidDataException("LOD dimensions");
                        var b = new Bitmap(source.Width,source.Height,PixelFormat.Format32bppPArgb);
                        try { using (var g = Graphics.FromImage(b)) { g.CompositingMode = CompositingMode.SourceCopy; g.DrawImageUnscaled(source,0,0); } previewToken.ThrowIfCancellationRequested(); ApplyOuterBlend(b, index); previewToken.ThrowIfCancellationRequested(); return b; }
                        catch { b.Dispose(); throw; }
                    }, previewToken);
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
                var fullToken = decodeLifetime.Token;
                _pending[index]=Task.Run(() => {
                    fullToken.ThrowIfCancellationRequested();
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
                            fullToken.ThrowIfCancellationRequested();
                            ApplyOuterBlend(bitmap, index);
                            fullToken.ThrowIfCancellationRequested();
                            MarkOpaque(bitmap);
                            fullToken.ThrowIfCancellationRequested();
                            return bitmap;
                        } catch { bitmap.Dispose(); throw; }
                    }
                }, fullToken);
            }
        }
        // Worker-side premultiplied alpha fade, in world units. Internal tile edges stay opaque.
        private void ApplyOuterBlend(Bitmap bitmap, int index)
        {
            float fade = _edgeBlendWorld;
            if (fade <= 0f) return;
            var r = _bounds[index];
            // RQ05A: world-space feather width, shared by full and preview LOD.
            float maxFade = fade * 1.5f;
            if (r.Left >= _regionBounds.Left + maxFade && r.Right <= _regionBounds.Right - maxFade &&
                r.Top >= _regionBounds.Top + maxFade && r.Bottom <= _regionBounds.Bottom - maxFade) return;
            int w = bitmap.Width, h = bitmap.Height;
            var xDistance = new float[w];
            var yFade = new float[w];
            var transitionX = new float[w];
            for (int x = 0; x < w; x++) {
                float wx = r.Left + (x + .5f) * r.Width / w;
                xDistance[x] = Math.Min(wx - _regionBounds.Left, _regionBounds.Right - wx);
                yFade[x] = FeatherWidth(fade, wx, 1.7f);
                transitionX[x] = MathF.Sin(wx * .91f) * .55f + MathF.Sin(wx * 2.13f + .7f) * .45f;
            }
            var row = new byte[checked(w * 4)];
            var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            try {
                for (int y = 0; y < h; y++) {
                    float wy = r.Top + (y + .5f) * r.Height / h;
                    float yDistance = Math.Min(wy - _regionBounds.Top, _regionBounds.Bottom - wy);
                    float xFade = FeatherWidth(fade, wy, 0.3f);
                    float transitionY = MathF.Sin(wy * 1.17f + 1.1f) * .6f + MathF.Sin(wy * 2.41f) * .4f;
                    var ptr = IntPtr.Add(data.Scan0, checked(y * data.Stride));
                    System.Runtime.InteropServices.Marshal.Copy(ptr, row, 0, row.Length);
                    for (int x = 0; x < w; x++) {
                        // RQ06A: combine independent edge coverage at corners.
                        // Unlike min(), the product has no diagonal derivative seam.
                        float ax = SmoothCoverage(xDistance[x] / xFade);
                        float ay = SmoothCoverage(yDistance / yFade[x]);
                        float a = ax * ay;
                        if (a >= 1f) continue;
                        // RQ06B: continuous, bounded natural transition mask.
                        // Preserve both endpoints and never increase source opacity.
                        float pattern = transitionX[x] * transitionY;
                        a = Math.Clamp(a + .65f * pattern * a * (1f - a), 0f, 1f);
                        int i = x * 4;
                        // RQ07A: conservative grass-only chroma matching in the feather band.
                        MatchEdgeGrass(row, i, a);
                        for (int c = 0; c < 4; c++) row[i+c] = (byte)Math.Round(row[i+c] * a);
                    }
                    System.Runtime.InteropServices.Marshal.Copy(row, 0, ptr, row.Length);
                }
            } finally { bitmap.UnlockBits(data); }
        }
        // Continuous world coordinates prevent discontinuities at internal chunk edges.
        // Two low-frequency waves vary the feather without moving the actual region edge.
        // Work in straight RGB for classification, then restore premultiplication.
        // Screenshot-derived provisional grass ratios; do not recolor opaque interiors.
        private static void MatchEdgeGrass(byte[] row, int i, float coverage)
        {
            int alpha = row[i + 3];
            if (alpha < 128 || coverage <= 0f || coverage >= 1f) return;
            float scale = 255f / alpha;
            float b = row[i] * scale, g = row[i + 1] * scale, r = row[i + 2] * scale;
            // Soft gates exclude neutral stone, most flowers, blue water and dark shadows.
            float green = SmoothCoverage((g - r - 6f) / 14f);
            float yellow = SmoothCoverage((r - b - 12f) / 25f);
            float light = SmoothCoverage((g - 45f) / 35f) *
                          (1f - SmoothCoverage((g - 155f) / 55f));
            float weight = .30f * green * yellow * light * (4f * coverage * (1f - coverage));
            if (weight <= 0f) return;
            // Match hue gently while retaining local luminance and texture contrast.
            float luminance = .2126f * r + .7152f * g + .0722f * b;
            const float targetL = .2126f * 79f + .7152f * 94f + .0722f * 29f;
            float k = luminance / targetL;
            row[i] = PremulChannel(b + (29f * k - b) * weight, alpha);
            row[i + 1] = PremulChannel(g + (94f * k - g) * weight, alpha);
            row[i + 2] = PremulChannel(r + (79f * k - r) * weight, alpha);
        }
        private static byte PremulChannel(float value, int alpha)
        {
            return (byte)Math.Clamp((int)Math.Round(value * alpha / 255f), 0, alpha);
        }
        private static float SmoothCoverage(float value)
        {
            float a = Math.Clamp(value, 0f, 1f);
            return a * a * (3f - 2f * a);
        }
        private static float FeatherWidth(float fade, float along, float phase)
        {
            float variation = .30f * MathF.Sin(along * .31f + phase)
                            + .20f * MathF.Sin(along * .73f + phase * 2f);
            return fade * (1f + variation);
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
        // Select the nearest visible optional upgrade; never reorder the actual draws.
        public bool TrySelectPromotion(ViewState v, out int selected)
        {
            selected = -1;
            if (preferPreview || !GameViewer.Core.Config.EngineConfig.Current.Graphics.LandscapePreviewFallback)
                return false;
            var view = RectangleF.FromLTRB(v.ToWorldX(-1), v.ToWorldY(-1),
                v.ToWorldX(v.Width + 1), v.ToWorldY(v.Height + 1));
            float cx = view.Left + view.Width * .5f, cy = view.Top + view.Height * .5f;
            float best = float.PositiveInfinity;
            long oldest = long.MaxValue;
            foreach (int key in drawCandidates.Get(view, _bounds)) {
                if (region.IsEmptyChunk(key) || !view.IntersectsWith(_bounds[key]) ||
                    presentedFull.Contains(key) || !_ready.ContainsKey(key) || !previews.ContainsKey(key))
                    continue;
                var r = _bounds[key];
                float dx = r.Left + r.Width * .5f - cx, dy = r.Top + r.Height * .5f - cy;
                float distance = dx * dx + dy * dy;
                long waiting = lodWaiting.TryGetValue(key, out long since) ? since : long.MaxValue;
                if (waiting < oldest || (waiting == oldest &&
                    (distance < best || (distance == best && key < selected)))) {
                    oldest = waiting;
                    best = distance;
                    selected = key;
                }
            }
            return selected >= 0;
        }
        public void Draw(IGfx g, ViewState v, ref long promotionBudget, ref bool promotionStarted,
            int selectedKey, bool singlePromotion)
        {
            if (g is ISvImageCacheRelease cache &&
                (imageCache == null || !imageCache.TryGetTarget(out var previousCache) || !ReferenceEquals(previousCache, cache)))
            {
                presentedFull.Clear();
                gpuPromotionWaiting.Clear(); lodWaiting.Clear();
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
                    // A selected optional GPU promotion must be resident before it
                    // can replace a preview. Queue full texture without rejecting
                    // the pass; the original required draw still owns readiness.
                    bool scheduled = !preferPreview && first && (!promotionStarted ? key == selectedKey : !singlePromotion && cost <= promotionBudget);
                    // RP17–19: choose per chunk before the transactional draw.
                    // A missing full texture may continue with its authored preview;
                    // a missing preview must not mask an already resident full image.
                    if (hasPreview && g is GpuGroundGfxAdapter gpu)
                    {
                        bool fullResidentNow = gpu.PrepareOptional(full, scheduled || (!first && !preferPreview));
                        bool previewResident = gpu.PrepareOptional(preview, false);
                        if (!fullResidentNow && previewResident) gpu.ProtectFallback(preview);
                        bool fullPreferred = !preferPreview && (!first || scheduled);
                        if (!gpuPromotionWaiting.TryGetValue(key, out long since))
                            gpuPromotionWaiting[key] = since = now;
                        bool overdue = (now - since) * 1000.0 / System.Diagnostics.Stopwatch.Frequency >= 2500;
                        bool usePreview = (preferPreview && !fullResidentNow) || GameViewer.Core.Logic.RenderWorkPolicy.UseGpuPreview(
                            true, previewResident, fullResidentNow, fullPreferred, overdue && fullPreferred);
                        int before = drawn;
                        if (usePreview)
                        {
                            if (!preferPreview) {
                                deferredPromotions++; lodDeferredAttempts++;
                                if (!lodWaiting.ContainsKey(key)) lodWaiting.Add(key, now);
                            }
                            DrawChunk(g, v, key, preview, true, now);
                            used[key] = now;
                            if (drawn != before && !first) SetPresentedFull(g, key, false);
                        }
                        else
                        {
                            bool actualFull = DrawChunk(g, v, key, full, false, now,
                                previewResident ? preview : null);
                            if (drawn != before && !actualFull) {
                                if (!first) SetPresentedFull(g, key, false);
                                deferredPromotions++; lodDeferredAttempts++;
                            }
                            if (drawn != before && actualFull) {
                                if (first) {
                                    SetPresentedFull(g, key, true);
                                    gpu.StageSuperseded(preview);
                                    promotionStarted = true;
                                    promotionBudget = Math.Max(0L, promotionBudget - cost);
                                } else gpu.StageLodChange(() => gpuPromotionWaiting.Remove(key));
                            }
                        }
                        continue;
                    }
                    // Never defer a chunk without a drawable fallback. Preserve layer order.
                    // RQ09B: permit one oversized promotion if no promotion has succeeded in this pass.
                    if (hasPreview && (preferPreview || (first && (!promotionStarted ? key != selectedKey : (singlePromotion || cost > promotionBudget))))) {
                        if (!preferPreview) {
                            deferredPromotions++;
                            lodDeferredAttempts++;
                            if (!lodWaiting.ContainsKey(key)) lodWaiting.Add(key, now);
                        }
                        int before = drawn;
                        DrawChunk(g, v, key, preview, true, now);
                        if (preferPreview && drawn != before && presentedFull.Contains(key))
                            SetPresentedFull(g, key, false);
                        used[key] = now;
                    } else {
                        int before = drawn;
                        DrawChunk(g, v, key, full, false, now);
                        if (drawn != before && first) {
                            SetPresentedFull(g, key, true);
                            if (hasPreview && g is GpuGroundGfxAdapter promoted)
                                promoted.StageSuperseded(preview);
                            if (hasPreview) promotionStarted = true;
                            promotionBudget = Math.Max(0L, promotionBudget - cost);
                        }
                    }
                } else if (hasPreview) DrawChunk(g, v, key, preview, true, now);
            }
            // Predict only chunks intersecting the projected viewport, not the
            // entire symmetric CPU decode margin. Select one current-pass request
            // per layer; the shared uploader prioritizes required / visible LOD.
            if (g is GpuGroundGfxAdapter aheadGpu &&
                (_prefetchOffsetX != 0f || _prefetchOffsetY != 0f))
            {
                var ahead = drawView;
                ahead.Offset(_prefetchOffsetX, _prefetchOffsetY);
                var swept = RectangleF.Union(drawView, ahead);
                Bitmap candidate = null;
                float bestDistance = float.PositiveInfinity;
                bool bestInAhead = false;
                float cx = ahead.Left + ahead.Width * .5f, cy = ahead.Top + ahead.Height * .5f;
                long budget = Math.Clamp(GameViewer.Core.Config.EngineConfig.Current.Graphics.GpuGroundUploadBudgetMiB, 4, 64) * 1048576L;
                foreach (int key in loadCandidates.Get(swept, _bounds))
                {
                    var r = _bounds[key];
                    if (drawView.IntersectsWith(r) || !swept.IntersectsWith(r) || region.IsEmptyChunk(key)) continue;
                    _ready.TryGetValue(key, out var decoded);
                    previews.TryGetValue(key, out var small);
                    Bitmap image = !preferPreview && decoded != null &&
                        (long)decoded.Width * decoded.Height * 4 <= budget ? decoded :
                        (allowPreview && small != null ? small : decoded);
                    if (image == null || (long)image.Width * image.Height * 4 > budget ||
                        aheadGpu.PrepareOptional(image, false, directional: true)) continue;
                    float dx = r.Left + r.Width * .5f - cx, dy = r.Top + r.Height * .5f - cy;
                    // Reject diagonal bounding-box corners behind the motion.
                    float forward = (r.Left + r.Width * .5f - drawView.Left - drawView.Width * .5f) * _prefetchOffsetX +
                        (r.Top + r.Height * .5f - drawView.Top - drawView.Height * .5f) * _prefetchOffsetY;
                    if (forward <= 0) continue;
                    float distance = dx * dx + dy * dy;
                    bool inAhead = ahead.IntersectsWith(r);
                    if ((inAhead && !bestInAhead) || (inAhead == bestInAhead && distance < bestDistance))
                    { candidate = image; bestDistance = distance; bestInAhead = inAhead; }
                }
                if (candidate != null) aheadGpu.PrepareOptional(candidate, true, directional: true);
            }
        }
        // GPU draws are provisional until the complete offscreen pass succeeds.
        private void SetPresentedFull(IGfx g, int key, bool full)
        {
            void Apply()
            {
                gpuPromotionWaiting.Remove(key);
                if (full) {
                    if (presentedFull.Add(key)) {
                        lodPromotions++;
                        if (lodWaiting.TryGetValue(key, out long start)) {
                            long elapsed = Math.Max(0L, System.Diagnostics.Stopwatch.GetTimestamp() - start);
                            lodWaitSamples++;
                            lodWaitTicks += elapsed;
                            lodMaxWaitTicks = Math.Max(lodMaxWaitTicks, elapsed);
                        }
                    }
                    lodWaiting.Remove(key);
                } else {
                    if (presentedFull.Remove(key)) lodDemotions++;
                    lodWaiting.Remove(key);
                }
            }
            if (g is GpuGroundGfxAdapter adapter) adapter.StageLodChange(Apply);
            else Apply();
        }
        private bool DrawChunk(IGfx g, ViewState v, int key, Bitmap image, bool preview, long now, Bitmap backup = null)
        {
            var r = _bounds[key];
            float l = (float)Math.Round(v.ToScreenX(r.Left)), t = (float)Math.Round(v.ToScreenY(r.Top));
            float right = (float)Math.Round(v.ToScreenX(r.Right)), bottom = (float)Math.Round(v.ToScreenY(r.Bottom));
            if (right <= l || bottom <= t) return false;
            if (right <= 0 || bottom <= 0 || l >= v.Width || t >= v.Height) return false;
            if (preview) previewUsed[key] = now;
            else used[key] = now;
            // RQ04E2: only an explicitly GPU-backed renderer may consume this draw.
            // A false result must leave the target untouched so the CPU fallback is safe.
            if (g is GpuGroundGfxAdapter adapter)
            {
                if (!adapter.TryDrawGround(image, new RectangleF(l,t,right-l,bottom-t), backup, out bool usedBackup))
                    return false;
                drawn++;
                if (usedBackup) previewUsed[key] = now;
                return !usedBackup;
            }
            if (g is IGpuGroundGfx gpu &&
                gpu.TryDrawGround(image, new RectangleF(l,t,right-l,bottom-t)))
            {
                drawn++;
                return true;
            }
            var previous = g.InterpolationMode;
            try {
                if (previous == InterpolationMode.HighQualityBilinear && (right-l > image.Width || bottom-t > image.Height))
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                Bitmap scaled = g is GdiGfx ? scaleCache.Get(image, (int)(right-l), (int)(bottom-t), g.InterpolationMode) : null;
                if (scaled != null) {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.DrawImage(scaled, new RectangleF(l,t,right-l,bottom-t), new RectangleF(0,0,scaled.Width,scaled.Height), GraphicsUnit.Pixel,scaleCache.EdgeSampling);
                } else
                    g.DrawImage(image, new RectangleF(l,t,right-l,bottom-t), new RectangleF(0,0,image.Width,image.Height), GraphicsUnit.Pixel,g is GdiGfx ? scaleCache.EdgeSampling : null);
            } finally { g.InterpolationMode = previous; }
            drawn++;
            return true;
        }
        public void Dispose()
        {
            if(_disposed) return; _disposed=true;
            decodeLifetime.Cancel();
            foreach(var b in previews.Values) ReleaseImage(b); previews.Clear(); previewUsed.Clear(); PreviewBytes=0;
            foreach(var b in _ready.Values) ReleaseImage(b); _ready.Clear(); used.Clear(); presentedFull.Clear(); _bytes=0;
            foreach (var task in _pending.Values) { _ = task.ContinueWith(t=> { if(t.Status==TaskStatus.RanToCompletion) t.Result.Dispose(); else { var ignored=t.Exception; } },TaskScheduler.Default); }
            _pending.Clear(); pendingStarted.Clear();
            if (previewJob != null) { _ = previewJob.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose(); else { var ignored = t.Exception; } }, TaskScheduler.Default); previewJob = null; }
            decodeLifetime.Dispose();
        }
    }
}
