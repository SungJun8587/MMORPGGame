//***************************************************************************
// MapScene.cs : 맵 파일(.map.json, 에디터가 만든 것)로 존의 지면과 오브젝트를 그린다.
//   지면  = MapBaker 가 굽는 청크(16x16 칸) 비트맵. 처음 보일 때 구우며(프레임당 한 덩어리) 오래된 것부터 버린다.
//   오브젝트 = 발밑 Y 로 엔티티와 함께 정렬해 그린다(WorldRenderer 가 Drawable 로 끼워 넣는다). 회전/뒤집기, 영웅이 뒤에 서면 반투명.
// 그림은 맵 파일 옆의 Atlas.json + 이미지에서 읽는다. 없으면 타일은 색으로, 오브젝트는 색 사각형으로 그려서 계속 동작한다.
// 충돌은 그리지 않는다 — 서버/뷰어가 쓰는 Block.json 이 정한다(에디터가 같은 맵에서 내보낸 것).
//***************************************************************************
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using Core.Gfx;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Game.MapCore;
using GameViewer.Core.Maps;
using GameViewer.Core.Logic;
using GameViewer.Core.World;

namespace GameViewer.App.Render
{
    public interface ISvImageCacheRelease
    {
        void ReleaseCachedImage(Image image);
    }

    public sealed class MapScene : IDisposable
    {
        private const int KeepChunks = 40;                  // 평소에 들고 있는 청크 비트맵 수(청크 하나 = 512x512 x 4바이트 = 1MB)
        private const int MaxChunks = 120;                  // 보이는 청크가 이보다 많으면(아주 멀리 축소) 청크를 굽지 않고 개요 그림으로만 그린다(메모리 상한)
        private const double VisibleBudgetMs = 10.0;        // 프레임당 보이는 청크를 굽는 데 쓰는 시간(최소 한 덩어리는 굽는다)
        private const double FirstBudgetMs = 60.0;          // 존에 들어선 첫 프레임은 지면이 비지 않게 더 쓴다
        private const float FadeAlpha = 0.45f;              // 영웅이 뒤에 설 때 오브젝트의 불투명도

        private readonly MapFile _map;
        public TerrainHeightMap TerrainHeights { get; private set; }
        public ValleyWalkPreview ValleyWalk { get; private set; }
        private LandscapeGround _landscape;
        private readonly Resources _res;
        private AtlasFile _atlas;
        private Bitmap[] _atlasPages;
        // Immutable atlas data shared by concurrently alive scenes. The last lease owns disposal.
        private sealed class AtlasLease
        {
            public AtlasFile Data;
            public Bitmap[] Pages;
            public int Users;
        }
        private static readonly object AtlasGate = new object();
        private static readonly Dictionary<string, AtlasLease> SharedAtlases = new Dictionary<string, AtlasLease>(StringComparer.OrdinalIgnoreCase);
        private string _atlasKey;
        public long AtlasPixelBytes
        {
            get { long bytes = 0; if (_atlasPages != null) foreach (Bitmap b in _atlasPages) bytes += (long)b.Width * b.Height * 4; return bytes; }
        }
        public int CachedSpriteCount => _sprites.Count + _spritesFlip.Count + _bambooBendStrips.Count * 3;
        public long CachedSpritePixelBytes
        {
            get
            {
                long bytes = 0;
                foreach (Bitmap[] strips in _bambooBendStrips.Values)
                    foreach (Bitmap strip in strips) bytes += (long)strip.Width * strip.Height * 4;
                foreach (Bitmap b in _sprites.Values) if (b != null) bytes += (long)b.Width * b.Height * 4;
                foreach (Bitmap b in _spritesFlip.Values) if (b != null) bytes += (long)b.Width * b.Height * 4;
                foreach (Bitmap mask in _bambooShadowMasks.Values) bytes += (long)mask.Width * mask.Height * 4;
                return bytes;
            }
        }
        private void ReleaseAtlas()
        {
            lock (AtlasGate)
            {
                if (_atlasKey != null && SharedAtlases.TryGetValue(_atlasKey, out AtlasLease lease))
                {
                    if (--lease.Users == 0)
                    {
                        SharedAtlases.Remove(_atlasKey);
                        foreach (Bitmap b in lease.Pages) b.Dispose();
                    }
                }
                _atlasKey = null; _atlasPages = null; _atlas = null;
            }
        }
        private readonly Dictionary<ushort, int[]> _tilePx = new Dictionary<ushort, int[]>();
        private readonly Dictionary<string, Bitmap> _sprites = new Dictionary<string, Bitmap>();
        private readonly Dictionary<string, Bitmap> _spritesFlip = new Dictionary<string, Bitmap>();      // 뒤집은 그림(이름 문자열을 매번 만들지 않으려고 따로 둔다)
        private readonly PointF[] _corner = new PointF[4], _poly = new PointF[4], _tri = new PointF[3];    // 오브젝트를 그릴 때 쓰는 작업 배열(프레임마다 새로 만들지 않는다)
        private readonly Func<ushort, int[]> _provider;
        private readonly PointF[] _foundation = new PointF[4];
        private readonly PointF[] _foundationLayer = new PointF[4];

        private sealed class Baked { public Bitmap Bmp; public long Used; }
        private readonly List<KeyValuePair<long, Baked>> _trimCandidates = new List<KeyValuePair<long, Baked>>();
        private readonly Dictionary<long, Baked> _chunks = new Dictionary<long, Baked>();
        private const int PreviewTilePx = 8;
        private readonly Dictionary<long, Baked> _previewChunks = new Dictionary<long, Baked>();
        private readonly Dictionary<ushort, int[]> _previewTiles = new Dictionary<ushort, int[]>();
        private long _tick;
        private int _chunksX, _chunksY;
        private readonly int _terrainTilePx;
        private readonly int _terrainKeepChunks;
        private readonly int _terrainMaxChunks;
        private bool _asyncTerrain;
        private bool _terrainFailed, _terrainDisposed;
        private readonly System.Threading.CancellationTokenSource _terrainCancel = new System.Threading.CancellationTokenSource();
        private Task<int[]> _pendingTerrain;
        private long _pendingTerrainKey;
        private Dictionary<ushort, int[]> _terrainSnapshot;
        private string _terrainDiskKey;
        private bool _terrainDiskKeyReady;

        // Only immutable map/pixel data is captured by the worker. No GDI/GL calls.
        private void QueueTerrain(int cx, int cy)
        {
            if (_pendingTerrain != null || _terrainFailed || _terrainDisposed) return;
            if (_terrainSnapshot == null)
            {
                var snapshot = new Dictionary<ushort, int[]>();
                foreach (var def in _map.TileDefs) snapshot[def.Id] = TilePixels(def.Id);
                _terrainSnapshot = snapshot;
            }
            var map = _map;
            var pixels = _terrainSnapshot;
            int tilePx = _terrainTilePx;
            _pendingTerrainKey = ((long)cy << 32) | (uint)cx;
            bool disk = GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableHqDiskCache;
            // Compute the fingerprint on the worker, once per scene. No disk I/O on render thread.
            var token = _terrainCancel.Token;
            _pendingTerrain = Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                int[] BakePixels()
                {
                    token.ThrowIfCancellationRequested();
                    var result = MapBaker.BakeChunk(map, cx, cy,
                        id => { token.ThrowIfCancellationRequested(); return pixels.TryGetValue(id, out var p) ? p : null; }, tilePx);
                    SmoothEasternShore(map, cx, cy, tilePx, result, id => pixels.TryGetValue(id, out var p) ? p : null);
                    token.ThrowIfCancellationRequested();
                    return result;
                }
                if (!disk) return BakePixels();
                if (!_terrainDiskKeyReady)
                {
                    try { _terrainDiskKey = TerrainDiskCache.Fingerprint(map, pixels, tilePx);
                        if (map.ZoneId == 1 && _terrainDiskKey != null) _terrainDiskKey += "_wv14b5"; }
                    catch (Exception) { _terrainDiskKey = null; }
                    _terrainDiskKeyReady = true;
                }
                int side = MapBaker.ChunkTiles * tilePx;
                return _terrainDiskKey == null ? BakePixels() :
                    TerrainDiskCache.GetOrBake(_terrainDiskKey, cx, cy, side * side, BakePixels);
            }, token);
        }

        private void CollectTerrain(int x0, int y0, int x1, int y1)
        {
            var task = _pendingTerrain;
            if (task == null || !task.IsCompleted) return;
            _pendingTerrain = null;
            if (task.IsFaulted || task.IsCanceled)
            {
                System.Diagnostics.Trace.TraceWarning("HQ terrain worker failed: {0}", task.Exception);
                _terrainFailed = true; // keep overview; never bake HQ synchronously after failure
                return;
            }
            int cx = (int)(uint)_pendingTerrainKey, cy = (int)(_pendingTerrainKey >> 32);
            // Drop stale results after teleport/zoom instead of polluting the cache.
            if (cx < x0 - 1 || cx > x1 + 1 || cy < y0 - 1 || cy > y1 + 1 || _chunks.ContainsKey(_pendingTerrainKey)) return;
            try { _chunks[_pendingTerrainKey] = new Baked { Bmp = BitmapFromPixels(task.Result), Used = _tick - 1 }; }
            catch (Exception ex) { _terrainFailed = true; System.Diagnostics.Trace.TraceError("Terrain bitmap failed: {0}", ex); }
        }

        private readonly float[] _fadeX0, _fadeY0, _fadeX1;
        private readonly float[] _bx0, _by0, _bx1, _by1;       // 오브젝트별 그림 상자(회전 포함)
        private ImageAttributes _wrapAttr, _fadeAttr;
        private readonly ImageAttributes[] _smoothFadeAttrs = new ImageAttributes[33];
        private readonly float[] _occlusionAlpha;
        private readonly long[] _occlusionTime;
        private readonly bool[] _occlusionSeen;
        private const float ObjectCellSize = 32f;
        private readonly Dictionary<long, List<int>> _objectCells = new Dictionary<long, List<int>>();
        private readonly List<int> _largeObjects = new List<int>();
        private readonly int[] _seen;
        private readonly byte[] _contactKinds; // 0 ordinary, 1 building, 2 natural
        private int _queryStamp;
        private int _particleBudget;
        private float _airActorX, _airActorY, _airPetX, _airPetY;
        private bool _airActor, _airPet;

        // Smooth, bounded screen-space displacement; no persistent particle state.
        private static void AirPush(float ax, float ay, float radius, ref float x, ref float y)
        {
            float dx=x-ax, dy=y-ay, d2=dx*dx+dy*dy;
            if (d2 <= .001f || d2 >= radius*radius) return;
            float d=(float)Math.Sqrt(d2), f=1f-d/radius;
            float push=.45f*radius*f*f*Math.Min(1f,d/(radius*.15f));
            x+=dx/d*push; y+=dy/d*push;
        }
        private void ReactAir(ViewState v, ref float x, ref float y)
        {
            if (_map.ZoneId != 1) return;
            if (_airActor) AirPush(_airActorX,_airActorY,Math.Clamp(v.Px(3f),8f,40f),ref x,ref y);
            if (_airPet) AirPush(_airPetX,_airPetY,Math.Clamp(v.Px(2f),6f,28f),ref x,ref y);
        }
        private static bool AirVisible(ViewState v,float x,float y,float margin) =>
            x+margin>=0 && x-margin<=v.Width && y+margin>=0 && y-margin<=v.Height;

        private int _bambooBendBudget;
        private int _bambooLeafBudget;
        private long _bambooFrameNow;
        private readonly PointF[] _bambooLeaf = new PointF[4];
        private readonly PointF[] _springPetal = new PointF[4];
        private int _summerLightBudget;
        private int _summerAirBudget;
        private int _forestAtmosphereBudget;
        private int _ambientPatchBudget;
        private readonly PointF[] _forestRay = new PointF[4];
        private WaterGpuOverlay _gpuWater;
        private Bitmap _waterReflection;
        private readonly byte[] _summerWater; // bit 4: water; bits 0..3: shoreline N,S,W,E
        private WeatherState _environmentWeather;
        internal WeatherState EnvironmentWeather => _environmentWeather;
        internal static bool IsBuildingLight(string sprite) => !string.IsNullOrEmpty(sprite) &&
            (sprite == "bamboo_house_01" || sprite.StartsWith("house_", StringComparison.Ordinal) || sprite.StartsWith("shop_", StringComparison.Ordinal));
        public int LastCandidateCount { get; private set; }
        public int LastVisibleCount { get; private set; }
        public double LastCollectMs { get; private set; }
        private static int Cell(float x) => (int)Math.Floor(x / ObjectCellSize);
        private static long CellKey(int x, int y) => ((long)y << 32) | (uint)x;
        private void BuildObjectIndex()
        {
            for (int i = 0; i < _bx0.Length; i++)
            {
                if (float.IsNaN(_bx0[i])) continue;
                int x0 = Cell(_bx0[i]), x1 = Cell(_bx1[i]), y0 = Cell(_by0[i]), y1 = Cell(_by1[i]);
                if ((long)x1-x0 > 15 || (long)y1-y0 > 15) { _largeObjects.Add(i); continue; }
                for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    long key = CellKey(x,y);
                    if (!_objectCells.TryGetValue(key, out var list)) _objectCells[key] = list = new List<int>();
                    list.Add(i);
                }
            }
        }
        private void TestCandidate(int i, float x0, float y0, float x1, float y1, List<int> into)
        {
            if (_seen[i] == _queryStamp) return;
            _seen[i] = _queryStamp;
            LastCandidateCount++;
            if (float.IsNaN(_bx0[i]) || _bx1[i] < x0 || _bx0[i] > x1 || _by1[i] < y0 || _by0[i] > y1) return;
            into.Add(i);
        }

        public MapScene(MapFile map, string dir, Resources res)
        {
            _map = map; _res = res;
            _svDir = Path.Combine(dir, "Zone1", "Ground", "StartingVillageConcept");
            _svEnabled = map.ZoneId == 1 && (File.Exists(Path.Combine(_svDir, "Foreground", "00.png")) || File.Exists(Path.Combine(_svDir, "Atlases", "Atlas_Foreground.png")));
            TerrainHeights = TerrainHeightMap.Load(dir, checked((int)map.ZoneId), map.Width, map.Height, map.TileSize);
            ValleyWalk = ValleyWalkPreview.Load(dir, checked((int)map.ZoneId));
            _environmentDir = Path.Combine(dir, "Environment", "LotusGarden");
            _northwestMotionDir = Path.Combine(dir, "Zone1", "Ground", "NorthwestSpringVillage", "WaterfallFrames");
            _northwestWaterfallMotion = map.ZoneId == 1 && File.Exists(Path.Combine(dir, "Zone1", "Ground", "NorthwestSpringVillage", "WaterfallMotion.enabled"));
            // HQ01: opt-in Zone1 pilot; preserve world coordinates and legacy defaults.
            _terrainTilePx = map.ZoneId == 1 && GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableHqTerrain ? 64 : MapBaker.TilePx;
            int ratio = _terrainTilePx / MapBaker.TilePx;
            _terrainKeepChunks = KeepChunks / (ratio * ratio);
            _terrainMaxChunks = MaxChunks / (ratio * ratio);
            _asyncTerrain = _terrainTilePx != MapBaker.TilePx && GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableHqAsync;
            _provider = TilePixels;
            MapBaker.ChunkCount(map, MapBaker.ChunkTiles, out _chunksX, out _chunksY);
            if (map.ZoneId == 1 && map.Width * map.TileSize == 500 && map.Height * map.TileSize == 500)
                _landscape = new LandscapeGround(Path.Combine(dir, "Zone1", "Ground"));
            if (map.ZoneId == 1 || map.ZoneId == 2) _summerWater = BuildSummerWaterMask();
            if (map.ZoneId == 1 && map.TileSize == 2f && _summerWater != null)
                foreach (var obj in map.Objects)
                    if (map.Templates.TryGetValue(obj.Template, out var gardenTemplate) &&
                        (gardenTemplate.Sprite == "bamboo_water_pavilion_roof_01" ||
                         gardenTemplate.Sprite == "bamboo_water_pavilion_base_01") &&
                        Math.Abs(obj.X - 390f) < .1f && Math.Abs(obj.Y - 108f) < .1f ||
                        obj.Template == "bamboo_water_house_01" && Math.Abs(obj.X - 390f) < .1f && Math.Abs(obj.Y - 106f) < .1f)
                    { _bambooGardenReady = true; break; }
            int n = map.Objects.Count;
            _occlusionAlpha = new float[n];
            _occlusionTime = new long[n];
            _occlusionSeen = new bool[n];
            _contactKinds = new byte[n];
            for (int i = 0; i < n; i++)
                if (map.Templates.TryGetValue(map.Objects[i].Template, out var profile))
                    _contactKinds[i] = HasFoundation(profile.Sprite) ? (byte)1 : HasNaturalContact(profile.Sprite) ? (byte)2 : (byte)0;
            _bx0 = new float[n]; _by0 = new float[n]; _bx1 = new float[n]; _by1 = new float[n];
            for (int i = 0; i < n; ++i)
                if (!ColliderMath.Bounds(map, map.Objects[i], out _bx0[i], out _by0[i], out _bx1[i], out _by1[i])) { _bx0[i] = _by0[i] = _bx1[i] = _by1[i] = float.NaN; }
            _fadeX0 = (float[])_bx0.Clone(); _fadeY0 = (float[])_by0.Clone(); _fadeX1 = (float[])_bx1.Clone();
            // Ground art and soft shadow extend beyond the original sprite bounds.
            for (int i = 0; i < n; i++)
            {
                if (_contactKinds[i] == 0 || float.IsNaN(_bx0[i])) continue;
                MapObject o = map.Objects[i];
                var t = map.Templates[o.Template];
                float pad = (map.ZoneId == 1 ? 0.85f : _contactKinds[i] == 1 ? 0.35f : 0.55f) * Math.Max(t.Width, t.Height) * Math.Abs(o.Scale);
                if (HasBambooVariation(t, o))
                {
                    float vw = t.Width * o.Scale, vh = t.Height * o.Scale;
                    BambooVisualSize(t, o, ref vw, ref vh);
                    _fadeX0[i] = o.X - t.PivotX * vw;
                    _fadeX1[i] = o.X + (1f - t.PivotX) * vw;
                    _fadeY0[i] = o.Y - t.PivotY * vh;
                    // Preserve conservative culling for the larger canopy and projected shadow.
                    pad += .20f * Math.Max(t.Width, t.Height) * Math.Abs(o.Scale);
                }
                _bx0[i] -= pad; _by0[i] -= pad; _bx1[i] += pad; _by1[i] += pad;
            }
            _seen = new int[n];
            BuildObjectIndex();
            try
            {
                _wrapAttr = new ImageAttributes(); _wrapAttr.SetWrapMode(WrapMode.TileFlipXY);
                _fadeAttr = new ImageAttributes();
                GfxAttr.SetColorMatrix(_fadeAttr, new ColorMatrix(new float[][] {
                    new float[] { 1, 0, 0, 0, 0 }, new float[] { 0, 1, 0, 0, 0 }, new float[] { 0, 0, 1, 0, 0 }, new float[] { 0, 0, 0, FadeAlpha, 0 }, new float[] { 0, 0, 0, 0, 1 } }));
                LoadAtlas(dir);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public MapFile Map { get { return _map; } }
        public int ChunkCountBaked { get { return _chunks.Count; } }
        public long ChunkPixelBytes => (long)_chunks.Count * MapBaker.ChunkTiles * _terrainTilePx * MapBaker.ChunkTiles * _terrainTilePx * 4 + (long)_previewChunks.Count * MapBaker.ChunkTiles * PreviewTilePx * MapBaker.ChunkTiles * PreviewTilePx * 4;
        public long WaterReflectionPixelBytes => _waterReflection == null ? 0 : (long)_waterReflection.Width * _waterReflection.Height * 4;
        public long WaterCpuBytes => _gpuWater?.CpuBufferBytes ?? 0;

        /// <summary>그림(Atlas)을 못 읽은 이유. 읽었으면 null. 못 읽으면 타일은 색 칸, 오브젝트는 색 사각형으로 그려진다.</summary>
        public string AtlasProblem { get; private set; }

        private void LoadAtlas(string dir)
        {
            try
            {
                string json = Path.Combine(dir, "Atlas.json");
                if (!File.Exists(json)) { AtlasProblem = "Atlas.json 없음: " + json; return; }
                AtlasFile a = AtlasFile.Load(json, out string err);
                if (a == null) { AtlasProblem = "Atlas.json 을 읽지 못함: " + err; Console.Error.WriteLine("map atlas not used: " + err); return; }
                if (a.AdditionalImages == null) throw new InvalidDataException("Invalid atlas pages");
                var paths = new List<string> { Path.Combine(dir, a.Image) };
                foreach (string page in a.AdditionalImages) paths.Add(Path.Combine(dir, page));
                var jf = new FileInfo(json);
                string key = jf.FullName + "|" + jf.Length + "|" + jf.LastWriteTimeUtc.Ticks;
                foreach (string path in paths)
                {
                    var f = new FileInfo(path);
                    key += "|" + f.FullName + "|" + f.Length + "|" + f.LastWriteTimeUtc.Ticks;
                }
                lock (AtlasGate)
                {
                    if (!SharedAtlases.TryGetValue(key, out AtlasLease lease))
                    {
                        var pages = new Bitmap[paths.Count];
                        try
                        {
                            var sizes = new List<(int W, int H)>();
                            for (int i = 0; i < pages.Length; i++)
                            {
                                pages[i] = GfxImages.LoadCopy(paths[i]);
                                sizes.Add((pages[i].Width, pages[i].Height));
                            }
                            string bad = a.ValidatePages(sizes);
                            if (bad != null) throw new InvalidDataException(bad);
                            lease = new AtlasLease { Data = a, Pages = pages };
                            SharedAtlases.Add(key, lease);
                            pages = null;
                        }
                        finally { if (pages != null) foreach (Bitmap b in pages) b?.Dispose(); }
                    }
                    ++lease.Users;
                    _atlasKey = key; _atlas = lease.Data; _atlasPages = lease.Pages;
                }
            }
            catch (Exception e) { AtlasProblem = "Atlas 를 읽다 실패: " + e.Message; Console.Error.WriteLine("map atlas not used: " + e.Message); }
        }

        // ------------------------------------------------------------------ 지면

        /// <summary>타일 종류의 그림(TilePx x TilePx, ARGB). 스프라이트가 없으면 null(색으로 굽는다).</summary>
        private int[] TilePixels(ushort id)
        {
            int[] px;
            if (_tilePx.TryGetValue(id, out px)) return px;
            px = null;
            TileDef d = _map.FindTileDef(id);
            AtlasRect r;
            if (d != null && _atlas != null && _atlasPages != null && !string.IsNullOrEmpty(d.Sprite) && _atlas.Sprites.TryGetValue(d.Sprite, out r))
            {
                int tp = _terrainTilePx;
                using (Bitmap tile = new Bitmap(tp, tp, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(tile))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        // Isolate the sprite before bicubic downsampling; adjacent atlas sprites
                        // must not contribute to the terrain border.
                        using (Bitmap isolated = new Bitmap(r.W, r.H, PixelFormat.Format32bppArgb))
                        {
                            using (Graphics copy = Graphics.FromImage(isolated))
                            {
                                copy.CompositingMode = CompositingMode.SourceCopy;
                                copy.InterpolationMode = InterpolationMode.NearestNeighbor;
                                copy.PixelOffsetMode = PixelOffsetMode.Half;
                                lock (AtlasGate) copy.DrawImage(_atlasPages[r.Page], new Rectangle(0, 0, r.W, r.H), new Rectangle(r.X, r.Y, r.W, r.H), GraphicsUnit.Pixel);
                            }
                            using (ImageAttributes attr = new ImageAttributes())
                            {
                                attr.SetWrapMode(WrapMode.TileFlipXY);
                                // Finer spring vegetation and dirt detail, without changing world tile size.
                                // Use an integer repeat so both opposite edges retain the same phase.
                                int repeat = _map.ZoneId == 1 && (id == 1 || id == 2 || id == 3) ? 2 : 1;
                                int cell = tp / repeat;
                                for (int iy = 0; iy < repeat; ++iy)
                                    for (int ix = 0; ix < repeat; ++ix)
                                        g.DrawImage(isolated, new Rectangle(ix * cell, iy * cell, cell, cell),
                                            0, 0, r.W, r.H, GraphicsUnit.Pixel, attr);
                            }
                        }
                    }
                    BitmapData bd = tile.LockBits(new Rectangle(0, 0, tp, tp), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        px = new int[tp * tp];
                        for (int y = 0; y < tp; ++y) Marshal.Copy(IntPtr.Add(bd.Scan0, y * bd.Stride), px, y * tp, tp);
                    }
                    finally { tile.UnlockBits(bd); }
                    for (int i = 0; i < px.Length; ++i) px[i] |= unchecked((int)0xFF000000);        // 타일은 항상 불투명
                }
            }
            // WV14B5: mild periodic detail enhancement, once per cached HQ tile.
            // Wrap neighbours to preserve repeatable edges; do not sharpen water or bridge art.
            if (px != null && _map.ZoneId == 1 && _terrainTilePx >= 64 && id >= 1 && id <= 5)
                EnhanceTerrainDetail(px, _terrainTilePx);
            _tilePx[id] = px;
            return px;
        }

        private static void EnhanceTerrainDetail(int[] pixels, int side)
        {
            var source = (int[])pixels.Clone();
            for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                int i = y * side + x;
                int l = source[y * side + (x + side - 1) % side];
                int r = source[y * side + (x + 1) % side];
                int u = source[((y + side - 1) % side) * side + x];
                int d = source[((y + 1) % side) * side + x];
                int result = unchecked((int)0xFF000000);
                for (int shift = 0; shift <= 16; shift += 8)
                {
                    int c = (source[i] >> shift) & 255;
                    int mean = (((l >> shift) & 255) + ((r >> shift) & 255) +
                                ((u >> shift) & 255) + ((d >> shift) & 255) + 2) / 4;
                    int delta = Math.Clamp((c - mean) / 4, -8, 8);
                    result |= Math.Clamp(c + delta, 0, 255) << shift;
                }
                pixels[i] = result;
            }
        }

        // WV14B1: soften convex water corners in baked art only; never change collision.
        private static void SmoothEasternShore(MapFile map, int cx, int cy, int tp, int[] pixels, Func<ushort, int[]> provider)
        {
            if (map.ZoneId != 1 || map.TileSize != 2f) return;
            int n = MapBaker.ChunkTiles, side = n * tp;
            int startX = Math.Max(0, 200 - cx * n), endX = Math.Min(n - 1, Math.Min(240, map.Width - 2) - cx * n);
            int startY = Math.Max(0, 95 - cy * n), endY = Math.Min(n - 1, Math.Min(150, map.Height - 2) - cy * n);
            for (int ly = startY; ly <= endY; ly++)
            for (int lx = startX; lx <= endX; lx++)
            {
                int x = cx*n+lx, y = cy*n+ly;
                if (map.TileAt(x,y) != 6) continue;
                for (int dy = -1; dy <= 1; dy += 2)
                for (int dx = -1; dx <= 1; dx += 2)
                {
                    ushort a = map.TileAt(x+dx,y), b = map.TileAt(x,y+dy);
                    if (a != b || (a != 1 && a != 3 && a != 4 && a != 5)) continue;
                    var dry = provider(a);
                    if (dry == null || dry.Length != tp*tp) continue;
                    int half = tp/2;
                    for (int j=0; j<half; j++)
                    for (int i=0; i<half; i++)
                    {
                        float u=(i+.5f)/half, v=(j+.5f)/half;
                        float weight=Math.Clamp((.72f-u-v)*2f,0f,.72f);
                        if (weight <= 0f) continue;
                        int px=dx<0?i:tp-1-i, py=dy<0?j:tp-1-j;
                        int index=(ly*tp+py)*side+lx*tp+px;
                        int c=pixels[index], d=dry[py*tp+px];
                        int r=(int)(((c>>16)&255)*(1-weight)+((d>>16)&255)*weight);
                        int g=(int)(((c>>8)&255)*(1-weight)+((d>>8)&255)*weight);
                        int bl=(int)((c&255)*(1-weight)+(d&255)*weight);
                        pixels[index]=unchecked((int)0xff000000)|(r<<16)|(g<<8)|bl;
                    }
                }
            }
        }

        private Bitmap Bake(int cx, int cy)
        {
            var pixels = MapBaker.BakeChunk(_map, cx, cy, _provider, _terrainTilePx);
            SmoothEasternShore(_map, cx, cy, _terrainTilePx, pixels, _provider);
            return BitmapFromPixels(pixels);
        }

        private Bitmap BitmapFromPixels(int[] px) => BitmapFromPixels(px, _terrainTilePx);

        private int[] PreviewPixels(ushort id)
        {
            if (_previewTiles.TryGetValue(id, out var cached)) return cached;
            var src = TilePixels(id);
            if (src == null) return null;
            int step = _terrainTilePx / PreviewTilePx;
            var dst = new int[PreviewTilePx * PreviewTilePx];
            for (int y = 0; y < PreviewTilePx; y++)
                for (int x = 0; x < PreviewTilePx; x++)
                {
                    int r = 0, g = 0, b = 0;
                    for (int j = 0; j < step; j++)
                        for (int i = 0; i < step; i++)
                        {
                            int c = src[(y * step + j) * _terrainTilePx + x * step + i];
                            r += (c >> 16) & 255; g += (c >> 8) & 255; b += c & 255;
                        }
                    int n = step * step;
                    dst[y * PreviewTilePx + x] = unchecked((int)0xff000000) | ((r / n) << 16) | ((g / n) << 8) | (b / n);
                }
            return _previewTiles[id] = dst;
        }

        private Baked PreviewChunk(long key, int cx, int cy)
        {
            if (!_previewChunks.TryGetValue(key, out var b))
                {
                var pixels = MapBaker.BakeChunk(_map, cx, cy, PreviewPixels, PreviewTilePx);
                SmoothEasternShore(_map, cx, cy, PreviewTilePx, pixels, PreviewPixels);
                _previewChunks[key] = b = new Baked { Bmp = BitmapFromPixels(pixels, PreviewTilePx) };
            }
            b.Used = _tick;
            return b;
        }

        private void TrimPreviews(int keep)
        {
            if (_previewChunks.Count <= keep) return;
            _trimCandidates.Clear();
            try
            {
                foreach (var pair in _previewChunks) _trimCandidates.Add(pair);
                _trimCandidates.Sort((a, b) => a.Value.Used.CompareTo(b.Value.Used));
                foreach (var pair in _trimCandidates)
                {
                    if (_previewChunks.Count <= keep) break;
                    ReleaseSceneImage(pair.Value.Bmp); _previewChunks.Remove(pair.Key);
                }
            }
            finally { _trimCandidates.Clear(); }
        }

        private Bitmap BitmapFromPixels(int[] px, int tilePx)
        {
            int side = MapBaker.ChunkTiles * tilePx;
            Bitmap bmp = new Bitmap(side, side, PixelFormat.Format32bppPArgb);
            try
            {
                BitmapData bd = bmp.LockBits(new Rectangle(0, 0, side, side), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                try { for (int y = 0; y < side; ++y) Marshal.Copy(px, y * side, IntPtr.Add(bd.Scan0, y * bd.Stride), side); }
                finally { bmp.UnlockBits(bd); }
                return bmp;
            }
            catch { bmp.Dispose(); throw; }
        }

        /// <summary>keep 개를 넘으면 오래 안 쓴 청크부터 버린다. 이번 프레임에 그린 청크는 버리지 않는다.</summary>
        private void Trim(int keep)
        {
            if (_chunks.Count <= keep) return;
            _trimCandidates.Clear();
            foreach (var kv in _chunks) if (kv.Value.Used < _tick) _trimCandidates.Add(kv);
            _trimCandidates.Sort((a, b) => a.Value.Used.CompareTo(b.Value.Used));
            foreach (var kv in _trimCandidates)
            {
                if (_chunks.Count <= keep) break;
                ReleaseSceneImage(kv.Value.Bmp); _chunks.Remove(kv.Key);
            }
            _trimCandidates.Clear();
        }

        /// <summary>
        /// 보이는 지면을 그린다. 보이는 청크는 시간 예산(프레임당 약 10ms, 첫 프레임 60ms) 안에서 모두 굽고, 못 구운 곳과 아주 멀리 축소해 청크가 너무 많은 때는
        /// 개요 그림(칸당 1픽셀)을 바탕으로 깔아 빈칸이 보이지 않게 한다. 남는 시간에는 화면 바로 바깥 청크를 하나 미리 굽는다.
        /// </summary>
        public void DrawEnvironmentGround(IGfx g, ViewState v, long now, WeatherState weather, Entity me = null, PetFollow pet = null)
        {
            _environmentWeather = weather;
            _airActor = me != null && !me.Dead;
            _airPet = pet != null;
            if (_airActor) { me.PosAt(now,out float ax,out float ay); _airActorX=v.ToScreenX(ax); _airActorY=v.ToScreenY(ay); }
            if (_airPet) { _airPetX=v.ToScreenX(pet.X); _airPetY=v.ToScreenY(pet.Y); }
            _bambooFrameNow = now;
            _bambooLeafBudget = v.Settings.Quality == GfxQuality.High ? 48 : v.Settings.Quality == GfxQuality.Medium ? 16 : 0;
            _bambooBendBudget = v.Settings.Quality == GfxQuality.High ? (v.Scale >= 8 ? 48 : v.Scale >= 5 ? 24 : 0) : 0;
            _silhouetteBudget = v.Settings.Quality == GfxQuality.High ? 96 : 0;
            _ambientPatchBudget = HqShadows && _map.ZoneId == 1 ?
                (v.Settings.Quality == GfxQuality.High ? 64 : v.Settings.Quality == GfxQuality.Medium ? 24 : 0) : 0;
            _forestAtmosphereBudget = v.Settings.Quality == GfxQuality.High ? 48 : v.Settings.Quality == GfxQuality.Medium ? 16 : 0;
            _particleBudget = v.Settings.Quality == GfxQuality.High ? 384 : v.Settings.Quality == GfxQuality.Medium ? 128 : 0;
            _summerLightBudget = v.Settings.Quality == GfxQuality.High ? 48 : v.Settings.Quality == GfxQuality.Medium ? 20 : 0;
            _summerAirBudget = v.Settings.Quality == GfxQuality.High ? 48 : v.Settings.Quality == GfxQuality.Medium ? 16 : 0;
            if (_map.ZoneId == 1 && v.Scale < 8)
            {
                _summerAirBudget /= 2; _bambooLeafBudget /= 2;
                // WV13M: reduce optional atmosphere and silhouette work at distant zoom.
                _forestAtmosphereBudget /= 2; _silhouetteBudget /= 2;
            }
            if (_map.ZoneId == 1 || _map.ZoneId == 2)
            {
                DrawSummerWater(g, v, now, me, pet);
                if (_map.ZoneId == 1)
                {
                    DrawSvWater(g, v, now);
                    DrawNorthwestLakeMotion(g, v, now);
                    DrawNorthwestWaterfallMotion(g, v, now);
                    DrawSpringWaterPetals(g, v, now);
                    DrawFirstHuntAir(g, v, now);
                    DrawBambooGardenWater(g, v, now);
                    DrawGardenNightReflection(g, v, now);
                }
            }
            else MapEnvironment.Water(g, v, _map, _res, now);
        }

        // NW13-J2: world-anchored motion over the authored NorthwestSpringVillage image.
        private readonly bool _northwestWaterfallMotion;
        private string _northwestMotionDir;
        private readonly string _svDir;
        private readonly bool _svEnabled;
        private Bitmap[] _svForeground;
        private bool _svAttempted;
        private static readonly float[][] SvBounds = {
            new float[] { 232.625f, 190f, 37.0625f, 17.3125f, 207.875f },
            new float[] { 185.375f, 214.125f, 24.6875f, 24.0625f, 237.75f },
            new float[] { 288.625f, 209.875f, 29.1875f, 27.4375f, 237.125f },
            new float[] { 180f, 245.875f, 28.1875f, 28.5625f, 274.25f },
            new float[] { 294.875f, 246.25f, 25.125f, 27.6875f, 273.75f },
            new float[] { 202.625f, 192.625f, 12.5625f, 15.6875f, 208.125f },
            new float[] { 196.125f, 271.5f, 19.0625f, 19.3125f, 290.625f },
            new float[] { 296.375f, 270.25f, 23.625f, 20.5625f, 290.625f }
        };
        private Bitmap[] _nwForeground;
        private bool _nwForegroundAttempted;
        private static readonly float[][] NwForegroundBounds = {
            new float[] { 56.25f, 68f, 44.375f, 19.625f, 87.5f },
            new float[] { 19.75f, 78f, 30.125f, 18.875f, 96.75f },
            new float[] { 108.5f, 78f, 31.625f, 19.875f, 97.75f },
            new float[] { 3.875f, 55.875f, 27.625f, 30.125f, 85.5f },
            new float[] { 119.125f, 46.375f, 29.875f, 25.875f, 71.75f },
            new float[] { 4.375f, 95.875f, 26.375f, 24.625f, 120f },
            new float[] { 0f, 0.875f, 21.25f, 23.125f, 23.5f },
            new float[] { 131.875f, 18.875f, 21.125f, 21.625f, 40f }
        };
        public int NorthwestForegroundCount => _map.ZoneId == 1 ? NwForegroundBounds.Length + (_svEnabled ? SvBounds.Length : 0) : 0;
        public float[] NorthwestForegroundBounds(int index) => index < NwForegroundBounds.Length ? NwForegroundBounds[index] : SvBounds[index-NwForegroundBounds.Length];
        private readonly float[] _svFade = new float[SvBounds.Length];
        private readonly long[] _svFadeTime = new long[SvBounds.Length];
        private readonly bool[] _svFadeSeen = new bool[SvBounds.Length];
        private ImageAttributes SvForegroundFade(int index, float heroX, float heroY, long now)
        {
            var b = SvBounds[index];
            bool behind = float.IsFinite(heroX) && float.IsFinite(heroY) &&
                heroX >= b[0] - .5f && heroX <= b[0] + b[2] + .5f &&
                heroY >= b[1] && heroY <= b[4];
            float target = behind ? .35f : 1f;
            long dt = now - _svFadeTime[index];
            float alpha = _svFade[index];
            if (!_svFadeSeen[index] || dt < 0 || dt > 500) alpha = target;
            else {
                float step = dt / (behind ? 180f : 260f);
                alpha = alpha < target ? Math.Min(target, alpha + step) : Math.Max(target, alpha - step);
            }
            _svFade[index] = alpha; _svFadeTime[index] = now; _svFadeSeen[index] = true;
            int level = Math.Clamp((int)Math.Round(alpha * 32f), 0, 32);
            if (level == 32) return null;
            if (_smoothFadeAttrs[level] == null) {
                var attr = new ImageAttributes(); var matrix = new ColorMatrix();
                matrix.Matrix33 = level / 32f; GfxAttr.SetColorMatrix(attr, matrix);
                _smoothFadeAttrs[level] = attr;
            }
            return _smoothFadeAttrs[level];
        }
        public void DrawNorthwestForeground(IGfx g, ViewState v, int index, float heroX = float.NaN, float heroY = float.NaN, long now = 0)
        {
            if (_map.ZoneId != 1) return;
            if (index >= NwForegroundBounds.Length) {
                DrawSvForeground(g, v, index-NwForegroundBounds.Length, heroX, heroY, now); return;
            }
            if (!_nwForegroundAttempted)
            {
                _nwForegroundAttempted = true;
                var images = new Bitmap[NwForegroundBounds.Length];
                for (int i = 0; i < images.Length; ++i)
                {
                    try
                    {
                        using (var src = new Bitmap(Path.Combine(Path.GetDirectoryName(_northwestMotionDir), "Foreground", $"{i:D2}.png")))
                            images[i] = src.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format32bppArgb);
                    }
                    catch (Exception ex) { Console.Error.WriteLine("NW foreground " + i + ": " + ex.Message); }
                }
                _nwForeground = images;
            }
            if (_nwForeground == null || _nwForeground[index] == null) return;
            var b = NwForegroundBounds[index];
            float x = v.ToScreenX(b[0]), y = v.ToScreenY(b[1]);
            g.DrawImage(_nwForeground[index], x, y, v.ToScreenX(b[0]+b[2])-x, v.ToScreenY(b[1]+b[3])-y);
        }

        // SV14-15: one texture per effect, preserving original draw order.
        private Bitmap _svFountainAtlas, _svFallAtlas, _svForegroundAtlas;
        private bool _svFountainAtlasAttempted, _svFallAtlasAttempted, _svForegroundAtlasAttempted;
        private readonly PointF[] _svAtlasQuad = new PointF[3];
        private static readonly Rectangle[] SvFountainFramesRects = {
            new Rectangle(4,4,320,212),
            new Rectangle(332,4,320,212),
            new Rectangle(660,4,320,212),
            new Rectangle(988,4,320,212),
            new Rectangle(1316,4,320,212),
            new Rectangle(1644,4,320,212),
            new Rectangle(4,224,320,212),
            new Rectangle(332,224,320,212),
            new Rectangle(660,224,320,212),
            new Rectangle(988,224,320,212),
            new Rectangle(1316,224,320,212),
            new Rectangle(1644,224,320,212),
            new Rectangle(4,444,320,212),
            new Rectangle(332,444,320,212),
            new Rectangle(660,444,320,212),
            new Rectangle(988,444,320,212),
            new Rectangle(1316,444,320,212),
            new Rectangle(1644,444,320,212),
            new Rectangle(4,664,320,212),
            new Rectangle(332,664,320,212),
            new Rectangle(660,664,320,212),
            new Rectangle(988,664,320,212),
            new Rectangle(1316,664,320,212),
            new Rectangle(1644,664,320,212),
        };
        private static readonly Rectangle[] SvWaterfallFramesRects = {
            new Rectangle(4,4,180,224),
            new Rectangle(192,4,180,224),
            new Rectangle(380,4,180,224),
            new Rectangle(568,4,180,224),
            new Rectangle(756,4,180,224),
            new Rectangle(944,4,180,224),
            new Rectangle(4,236,180,224),
            new Rectangle(192,236,180,224),
            new Rectangle(380,236,180,224),
            new Rectangle(568,236,180,224),
            new Rectangle(756,236,180,224),
            new Rectangle(944,236,180,224),
            new Rectangle(4,468,180,224),
            new Rectangle(192,468,180,224),
            new Rectangle(380,468,180,224),
            new Rectangle(568,468,180,224),
            new Rectangle(756,468,180,224),
            new Rectangle(944,468,180,224),
            new Rectangle(4,700,180,224),
            new Rectangle(192,700,180,224),
            new Rectangle(380,700,180,224),
            new Rectangle(568,700,180,224),
            new Rectangle(756,700,180,224),
            new Rectangle(944,700,180,224),
        };
        private static readonly Rectangle[] SvForegroundRects = {
            new Rectangle(4,4,593,277),
            new Rectangle(4,289,395,385),
            new Rectangle(407,289,467,439),
            new Rectangle(4,736,451,457),
            new Rectangle(463,736,402,443),
            new Rectangle(605,4,201,251),
            new Rectangle(4,1201,305,309),
            new Rectangle(317,1201,378,329),
        };
        // SV17: retain offscreen pages briefly to avoid reload churn near view edges.
        private const long SvIdleMs = 30000;
        private WeakReference<ISvImageCacheRelease> _sceneImageCache;
        private void ReleaseSceneImage(Bitmap image)
        {
            if (image == null) return;
            try {
                if (_sceneImageCache != null && _sceneImageCache.TryGetTarget(out var cache))
                    cache.ReleaseCachedImage(image);
            } finally { image.Dispose(); }
        }
        private long _svFountainSeen, _svFallSeen, _svForegroundSeen;
        private static void TrimSvPage(IGfx g, long now, long seen, ref Bitmap atlas, ref bool atlasAttempted,
            ref Bitmap[] fallback, ref bool fallbackAttempted)
        {
            if (now - seen < SvIdleMs || (!atlasAttempted && !fallbackAttempted && atlas == null && fallback == null)) return;
            ReleaseSvImage(g, atlas); atlas = null; atlasAttempted = false;
            if (fallback != null) foreach (var image in fallback) ReleaseSvImage(g, image);
            fallback = null; fallbackAttempted = false;
        }
        private static void ReleaseSvImage(IGfx g, Bitmap image)
        {
            if (image == null) return;
            try { if (g is ISvImageCacheRelease cache) cache.ReleaseCachedImage(image); }
            finally { image.Dispose(); }
        }
        private void TrimSvPages(IGfx g)
        {
            if (!_svEnabled) return;
            long now = Environment.TickCount64;
            TrimSvPage(g, now, _svFountainSeen, ref _svFountainAtlas, ref _svFountainAtlasAttempted, ref _svFountainFrames, ref _svFountainAttempted);
            TrimSvPage(g, now, _svFallSeen, ref _svFallAtlas, ref _svFallAtlasAttempted, ref _svFallFrames, ref _svFallAttempted);
            TrimSvPage(g, now, _svForegroundSeen, ref _svForegroundAtlas, ref _svForegroundAtlasAttempted, ref _svForeground, ref _svAttempted);
        }
        private bool TryDrawSvAtlas(IGfx g, ViewState v, string folder, Rectangle[] rects, int index,
            float x, float y, float w, float h, ref Bitmap atlas, ref bool attempted, ImageAttributes attributes = null)
        {
            if (!attempted) {
                attempted = true;
                try {
                    using (var src = new Bitmap(Path.Combine(_svDir, "Atlases", "Atlas_" + folder + ".png"))) {
                        foreach (var r in rects)
                            if (r.Right > src.Width || r.Bottom > src.Height) throw new InvalidDataException("SV atlas bounds");
                        atlas = src.Clone(new Rectangle(0,0,src.Width,src.Height), PixelFormat.Format32bppArgb);
                    }
                } catch (Exception ex) { Console.Error.WriteLine("SV atlas " + folder + ": " + ex.Message); }
            }
            if (atlas == null) return false;
            float l=v.ToScreenX(x), t=v.ToScreenY(y), rgt=v.ToScreenX(x+w), bot=v.ToScreenY(y+h);
            var mode=g.CompositingMode;
            try {
                g.CompositingMode=CompositingMode.SourceOver;
                _svAtlasQuad[0]=new PointF(l,t); _svAtlasQuad[1]=new PointF(rgt,t); _svAtlasQuad[2]=new PointF(l,bot);
                if (DirectAtlas && g is IMapAtlasGfx direct && direct.TryDrawAtlas(atlas, rects[index], _svAtlasQuad, false, attributes)) return true;
                var r=rects[index];
                g.DrawImage(atlas,new RectangleF(l,t,rgt-l,bot-t),new RectangleF(r.X,r.Y,r.Width,r.Height),GraphicsUnit.Pixel,attributes);
                return true;
            } finally { g.CompositingMode=mode; }
        }
        private void DrawSvForeground(IGfx g, ViewState v, int index, float heroX, float heroY, long now)
        {
            if (!_svEnabled || index < 0 || index >= SvBounds.Length) return;
            var bounds = SvBounds[index];
            if (v.ToWorldX(v.Width) < bounds[0] || v.ToWorldX(0) > bounds[0]+bounds[2] ||
                v.ToWorldY(v.Height) < bounds[1] || v.ToWorldY(0) > bounds[1]+bounds[3]) return;
            _svForegroundSeen = Environment.TickCount64;
            var fade = SvForegroundFade(index, heroX, heroY, now);
            if (TryDrawSvAtlas(g,v,"Foreground",SvForegroundRects,index,bounds[0],bounds[1],bounds[2],bounds[3],ref _svForegroundAtlas,ref _svForegroundAtlasAttempted,fade)) return;
            if (!_svAttempted) {
                _svAttempted = true; _svForeground = new Bitmap[SvBounds.Length];
                for (int i=0; i<SvBounds.Length; i++) try {
                    using (var src = new Bitmap(Path.Combine(_svDir, "Foreground", $"{i:D2}.png")))
                        _svForeground[i] = src.Clone(new Rectangle(0,0,src.Width,src.Height), PixelFormat.Format32bppArgb);
                } catch (Exception ex) { Console.Error.WriteLine("SV foreground: " + ex.Message); }
            }
            if (_svForeground[index] == null) return;
            var b = SvBounds[index]; float x=v.ToScreenX(b[0]), y=v.ToScreenY(b[1]);
            var image = _svForeground[index];
            g.DrawImage(image, new RectangleF(x,y,v.ToScreenX(b[0]+b[2])-x,v.ToScreenY(b[1]+b[3])-y),
                new RectangleF(0,0,image.Width,image.Height), GraphicsUnit.Pixel, fade);
        }
        // SV10: masked water texture loops, loaded only when the effect enters view.
        private Bitmap[] _svFountainFrames, _svFallFrames;
        private bool _svFountainAttempted, _svFallAttempted;
        private void DrawSvFrame(IGfx g, ViewState v, long now, string folder,
            float x, float y, float w, float h, ref Bitmap[] frames, ref bool attempted)
        {
            if (v.ToWorldX(v.Width) < x || v.ToWorldX(0) > x+w ||
                v.ToWorldY(v.Height) < y || v.ToWorldY(0) > y+h) return;
            int atlasIndex = (int)((now / 50 % 24 + 24) % 24);
            if (v.Settings.Quality == GfxQuality.Medium) atlasIndex = atlasIndex / 2 * 2;
            if (folder == "FountainFrames") {
                _svFountainSeen = Environment.TickCount64;
                if (TryDrawSvAtlas(g,v,folder,SvFountainFramesRects,atlasIndex,x,y,w,h,ref _svFountainAtlas,ref _svFountainAtlasAttempted)) return;
            } else if (folder == "WaterfallFrames") {
                _svFallSeen = Environment.TickCount64;
                if (TryDrawSvAtlas(g,v,folder,SvWaterfallFramesRects,atlasIndex,x,y,w,h,ref _svFallAtlas,ref _svFallAtlasAttempted)) return;
            }
            if (!attempted) {
                attempted = true;
                var loaded = new Bitmap[24];
                try {
                    for (int i=0; i<loaded.Length; i++)
                        using (var src = new Bitmap(Path.Combine(_svDir, folder, $"{i:D2}.png")))
                            loaded[i] = src.Clone(new Rectangle(0,0,src.Width,src.Height), PixelFormat.Format32bppArgb);
                    frames = loaded;
                } catch (Exception ex) {
                    foreach (var img in loaded) img?.Dispose();
                    Console.Error.WriteLine("SV water " + folder + ": " + ex.Message);
                }
            }
            if (frames == null) return;
            int index = (int)((now / 50 % 24 + 24) % 24);
            if (v.Settings.Quality == GfxQuality.Medium) index = index / 2 * 2;
            var mode = g.CompositingMode;
            try {
                g.CompositingMode = CompositingMode.SourceOver;
                float sx=v.ToScreenX(x), sy=v.ToScreenY(y);
                g.DrawImage(frames[index],sx,sy,v.ToScreenX(x+w)-sx,v.ToScreenY(y+h)-sy);
            } finally { g.CompositingMode = mode; }
        }
        private void DrawSvWater(IGfx g, ViewState v, long now)
        {
            if (!_svEnabled || !v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low || v.Scale < 3) return;
            DrawSvFrame(g, v, now, "FountainFrames", 240.0f, 225.5f, 20.0f, 13.25f, ref _svFountainFrames, ref _svFountainAttempted);
            DrawSvFrame(g, v, now, "WaterfallFrames", 300.625f, 190.0f, 11.25f, 14.0f, ref _svFallFrames, ref _svFallAttempted);
            float scale=(float)v.Scale;
            // Anchors measured against the 140 x 110 landscape, not the old plaza.
            float[,] jets = { {250f,228f,250f,237f}, {247f,231f,244f,237f},
                {253f,231f,256f,237f}, {250f,234f,250f,239f},
                {305f,192f,302f,202f}, {307f,192f,305f,202f}, {309f,192f,308f,202f} };
            for (int j=0;j<jets.GetLength(0);j++) {
                float ax=jets[j,0], ay=jets[j,1], bx=jets[j,2], by=jets[j,3];
                if (v.ToWorldX(v.Width)<Math.Min(ax,bx)-2 || v.ToWorldX(0)>Math.Max(ax,bx)+2 ||
                    v.ToWorldY(v.Height)<ay-2 || v.ToWorldY(0)>by+2) continue;
                for (int i=0;i<5 && _particleBudget>0;i++) {
                    float f=(float)((now/650.0+i/5.0+j*.13)%1.0), e=Math.Min(1f,f+.09f);
                    float x=ax+(bx-ax)*f, y=ay+(by-ay)*f;
                    float xx=ax+(bx-ax)*e, yy=ay+(by-ay)*e;
                    int a=(int)(100*Math.Sin(f*Math.PI));
                    g.DrawLine(_res.Pen(a,222,249,255,Math.Max(1f,scale*.07f)),v.ToScreenX(x),v.ToScreenY(y),v.ToScreenX(xx),v.ToScreenY(yy));
                    _particleBudget--;
                }
            }
            for (int k=0;k<2;k++) {
                float wx=k==0?250f:305f, wy=k==0?237f:203f;
                if (v.ToWorldX(v.Width)<wx-5 || v.ToWorldX(0)>wx+5 || v.ToWorldY(v.Height)<wy-3 || v.ToWorldY(0)>wy+3) continue;
                for (int i=0;i<4 && _particleBudget>0;i++) {
                    float f=(float)((now/1300.0+i/4.0)%1.0), r=(.4f+f*3f)*scale;
                    g.DrawArc(_res.Pen((int)(85*(1-f)),210,247,255,1f),v.ToScreenX(wx)-r,v.ToScreenY(wy)-r*.25f,r*2,r*.5f,0,360);
                    _particleBudget--;
                }
            }
        }
        private Bitmap[] _northwestFrames;
        private bool _northwestFramesAttempted;
        private void DrawNorthwestAnimatedTexture(IGfx g, ViewState v, long now)
        {
            if (!_northwestFramesAttempted)
            {
                _northwestFramesAttempted = true;
                var frames = new Bitmap[24];
                try {
                    for (int i=0; i<frames.Length; i++) {
                        using (var src = new Bitmap(Path.Combine(_northwestMotionDir, $"{i:D2}.png")))
                            frames[i] = src.Clone(new Rectangle(0,0,src.Width,src.Height), PixelFormat.Format32bppArgb);
                    }
                    _northwestFrames = frames;
                } catch { foreach (var frame in frames) frame?.Dispose(); }
            }
            if (_northwestFrames == null) return;
            int index = (int)((now / 42 % 24 + 24) % 24);
            var mode = g.CompositingMode;
            try {
                g.CompositingMode = CompositingMode.SourceOver;
                float x = v.ToScreenX(68.75f), y = v.ToScreenY(6f);
                g.DrawImage(_northwestFrames[index], x, y, v.ToScreenX(91f)-x, v.ToScreenY(33.75f)-y);
            } finally { g.CompositingMode = mode; }
        }
        // NW13-J5: masked, precomputed surface glints, before waterfall impact effects.
        private Bitmap[] _northwestLakeFrames;
        private bool _northwestLakeAttempted;
        private void DrawNorthwestLakeMotion(IGfx g, ViewState v, long now)
        {
            if (!_northwestWaterfallMotion || !v.Settings.DrawAir ||
                v.Settings.Quality == GfxQuality.Low || v.Scale < 3) return;
            if (v.ToWorldX(v.Width) < 24f || v.ToWorldX(0) > 128f ||
                v.ToWorldY(v.Height) < 30f || v.ToWorldY(0) > 63f) return;
            if (!_northwestLakeAttempted)
            {
                _northwestLakeAttempted = true;
                var frames = new Bitmap[24];
                try {
                    for (int i = 0; i < frames.Length; i++)
                        using (var src = new Bitmap(Path.Combine(Path.GetDirectoryName(_northwestMotionDir), "LakeFrames", $"{i:D2}.png")))
                            frames[i] = src.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format32bppArgb);
                    _northwestLakeFrames = frames;
                } catch { foreach (var frame in frames) frame?.Dispose(); }
            }
            if (_northwestLakeFrames == null) return;
            int index = (int)((now / 100 % 24 + 24) % 24);
            if (v.Settings.Quality == GfxQuality.Medium) index = index / 2 * 2;
            var mode = g.CompositingMode;
            try {
                g.CompositingMode = CompositingMode.SourceOver;
                float x = v.ToScreenX(24f), y = v.ToScreenY(30f);
                g.DrawImage(_northwestLakeFrames[index], x, y, v.ToScreenX(128f)-x, v.ToScreenY(63f)-y);
            } finally { g.CompositingMode = mode; }
        }

        private void DrawNorthwestWaterfallMotion(IGfx g, ViewState v, long now)
        {
            if (!_northwestWaterfallMotion || !v.Settings.DrawAir ||
                v.Settings.Quality == GfxQuality.Low || v.Scale < 3) return;
            if (v.ToWorldX(v.Width) < 60f || v.ToWorldX(0) > 100f ||
                v.ToWorldY(v.Height) < 8f || v.ToWorldY(0) > 44f) return;
            DrawNorthwestAnimatedTexture(g, v, now);
            bool high = v.Settings.Quality == GfxQuality.High;
            float scale = (float)v.Scale;
            // NW13-J4: short-lived irregular foam patches at the painted impact pool.
            int foam = high ? 28 : 12;
            for (int i = 0; i < foam && _particleBudget > 0; i++)
            {
                double phase = now / (850.0 + (i % 7) * 95.0) + i * .61803398875;
                float f = (float)(phase - Math.Floor(phase));
                float envelope = (float)Math.Sin(f * Math.PI);
                float side = ((i * 13 % 29) / 28f - .5f) * 2f;
                float wx = 80f + side * (3.5f + 5f * f);
                float wy = 31.5f + 3.2f * f + (i % 4) * .35f;
                float rx = Math.Max(.8f, scale * (.22f + .75f * f));
                float ry = Math.Max(.5f, rx * (.20f + .07f * (i % 3)));
                int alpha = 8 * (int)(18f * envelope * (1f - .45f * f));
                if (alpha <= 0) continue;
                float x = v.ToScreenX(wx), y = v.ToScreenY(wy);
                g.FillEllipse(_res.Brush(alpha, 213, 245, 252), x-rx, y-ry, rx*2f, ry*2f);
                _particleBudget--;
            }
            int rings = high ? 6 : 3;
            for (int i = 0; i < rings && _particleBudget > 0; i++)
            {
                double phase = now / 2100.0 + i / (double)rings;
                float f = (float)(phase - Math.Floor(phase));
                float r = (2f + 10f * f) * scale;
                int a = 8 * (int)(12f * (1f-f) * Math.Min(1f, f*8f));
                if (a <= 0) continue;
                g.DrawArc(_res.Pen(a, 218, 247, 252, 1f), v.ToScreenX(80f)-r,
                    v.ToScreenY(32f+2f*f)-r*.22f, r*2f, r*.44f, 8f, 164f);
                _particleBudget--;
            }
            int spray = high ? 44 : 18;
            for (int i = 0; i < spray && _particleBudget > 0; i++)
            {
                bool mist = i % 3 == 0;
                double phase = now / (mist ? 1750.0 : 620.0 + (i%4)*80.0) + i*.61803398875;
                float f = (float)(phase - Math.Floor(phase));
                float side = i%2 == 0 ? -1f : 1f;
                float wx = 80f + side*(1f + 7f*f)*(.65f+.1f*(i%4));
                float wy = 30.5f - (mist ? 3f*f : 3f*4f*f*(1f-f));
                float r = Math.Max(.65f, scale*(mist ? .65f+.9f*f : .10f+.13f*(1f-f)));
                int a = 8*(int)((mist ? 8f : 22f)*Math.Sin(f*Math.PI));
                if (a <= 0) continue;
                g.FillEllipse(_res.Brush(a, 222, 246, 252), v.ToScreenX(wx)-r,
                    v.ToScreenY(wy)-r*.45f, r*2f, r*.9f);
                _particleBudget--;
            }
            // Narrow lanes follow the actual painted water, not the dark rock gaps.
            int count = high ? 48 : 22;
            for (int i = 0; i < count && _particleBudget > 0; i++)
            {
                double phase = now / (610.0 + (i % 5) * 87.0) + i * .61803398875;
                float f = (float)(phase - Math.Floor(phase));
                float q = f * (.55f + .45f * f);
                int lane = i % 4;
                float wx = (lane == 0 ? 72.5f : lane == 1 ? 76.8f : lane == 2 ? 82.8f : 86.4f)
                    + ((i * 7 % 11) / 10f - .5f) * 1.5f;
                float wy = 10.5f + 18f * q;
                float end = Math.Min(30f, wy + 1.1f + 2.2f * q);
                int a = 8 * (int)(19f * Math.Sin(f * Math.PI));
                if (a <= 0) continue;
                g.DrawLine(_res.Pen(a, 220, 246, 255, Math.Max(1f, scale * .21f)),
                    v.ToScreenX(wx), v.ToScreenY(wy), v.ToScreenX(wx + .12f), v.ToScreenY(end));
                _particleBudget--;
            }
        }

        // Staged water garden: enable only after the runtime map contains the new roof
        // and actual water tiles. No effects on the old plaza or bridge cells.
        private bool _bambooGardenReady;
        private void DrawBambooGardenWater(IGfx g, ViewState v, long now)
        {
            if (!_bambooGardenReady || !v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low ||
                v.Scale < 5 || _particleBudget <= 0) return;
            if (v.ToWorldX(v.Width) < 366f || v.ToWorldX(0) > 414f ||
                v.ToWorldY(v.Height) < 84f || v.ToWorldY(0) > 132f) return;
            bool high = v.Settings.Quality == GfxQuality.High;
            bool night = ShadowStyle.Dark > .35f;
            float clear = 1f - .45f * Math.Clamp(_environmentWeather.Rain, 0f, 1f)
                             - .35f * Math.Clamp(_environmentWeather.Storm, 0f, 1f);
            int count = high ? 16 : 8;
            for (int i = 0; i < count && _particleBudget > 0; i++)
            {
                int k = high ? i : i * 2;
                float wx = 370f + (k % 4 < 2 ? 0f : 36f) + (k % 2) * 4f;
                float wy = 86f + (k / 4 < 2 ? 0f : 38f) + (k / 4 % 2) * 4f;
                int tx = (int)(wx / 2f), ty = (int)(wy / 2f);
                if (!SpringWaterCell(tx, ty)) continue;
                double phase = now / 3200.0 + k * .61803398875;
                float f = (float)(phase - Math.Floor(phase));
                float x = v.ToScreenX(wx + 1f), y = v.ToScreenY(wy + .35f + 1.3f * f);
                float r = v.Px(.25f + .45f * f);
                if (x+r < 0 || x-r > v.Width || y < 0 || y > v.Height) continue;
                int a = 8 * (int)(7f * clear * Math.Sin(f * Math.PI));
                if (a <= 0) continue;
                // Stylized warm glints, not a geometric reflection of the building.
                g.DrawLine(night ? _res.Pen(a, 245, 207, 132, 1f) : _res.Pen(a, 187, 239, 232, 1f),
                    x-r, y, x+r, y);
                _particleBudget--;
            }
        }

        // WV13K: cache actual water cells near each garden light, once per scene.
        private List<(int X, int Y, int Rank, int Source)> _gardenLightCells;
        private void BuildGardenLightCells()
        {
            _gardenLightCells = new List<(int, int, int, int)>();
            float tile = _map.TileSize;
            if (tile <= 0f) return;
            int source = 0;
            var nearest = new Dictionary<(int X, int Y), (float Distance, int Rank, int Source)>();
            foreach (var o in _map.Objects)
            {
                if (Math.Abs(o.X - 390f) > 32f || Math.Abs(o.Y - 108f) > 32f ||
                    !_map.Templates.TryGetValue(o.Template, out var t) ||
                    !(IsVillageLantern(t.Sprite) || t.Sprite == "spring_lantern_01" || o.Template == "bamboo_water_house_01")) continue;
                var cells = new List<(int X, int Y, float Distance)>();
                int cx = (int)Math.Floor(o.X / tile), cy = (int)Math.Floor(o.Y / tile);
                for (int y = cy - 7; y <= cy + 7; y++)
                for (int x = cx - 7; x <= cx + 7; x++)
                {
                    if (!SpringWaterCell(x, y)) continue;
                    float dx = (x + .5f) * tile - o.X, dy = (y + .5f) * tile - o.Y;
                    float d = dx * dx + dy * dy;
                    if (d <= 196f) cells.Add((x, y, d));
                }
                cells.Sort((a, b) => { int c = a.Distance.CompareTo(b.Distance); return c != 0 ? c : a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X); });
                for (int j = 0; j < Math.Min(8, cells.Count); j++)
                {
                    var c = cells[j];
                    var key = (c.X, c.Y);
                    if (!nearest.TryGetValue(key, out var old) || c.Distance < old.Distance)
                        nearest[key] = (c.Distance, j, source);
                }
                source++;
            }
            // V8E: assign shared cells to the physically nearest candidate light.
            foreach (var pair in nearest)
                _gardenLightCells.Add((pair.Key.X, pair.Key.Y, pair.Value.Rank, pair.Value.Source));
            _gardenLightCells.Sort((a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) :
                a.Source != b.Source ? a.Source.CompareTo(b.Source) : a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        }

        private void DrawGardenNightReflection(IGfx g, ViewState v, long now)
        {
            if (!_bambooGardenReady || !v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low || v.Scale < 5 || _particleBudget <= 0) return;
            float night = Math.Clamp(_environmentWeather.Night, 0f, 1f);
            float dusk = Math.Clamp(_environmentWeather.Dusk, 0f, 1f);
            float light = Math.Max(night, dusk * .35f);
            if (light < .08f) return;
            if (v.ToWorldX(v.Width) < 360f || v.ToWorldX(0) > 420f ||
                v.ToWorldY(v.Height) < 80f || v.ToWorldY(0) > 136f) return;
            float rain = Math.Clamp(_environmentWeather.Rain, 0f, 1f);
            float storm = Math.Clamp(_environmentWeather.Storm, 0f, 1f);
            float fog = Math.Clamp(_environmentWeather.Fog, 0f, 1f);
            float warm = light * (1f - .20f * rain - .25f * storm) * (1f - .45f * fog);
            float tile = _map.TileSize;
            if (tile <= 0f) return;
            if (_gardenLightCells == null) BuildGardenLightCells();
            int budget = Math.Min(_particleBudget, v.Settings.Quality == GfxQuality.High && v.Scale >= 8 ? 40 : 20);
            float margin = v.Px(tile);
            double timePhase = now / (520.0 - 180.0 * storm);
            foreach (var cell in _gardenLightCells)
            {
                if (budget <= 0) break;
                // The scene water mask is immutable; cached cells were already validated.
                float centerX = v.ToScreenX((cell.X + .5f) * tile);
                float centerY = v.ToScreenY((cell.Y + .5f) * tile);
                if (centerX + margin < 0 || centerX - margin > v.Width ||
                    centerY + margin < 0 || centerY - margin > v.Height) continue;
                double phase = timePhase + cell.Source * 1.7 + cell.Rank * .9;
                float wave = (float)Math.Sin(phase);
                float wx = (cell.X + .5f) * tile + .20f * wave;
                float wy = (cell.Y + .5f) * tile + .22f * (float)Math.Cos(phase * .73);
                float half = Math.Min(.24f + .15f * (1f + wave), tile * .5f - .28f);
                if (half <= .05f) continue;
                float x = v.ToScreenX(wx), y = v.ToScreenY(wy), r = v.Px(half);
                if (x-r < 0 || x+r > v.Width || y < 0 || y > v.Height) continue;
                int alpha = 8 * (int)(warm * (9f + 3f * wave) * (1f - cell.Rank * .085f));
                if (alpha <= 0) continue;
                g.DrawLine(_res.Pen(alpha, 255, 204, 128, 1f), x-r, y, x+r, y);
                budget--; _particleBudget--;
            }
        }

        // Sparse ground-level petals around the first hunt perimeter. Draw before actors.
        private void DrawFirstHuntAir(IGfx g, ViewState v, long now)
        {
            if (!v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low || v.Scale < 5 ||
                _particleBudget <= 0 || _summerAirBudget <= 0) return;
            const float cx = 105f, cy = 329f;
            if (v.ToWorldX(v.Width) < cx-30f || v.ToWorldX(0) > cx+30f ||
                v.ToWorldY(v.Height) < cy-30f || v.ToWorldY(0) > cy+30f) return;
            bool high = v.Settings.Quality == GfxQuality.High;
            int count = high && v.Scale >= 8 ? 16 : 6;
            float storm = Math.Clamp(_environmentWeather.Storm, 0f, 1f);
            float rain = Math.Clamp(_environmentWeather.Rain, 0f, 1f);
            float wind = (float)Math.Clamp(MapEnvironment.Wind(cx, cy, now, _environmentWeather), -2.0, 2.0);
            for (int i = 0; i < count && _particleBudget > 0 && _summerAirBudget > 0; i++)
            {
                double phase = now / 5200.0 + i * .61803398875;
                float f = (float)(phase - Math.Floor(phase));
                double angle = i * 2.3999632297 + .08 * Math.Sin(phase * 6.2831853);
                float radius = 25f + (i % 3) * 1.2f;
                float wx = cx + radius * (float)Math.Cos(angle) + wind * (f-.5f);
                float wy = cy + radius * (float)Math.Sin(angle) + .7f * (f-.5f);
                float x = v.ToScreenX(wx), y = v.ToScreenY(wy);
                float r = Math.Clamp(v.Px(.13f), .8f, 2.5f);
                ReactAir(v,ref x,ref y);
                if (x+r < 0 || x-r > v.Width || y+r < 0 || y-r > v.Height) continue;
                int a = 16 * (int)(5f * Math.Sin(f*Math.PI) * (1f-.5f*rain) * (1f-.6f*storm));
                if (a <= 0) continue;
                g.FillEllipse(_res.Brush(a, 248, 185, 205), x-r, y-r*.45f, r*2f, r*.9f);
                _particleBudget--; _summerAirBudget--;
            }
        }

        // Zone1/2 world-anchored water overlay. No per-frame textures or allocations here.
        // Static atlas geometry; GPU animates the reflection, not the source scene.
        private Bitmap BuildWaterReflection()
        {
            if (_map.ZoneId != 1 || !_bambooGardenReady || _atlas == null) return null;
            float ww = _map.Width * _map.TileSize, wh = _map.Height * _map.TileSize;
            float scale = Math.Min(2f, 1024f / Math.Max(ww, wh));
            int rw = Math.Max(1, (int)Math.Ceiling(ww * scale)), rh = Math.Max(1, (int)Math.Ceiling(wh * scale));
            var result = new Bitmap(rw, rh, PixelFormat.Format32bppPArgb);
            try {
                using (var gg = Graphics.FromImage(result)) {
                    gg.Clear(Color.Transparent);
                    gg.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    var candidates = new List<int>();
                    for (int i=0;i<_map.Objects.Count;i++) {
                        var o = _map.Objects[i];
                        if (!_map.Templates.TryGetValue(o.Template,out var t) || string.IsNullOrEmpty(t.Sprite)) continue;
                        if (Math.Abs(o.X-390f)>65f || Math.Abs(o.Y-108f)>65f) continue;
                        if (o.Template == "bamboo_water_house_01" || t.Sprite == "h07e_stone_lantern" ||
                            t.Sprite == "bamboo_house_01" ||
                            t.Sprite == "bamboo_water_pavilion_base_01" ||
                            t.Sprite=="bamboo_a" || t.Sprite=="bamboo_b" || t.Sprite=="bamboo_c" ||
                            t.Sprite.StartsWith("spring_bamboo_",StringComparison.Ordinal)) candidates.Add(i);
                    }
                    candidates.Sort((a,b)=>_map.Objects[b].Y.CompareTo(_map.Objects[a].Y));
                    var points = new PointF[3]; // Reused by synchronous Graphics.DrawImage.
                    foreach(int i in candidates) {
                        var o=_map.Objects[i]; var t=_map.Templates[o.Template];
                        var sp=Sprite(t.Sprite,o.Flip); if(sp==null) continue;
                        float w=t.Width*o.Scale,h=t.Height*o.Scale;
                        BambooVisualSize(t,o,ref w,ref h);
                        for(int k=0;k<3;k++) {
                            ObjectVisual.Corner(t,o,w,h,k,out float x,out float y);
                            points[k]=new PointF(x*rw/ww,(o.Y+(o.Y-y)*0.85f)*rh/wh);
                        }
                        gg.DrawImage(sp,points);
                    }
                }
                return result;
            } catch { result.Dispose(); throw; }
        }

        private void DrawSummerWater(IGfx g, ViewState v, long now, Entity me, PetFollow pet)
        {
            if (!v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low || v.Scale < 5) return;
            bool high = v.Settings.Quality == GfxQuality.High;
            float s = _map.TileSize, px = v.Px(s);
            if (s <= 0 || px <= 0) return;
            int x0 = Math.Max(0, (int)Math.Floor(v.ToWorldX(0) / s));
            int x1 = Math.Min(_map.Width - 1, (int)Math.Floor(v.ToWorldX(v.Width) / s));
            int y0 = Math.Max(0, (int)Math.Floor(v.ToWorldY(0) / s));
            int y1 = Math.Min(_map.Height - 1, (int)Math.Floor(v.ToWorldY(v.Height) / s));
            if (WaterGpuOverlay.Enabled && x0 <= x1 && y0 <= y1)
            {
                // Crop the offscreen pass to visible water, with a two-pixel filter margin.
                int minX=x1+1, minY=y1+1, maxX=-1, maxY=-1;
                for (int y=y0; y<=y1; y++)
                    for (int x=x0; x<=x1; x++)
                        if ((_summerWater[y*_map.Width+x] & 16) != 0) {
                            minX=Math.Min(minX,x); minY=Math.Min(minY,y);
                            maxX=Math.Max(maxX,x); maxY=Math.Max(maxY,y);
                        }
                if (maxX<minX) return;
                int left=Math.Clamp((int)Math.Floor(v.ToScreenX(minX*s))-2,0,v.Width);
                int top=Math.Clamp((int)Math.Floor(v.ToScreenY(minY*s))-2,0,v.Height);
                int right=Math.Clamp((int)Math.Ceiling(v.ToScreenX((maxX+1)*s))+2,0,v.Width);
                int bottom=Math.Clamp((int)Math.Ceiling(v.ToScreenY((maxY+1)*s))+2,0,v.Height);
                if (right<=left || bottom<=top) return;
                if (_gpuWater == null) {
                    _gpuWater = new WaterGpuOverlay();
                    try { _waterReflection = BuildWaterReflection(); }
                    catch (Exception ex) { Console.Error.WriteLine("Water reflection fallback: " + ex.Message); }
                }
                float mx = -1000f, my = -1000f;
                if (me != null && !me.Dead) me.PosAt(now, out mx, out my);
                float pxActor = pet != null ? pet.X : -1000f;
                float pyActor = pet != null ? pet.Y : -1000f;
                float wx = v.ToWorldX(left), wy = v.ToWorldY(top);
                if (_gpuWater.TryDraw(g, _summerWater, _map.Width, _map.Height, s, right-left, bottom-top,
                    wx, wy, v.ToWorldX(right)-wx, v.ToWorldY(bottom)-wy, now, high,
                    Math.Clamp(_environmentWeather.Rain, 0f, 1f), Math.Clamp(_environmentWeather.Storm, 0f, 1f), _waterReflection, mx, my, pxActor, pyActor, left, top, _environmentWeather.Night, _environmentWeather.Dusk)) return;
            }
            float rain = Math.Clamp(_environmentWeather.Rain, 0f, 1f);
            float storm = Math.Clamp(_environmentWeather.Storm, 0f, 1f);
            float light = Math.Clamp((1f - .35f * rain - .45f * storm) * (1f - .55f * Math.Clamp(_environmentWeather.Night, 0f, 1f)), .2f, 1f);
            int budget = high ? 192 : 80;
            for (int y = y0; y <= y1 && budget > 0; y++)
            for (int x = x0; x <= x1 && budget > 0; x++)
            {
                byte mask = _summerWater[y * _map.Width + x];
                if (mask == 0) continue;
                uint h = unchecked((uint)x * 374761393u + (uint)y * 668265263u);
                h = unchecked((h ^ (h >> 13)) * 1274126177u); h ^= h >> 16;
                bool ripple = h % (high ? 3u : 5u) == 0;
                bool foam = high && (mask & 15) != 0 && h % 2u == 0;
                if (!ripple && !foam) continue;
                double t = now / 2800.0 + (h & 1023) / 1024.0;
                float phase = (float)(t - Math.Floor(t));
                int a = 16 * Math.Max(1, (int)((1 + (int)(3 * Math.Sin(phase * Math.PI))) * light));
                float left = v.ToScreenX(x * s), top = v.ToScreenY(y * s);
                if (ripple)
                {
                    float cx = left + px * .5f, cy = top + px * (.22f + .56f * phase);
                    float r = px * (.12f + .23f * phase) * (1f + .2f * storm);
                    g.DrawLine(_res.Pen(a, 185, 237, 241, 1f), cx-r, cy, cx+r, cy);
                    budget--;
                    if (high && budget > 0)
                    {
                        g.DrawLine(_res.Pen(16, 220, 250, 248, 1f), cx-r*.65f, cy+px*.09f, cx+r*.65f, cy+px*.09f);
                        budget--;
                    }
                }
                if (!foam || budget <= 0) continue;
                // Foam stays inside the water tile, and never overlays a bridge tile.
                float inset = px * (.08f + .09f * phase), lo = px*.22f, hi = px*.78f;
                var pen = _res.Pen(a, 218, 245, 239, 1f);
                if ((mask & 1) != 0 && budget > 0) { g.DrawLine(pen,left+lo,top+inset,left+hi,top+inset); budget--; }
                if ((mask & 2) != 0 && budget > 0) { g.DrawLine(pen,left+lo,top+px-inset,left+hi,top+px-inset); budget--; }
                if ((mask & 4) != 0 && budget > 0) { g.DrawLine(pen,left+inset,top+lo,left+inset,top+hi); budget--; }
                if ((mask & 8) != 0 && budget > 0) { g.DrawLine(pen,left+px-inset,top+lo,left+px-inset,top+hi); budget--; }
            }
        }

        // Stateless drift between adjacent water cells, never across a dry cell.
        private bool SpringWaterCell(int x, int y) => x >= 0 && y >= 0 &&
            x < _map.Width && y < _map.Height && _summerWater != null && (_summerWater[y * _map.Width + x] & 16) != 0;

        private void DrawSpringWaterPetals(IGfx g, ViewState v, long now)
        {
            if (!v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low || v.Scale < 5) return;
            bool high = v.Settings.Quality == GfxQuality.High;
            float s = _map.TileSize, px = v.Px(s);
            if (s <= 0 || px < 8) return;
            int x0 = Math.Max(0, (int)Math.Floor(v.ToWorldX(0) / s) - 1);
            int x1 = Math.Min(_map.Width - 1, (int)Math.Floor(v.ToWorldX(v.Width) / s) + 1);
            int y0 = Math.Max(0, (int)Math.Floor(v.ToWorldY(0) / s) - 1);
            int y1 = Math.Min(_map.Height - 1, (int)Math.Floor(v.ToWorldY(v.Height) / s) + 1);
            int budget = high ? (v.Scale >= 8 ? 32 : 16) : (v.Scale >= 8 ? 12 : 6);
            for (int y = y0; y <= y1 && budget > 0 && _particleBudget > 0; y++)
            for (int x = x0; x <= x1 && budget > 0 && _particleBudget > 0; x++)
            {
                if (!SpringWaterCell(x,y)) continue;
                uint h = unchecked((uint)x * 2246822519u + (uint)y * 3266489917u);
                h = unchecked((h ^ (h >> 15)) * 668265263u); h ^= h >> 13;
                if (h % (high ? 9u : 17u) != 0) continue;
                double t = now / 8500.0 + (h & 1023) / 1024.0;
                float f = (float)(t - Math.Floor(t));
                long cycleStart = now - (long)(f * 8500.0);
                float wind = (float)Math.Clamp(MapEnvironment.Wind((x+.5f)*s,(y+.5f)*s,cycleStart,_environmentWeather),-2.0,2.0);
                // Stable route for this cycle; weather only affects opacity and local bob.
                int dx = (h & 1024u) == 0 ? 1 : -1;
                int dy = (h & 2048u) == 0 ? 1 : -1;
                if (SpringWaterCell(x+dx,y)) dy=0;
                else if (SpringWaterCell(x,y+dy)) dx=0;
                else { dx=0; dy=0; }
                float wx=x+.5f+dx*f, wy=y+.5f+dy*f;
                float bob=.08f*(float)Math.Sin(t*6.2831853)*wind;
                if (dx==0) wx+=bob; else wy+=bob;
                float cx=v.ToScreenX(wx*s), cy=v.ToScreenY(wy*s);
                float r=Math.Min(3.5f,px*.13f);
                if (cx+r<0 || cx-r>v.Width || cy+r<0 || cy-r>v.Height) continue;
                int alpha=16*(int)(9*Math.Sin(f*Math.PI)*(1-.45f*Math.Clamp(_environmentWeather.Storm,0f,1f)));
                if (alpha<=0) continue;
                DrawSpringPetal(g,cx,cy,r,(float)(t*3),.45f,alpha);
                budget--; _particleBudget--;
            }
        }

        private void DrawSpringPetal(IGfx g,float x,float y,float r,float angle,float fold,int alpha)
        {
            float dx=(float)Math.Cos(angle)*r, dy=(float)Math.Sin(angle)*r;
            float nx=-dy*fold, ny=dx*fold;
            _springPetal[0]=new PointF(x-dx,y-dy);
            _springPetal[1]=new PointF(x+nx-dx*.2f,y+ny-dy*.2f);
            _springPetal[2]=new PointF(x+dx,y+dy);
            _springPetal[3]=new PointF(x-nx-dx*.2f,y-ny-dy*.2f);
            g.FillPolygon(_res.Brush(alpha,255,180,207),_springPetal);
        }

        // MapScene owns a static map snapshot, just like the baked ground cache.
        private byte[] BuildSummerWaterMask()
        {
            int w = _map.Width, h = _map.Height;
            var mask = new byte[checked(w * h)];
            // Resolve each tile ID once, retaining the existing water-name rule.
            var waterIds = new Dictionary<ushort, bool>();
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                ushort id = _map.TileAt(x, y);
                if (!waterIds.TryGetValue(id, out bool isWater))
                {
                    var tile = _map.FindTileDef(id);
                    isWater = tile != null && tile.Name == "water";
                    waterIds[id] = isWater;
                }
                if (isWater && !RaisedValleyCell(x, y)) mask[y*w+x] = 16;
            }
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y*w+x;
                if (mask[i] == 0) continue;
                if (y > 0 && mask[i-w] == 0) mask[i] |= 1;
                if (y+1 < h && mask[i+w] == 0) mask[i] |= 2;
                if (x > 0 && mask[i-1] == 0) mask[i] |= 4;
                if (x+1 < w && mask[i+1] == 0) mask[i] |= 8;
            }
            return mask;
        }

        private void DrawLandscape(IGfx g, ViewState v)
        {
            if (_landscape == null) return;
            var composite = g.CompositingMode;
            var interpolation = g.InterpolationMode;
            try {
                g.CompositingMode = CompositingMode.SourceOver;
                g.InterpolationMode = v.Settings.Quality == GfxQuality.Low ? InterpolationMode.Bilinear : InterpolationMode.HighQualityBilinear;
                _landscape.Draw(g,v);
            } finally { g.CompositingMode = composite; g.InterpolationMode = interpolation; }
        }

        internal bool VisibleGroundReady { get; private set; }

        public void DrawGround(IGfx g, ViewState v, bool firstFrame)
        {
            float cw = MapBaker.ChunkTiles * _map.TileSize;
            float wx0 = v.ToWorldX(0), wy0 = v.ToWorldY(0), wx1 = v.ToWorldX(v.Width), wy1 = v.ToWorldY(v.Height);
            int x0 = Math.Max(0, (int)Math.Floor(wx0 / cw)), x1 = Math.Min(_chunksX - 1, (int)Math.Floor(wx1 / cw));
            int y0 = Math.Max(0, (int)Math.Floor(wy0 / cw)), y1 = Math.Min(_chunksY - 1, (int)Math.Floor(wy1 / cw));
            VisibleGroundReady = false;
            ++_tick;
            if (g is ISvImageCacheRelease imageCache &&
                (_sceneImageCache == null || !_sceneImageCache.TryGetTarget(out var previousCache) || !ReferenceEquals(previousCache, imageCache)))
                _sceneImageCache = new WeakReference<ISvImageCacheRelease>(imageCache);
            TrimSvPages(g);
            _landscape?.Update(v, firstFrame);
            int visible = Math.Max(0, x1 - x0 + 1) * Math.Max(0, y1 - y0 + 1);
            CollectTerrain(x0, y0, x1, y1);
            if (visible == 0) { VisibleGroundReady = true; Trim(_terrainKeepChunks); return; }
            bool spring = _map.ZoneId == 1;
            bool previewOnly = spring && visible > _terrainMaxChunks;
            if (!spring && visible > _terrainMaxChunks) {
                VisibleGroundReady = _landscape == null || _landscape.VisibleReady;
                MapOverview.DrawRegion(g, _map, v);
                DrawLandscape(g,v);
                Trim(_terrainKeepChunks); return;
            }        // 너무 멀리 축소: 개요 그림만

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            double budget = firstFrame ? FirstBudgetMs : VisibleBudgetMs;
            bool bakedAny = false, holes = false;
            int nearestX = -1, nearestY = -1;
            float nearestDistance = float.MaxValue;
            float centerX = (wx0 + wx1) * .5f / cw, centerY = (wy0 + wy1) * .5f / cw;
            for (int cy = y0; cy <= y1; ++cy)
                for (int cx = x0; cx <= x1; ++cx)
                {
                    long key = ((long)cy << 32) | (uint)cx;
                    if (_chunks.ContainsKey(key)) continue;
                    if (previewOnly || firstFrame || _terrainFailed) { holes = true; continue; }
                    if (_asyncTerrain)
                    {
                        float dx = cx + .5f - centerX, dy = cy + .5f - centerY;
                        float distance = dx * dx + dy * dy;
                        if (distance < nearestDistance) { nearestDistance = distance; nearestX = cx; nearestY = cy; }
                        holes = true; continue;
                    }
                    double spent = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (bakedAny && spent >= budget) { holes = true; continue; }
                    _chunks[key] = new Baked { Bmp = Bake(cx, cy) };
                    bakedAny = true;
                }
            if (nearestX >= 0)
            {
                try { QueueTerrain(nearestX, nearestY); }
                catch (Exception ex) { _terrainFailed = true; System.Diagnostics.Trace.TraceError("Terrain queue failed: {0}", ex); }
            }
            VisibleGroundReady = (!holes || previewOnly || _terrainFailed) && (_landscape == null || _landscape.VisibleReady);
            if (holes && !spring) MapOverview.DrawRegion(g, _map, v);                       // 못 구운 청크가 있으면 바탕 그림 위에 구운 청크를 덮는다

            InterpolationMode oldMode = g.InterpolationMode;
            // Cubic reconstruction only when enlarging HQ ground; retain the existing
            // minification filter and preview path to avoid unnecessary sampling cost.
            g.InterpolationMode = _map.ZoneId == 1 && !previewOnly &&
                v.Px(_map.TileSize) > _terrainTilePx
                ? InterpolationMode.HighQualityBicubic : InterpolationMode.HighQualityBilinear;
            CompositingMode oldComposite = g.CompositingMode;
            SmoothingMode oldSmoothing = g.SmoothingMode;
            try
            {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.SmoothingMode = SmoothingMode.None; // adjacent opaque chunks must not blend their edges
            for (int cy = y0; cy <= y1; ++cy)
            {
                for (int cx = x0; cx <= x1; ++cx)
                {
                    Baked b;
                    long key = ((long)cy << 32) | (uint)cx;
                    if (previewOnly || !_chunks.TryGetValue(key, out b))
                    {
                        if (!spring) continue;
                        b = PreviewChunk(key, cx, cy);
                    }
                    b.Used = _tick;
                    float sx0 = (float)Math.Round(v.ToScreenX(cx * cw)), sy0 = (float)Math.Round(v.ToScreenY(cy * cw));
                    float sx1 = (float)Math.Round(v.ToScreenX((cx + 1) * cw)), sy1 = (float)Math.Round(v.ToScreenY((cy + 1) * cw));
                    if (sx1 <= sx0 || sy1 <= sy0) continue;
                    g.DrawImage(b.Bmp, new RectangleF(sx0, sy0, sx1 - sx0, sy1 - sy0), new RectangleF(0, 0, b.Bmp.Width, b.Bmp.Height), GraphicsUnit.Pixel, _wrapAttr);
                }
            }
            // Authored layers can contain transparency; never draw them with SourceCopy.
            g.CompositingMode = oldComposite;
            g.SmoothingMode = oldSmoothing;
            DrawLandscape(g,v);
            }
            finally
            {
                g.CompositingMode = oldComposite;
                g.InterpolationMode = oldMode;
                g.SmoothingMode = oldSmoothing;
            }

            DrawValleyWalkPreview(g, v);
            DrawValleyHeightPreview(g, v);
            DrawApron(g, v, cw, wx0, wy0, wx1, wy1);

            // 남는 시간에 화면 바로 바깥 청크를 하나 미리 굽는다(걸어 들어갈 때 갑자기 나타나지 않게)
            int keep = _terrainTilePx == MapBaker.TilePx ? Math.Min(MaxChunks + 32, Math.Max(KeepChunks, visible + 36)) : Math.Min(_terrainMaxChunks + Math.Max(1, _terrainKeepChunks / 2), Math.Max(_terrainKeepChunks, visible + Math.Max(1, _terrainKeepChunks / 2)));
            double used = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (!previewOnly && !firstFrame && !_terrainFailed && !holes && !bakedAny && used < budget && _chunks.Count < keep)
            {
                bool done = false;
                for (int cy = Math.Max(0, y0 - 1); cy <= Math.Min(_chunksY - 1, y1 + 1) && !done; ++cy)
                    for (int cx = Math.Max(0, x0 - 1); cx <= Math.Min(_chunksX - 1, x1 + 1) && !done; ++cx)
                    {
                        long key = ((long)cy << 32) | (uint)cx;
                        if (_chunks.ContainsKey(key)) continue;
                        if (_asyncTerrain)
                        {
                            try { QueueTerrain(cx, cy); }
                            catch (Exception ex) { _terrainFailed = true; System.Diagnostics.Trace.TraceError("Terrain prefetch failed: {0}", ex); }
                        }
                        else _chunks[key] = new Baked { Bmp = Bake(cx, cy), Used = _tick - 1 };
                        done = true;
                    }
            }
            Trim(keep);
            TrimPreviews(64);
        }

        // WV04A: visual surface projection only; collision remains unchanged.
        private LotusGpuMotion _valleyWaterGpu;
        private Bitmap _valleyEmptyLayer;
        private readonly PointF[] _valleyHeightQuad = new PointF[4];
        // WV09D3: use the same continuous height sampler as actor rendering.
        // Fit the textured surface to its north and south edges; no new textures or collision changes.
        private ValleyTerrainMesh.Tile[] _walkMesh;
        private readonly Dictionary<Bitmap, Bitmap[]> _walkMeshTextures = new Dictionary<Bitmap, Bitmap[]>();
        private readonly PointF[] _walkMeshTri = new PointF[3];
        // Shared scratch buffer: each visible tile is projected once per draw.
        private readonly PointF[] _walkProjected = new PointF[
            (ValleyTerrainMesh.Subdivisions + 1) * (ValleyTerrainMesh.Subdivisions + 1)];
        private Bitmap[] WalkMeshTextures(Bitmap tex)
        {
            if (_walkMeshTextures.TryGetValue(tex, out var cached)) return cached;
            const int n = ValleyTerrainMesh.Subdivisions;
            if (tex.Width < n || tex.Height < n || _walkMeshTextures.Count >= 16) return null;
            var parts = new Bitmap[n*n];
            try
            {
                for (int y=0;y<n;y++) for(int x=0;x<n;x++)
                {
                    int l=x*tex.Width/n, r=(x+1)*tex.Width/n;
                    int t=y*tex.Height/n, b=(y+1)*tex.Height/n;
                    parts[y*n+x]=tex.Clone(new Rectangle(l,t,r-l,b-t),PixelFormat.Format32bppPArgb);
                }
                _walkMeshTextures.Add(tex,parts);
                return parts;
            }
            catch { foreach(var part in parts) part?.Dispose(); return null; }
        }
        private bool DrawWalkMeshTile(IGfx g, ViewState v, Bitmap tex, ValleyTerrainMesh.Tile tile)
        {
            var parts=WalkMeshTextures(tex);
            if(parts==null) return false;
            const int n=ValleyTerrainMesh.Subdivisions, stride=n+1;
            for(int y=0;y<n;y++) for(int x=0;x<n;x++)
            {
                int i=y*stride+x;
                var a=_walkProjected[i]; var b=_walkProjected[i+1];
                var c=_walkProjected[i+stride]; var d=_walkProjected[i+stride+1];
                float ay=a.Y, by=b.Y, cy=c.Y, dy=d.Y;
                // Existing IGfx supports affine image mapping, not arbitrary textured triangles.
                float step=((cy-ay)+(dy-by))*.5f;
                if(step<=0f) continue;
                _walkMeshTri[0]=a;
                _walkMeshTri[1]=b;
                _walkMeshTri[2]=new PointF(c.X,ay+step);
                g.DrawImage(parts[y*n+x],_walkMeshTri);
                // Relative Lambert lighting: leave flat ground unchanged.
                if (v.Settings.Quality != GfxQuality.Low)
                {
                    var va = tile.Vertices[i]; var vb = tile.Vertices[i+1];
                    var vc = tile.Vertices[i+stride]; var vd = tile.Vertices[i+stride+1];
                    float dx = ((vb.Height-va.Height)+(vd.Height-vc.Height)) / (2f*(vb.X-va.X));
                    float dz = ((vc.Height-va.Height)+(vd.Height-vb.Height)) / (2f*(vc.Y-va.Y));
                    float lx = -ShadowStyle.CastX * .45f, lz = -ShadowStyle.CastY * .45f;
                    float relative = (1f-dx*lx-dz*lz)/(float)Math.Sqrt(1f+dx*dx+dz*dz)-1f;
                    float day = Math.Clamp(1f-ShadowStyle.Dark*2f,0f,1f);
                    // Reuse the existing client quality setting; no independent height toggle.
                    float lightCap = v.Settings.Quality == GfxQuality.High ? 48f : 32f;
                    int alpha = (int)Math.Min(lightCap, Math.Abs(relative)*55f*(.25f+.75f*day));
                    if (alpha > 0)
                    {
                        _walkFace[0]=a; _walkFace[1]=b;
                        _walkFace[2]=new PointF(b.X,b.Y+step);
                        _walkFace[3]=_walkMeshTri[2];
                        g.FillPolygon(relative < 0f ? _res.Brush(alpha,25,34,28) :
                            _res.Brush(alpha,255,239,190), _walkFace);
                    }
                }
            }
            return true;
        }
        // WV11C: projected rock faces and stone tread shading. Collision remains continuous.
        private readonly PointF[] _walkFace = new PointF[4];
        private void DrawWalkBand(IGfx g, PointF a,
            PointF b, float offset, int alpha, int red, int green, int blue)
        {
            float ax = a.X, bx = b.X;
            float ay = a.Y, by = b.Y;
            _walkFace[0] = new PointF(ax, ay);
            _walkFace[1] = new PointF(bx, by);
            _walkFace[2] = new PointF(bx, by + offset);
            _walkFace[3] = new PointF(ax, ay + offset);
            g.FillPolygon(_res.Brush(alpha, red, green, blue), _walkFace);
        }
        private void DrawWalkDetails(IGfx g, ViewState v, ValleyTerrainMesh.Tile tile)
        {
            const int n = ValleyTerrainMesh.Subdivisions, stride = n + 1;
            bool stone = string.Equals(tile.Sprite, "tile_s_stone", StringComparison.Ordinal);
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                int i = y * stride + x;
                var a = tile.Vertices[i]; var b = tile.Vertices[i + 1];
                var c = tile.Vertices[i + stride]; var d = tile.Vertices[i + stride + 1];
                float drop = ((a.Lift - c.Lift) + (b.Lift - d.Lift)) * .5f;
                float span = ((_walkProjected[i + stride].Y - _walkProjected[i].Y) +
                    (_walkProjected[i + stride + 1].Y - _walkProjected[i + 1].Y)) * .5f;
                if (span <= 1f) continue;
                if (stone && Math.Abs(drop) > .025f && y % 2 == 1 && span >= 3f)
                {
                    float band = Math.Min(span * .18f, Math.Max(.5f, v.Px(.08f)));
                    DrawWalkBand(g, _walkProjected[i], _walkProjected[i + 1], band, 145, 53, 52, 43);
                    DrawWalkBand(g, _walkProjected[i], _walkProjected[i + 1], -band, 125, 211, 203, 177);
                }
                else if (!stone && drop > .18f)
                {
                    float band = Math.Min(span * .35f, v.Px(drop));
                    DrawWalkBand(g, _walkProjected[i], _walkProjected[i + 1], band, 95, 71, 74, 61);
                }
            }
        }
        private void DrawValleyWalkPreview(IGfx g, ViewState v)
        {
            if (ValleyWalk == null || !ValleyWalk.Enabled) return;
            _walkMesh ??= ValleyWalk.Mesh;
            // Draw the continuous surface without artificial full-height walls on every tile.
            foreach (var tile in _walkMesh)
            {
                var first = tile.Vertices[0];
                var last = tile.Vertices[tile.Vertices.Length - 1];
                float l = v.ToScreenX(first.X), r = v.ToScreenX(last.X);
                // Conservative bounds before projecting the full grid. Keep a pixel margin.
                if (r < -1f || l > v.Width + 1f ||
                    v.ToScreenY(last.Y) - v.Px(tile.MinLift) < -1f ||
                    v.ToScreenY(first.Y) - v.Px(tile.MaxLift) > v.Height + 1f) continue;
                float top = float.MaxValue, bottom = float.MinValue;
                for (int i = 0; i < tile.Vertices.Length; i++)
                {
                    var vertex = tile.Vertices[i];
                    float sy = v.ToScreenY(vertex.Y) - v.Px(vertex.Lift);
                    _walkProjected[i] = new PointF(v.ToScreenX(vertex.X), sy);
                    top = Math.Min(top, sy); bottom = Math.Max(bottom, sy);
                }
                if (r < 0 || l > v.Width || bottom < 0 || top > v.Height) continue;
                Bitmap tex = Sprite(tile.Sprite, false);
                if (tex != null && !DrawWalkMeshTile(g, v, tex, tile) && bottom > top)
                    g.DrawImage(tex, l, top, r-l, bottom-top);
                DrawWalkDetails(g, v, tile);
            }
        }

        // WV08A: blocked rock shoulders only; never elevate a walkable cell here.
        private static float ValleyRockShoulder(int x, int y)
        {
            if (y < 108 || y > 111 || x < 205 || x > 224 || (x >= 212 && x <= 217)) return 0f;
            int distance = Math.Min(Math.Abs(x - 211), Math.Abs(x - 218));
            return (8f - (y - 108) * 1.6f) * Math.Max(.25f, 1f - distance * .19f);
        }
        private bool RaisedValleyCell(int x, int y)
        {
            float tile = _map.TileSize;
            return _map.ZoneId == 1 && x >= 209 && x <= 220 && y >= 99 && y <= 111 &&
                TerrainHeights != null && TerrainHeights.TryGetSurfaceHeight((x+.5f)*tile, (y+.5f)*tile, out float h) && h > 0f;
        }
        private void DrawValleyHeightPreview(IGfx g, ViewState v)
        {
            if (_map.ZoneId != 1 || TerrainHeights == null || TerrainHeights.Count == 0) return;
            float tile = _map.TileSize, scale = (float)v.Scale;
            if (v.ToScreenX(450f) < 0 || v.ToScreenX(410f) > v.Width ||
                v.ToScreenY(224f) < 0 || v.ToScreenY(198f) - 8f * .55f * scale > v.Height) return;
            var def = _map.FindTileDef(6);
            Bitmap water = def != null && def.Name == "water" ? Sprite(def.Sprite, false) : null;
            Bitmap rock = Sprite("tile_n_stone_moss", false);
            bool gpu = water != null && WaterGpuOverlay.Enabled && v.Settings.DrawAir &&
                v.Settings.Quality != GfxQuality.Low && tile*scale >= 8f;
            if (gpu) { _valleyWaterGpu ??= new LotusGpuMotion(); _valleyEmptyLayer ??= new Bitmap(1,1,PixelFormat.Format32bppArgb); }
            long now = Environment.TickCount64;
            int rippleBudget = v.Settings.Quality == GfxQuality.High ? 48 : 20;
            // North to south painter order. Cover the old flat surface before drawing raised tops.
            for (int pass = 0; pass < 2; ++pass)
            for (int iy = 99; iy <= 111; ++iy)
            for (int ix = 205; ix <= 224; ++ix)
            {
                bool isWater = RaisedValleyCell(ix, iy);
                float shoulder = ValleyRockShoulder(ix, iy);
                if (!isWater && shoulder <= 0f) continue;
                float x = ix * tile, y = iy * tile;
                TerrainHeights.TryGetSurfaceHeight(x+tile*.5f, y+tile*.5f, out float h);
                if (!isWater) h = shoulder;
                float lift = h * .55f * scale;
                float l = v.ToScreenX(x), r = v.ToScreenX(x+tile);
                float t = v.ToScreenY(y)-lift, b = v.ToScreenY(y+tile)-lift;
                if (pass == 0)
                {
                    float baseY = v.ToScreenY(y+tile);
                    ValleyHeightQuad(g,l,t,r,baseY,255,76,86,70);
                    // The exposed face is textured separately below; the top is drawn in pass 1.
                    // WV08D: expose only the height difference to the southern neighbour.
                    float nextHeight = ValleyRockShoulder(ix, iy+1);
                    if (RaisedValleyCell(ix, iy+1))
                        TerrainHeights.TryGetSurfaceHeight(x+tile*.5f, y+tile*1.5f, out nextHeight);
                    float faceBottom = baseY - nextHeight * .55f * scale;
                    if (faceBottom > b)
                    {
                        if (rock != null) g.DrawImage(rock,l,b,r-l,faceBottom-b);
                        ValleyHeightQuad(g,l,b,r,faceBottom,75,24,34,29);
                        ValleyHeightQuad(g,l,faceBottom-Math.Min(faceBottom-b,scale*.35f),r,faceBottom,85,18,26,23);
                        if (v.Settings.Quality != GfxQuality.Low && r-l >= 8f && faceBottom-b >= 4f)
                            DrawValleyRockFacets(g, ix, iy, l, b, r, faceBottom);
                    }
                    continue;
                }
                if (!isWater)
                {
                    if (rock != null) g.DrawImage(rock,l,t,r-l,b-t);
                    else ValleyHeightQuad(g,l,t,r,b,255,91,105,77);
                    if (v.Settings.Quality != GfxQuality.Low && r-l >= 8f)
                        DrawValleyRockFacets(g, ix, iy, l, t, r, b);
                    continue;
                }
                bool animated = gpu && _valleyWaterGpu.TryDraw(g,water,_valleyEmptyLayer,l,t,r-l,b-t,now,v.Settings.Quality == GfxQuality.High, true);
                if (!animated)
                {
                    if (water != null) g.DrawImage(water,l,t,r-l,b-t);
                    else ValleyHeightQuad(g,l,t,r,b,255,53,119,133);
                }
                if (!animated && v.Settings.DrawAir && v.Settings.Quality != GfxQuality.Low && rippleBudget > 0 && (ix+iy)%3 == 0 && r-l >= 8f)
                {
                    float f = (float)((now/2200.0 + ix*.173 + iy*.319)%1.0);
                    float cy = t+(b-t)*(.2f+.6f*f);
                    int alpha = 16 + 16*(int)(3*Math.Sin(f*Math.PI));
                    g.DrawLine(_res.Pen(alpha,190,235,239,1f),l+(r-l)*.2f,cy,l+(r-l)*.8f,cy);
                    rippleBudget--;
                }
            }
        }

        // WV08B: stable, tile-local rock facets; no random changes per frame.
        private readonly PointF[] _valleyFacet = new PointF[4];
        private void DrawValleyRockFacets(IGfx g, int ix, int iy, float l, float t, float r, float b)
        {
            float w = r-l, h = b-t;
            if (w < 8f || h < 4f || r < 0f || b < 0f) return;
            int seed = (ix*73 + iy*151) & 255;
            float u = .28f + (seed % 9)*.045f;
            float m = .35f + (seed % 5)*.06f;
            _valleyFacet[0] = new PointF(l+w*.04f,t+h*.12f);
            _valleyFacet[1] = new PointF(l+w*u,t+h*.04f);
            _valleyFacet[2] = new PointF(l+w*(u+.12f),t+h*m);
            _valleyFacet[3] = new PointF(l+w*.08f,t+h*.82f);
            g.FillPolygon(_res.Brush(40,169,175,147),_valleyFacet);
            _valleyFacet[0] = new PointF(l+w*u,t+h*.04f);
            _valleyFacet[1] = new PointF(l+w*.94f,t+h*.24f);
            _valleyFacet[2] = new PointF(l+w*.85f,t+h*.92f);
            _valleyFacet[3] = new PointF(l+w*(u+.12f),t+h*m);
            g.FillPolygon(_res.Brush(45,25,34,28),_valleyFacet);
            g.DrawLine(_res.Pen(65,31,39,32,1f),l+w*u,t+h*.04f,l+w*(u+.12f),t+h*m);
            g.DrawLine(_res.Pen(65,31,39,32,1f),l+w*(u+.12f),t+h*m,l+w*.85f,t+h*.92f);
        }

        private void ValleyHeightQuad(IGfx g, float l, float t, float r, float b, int a, int red, int green, int blue)
        {
            _valleyHeightQuad[0] = new PointF(l, t);
            _valleyHeightQuad[1] = new PointF(r, t);
            _valleyHeightQuad[2] = new PointF(r, b);
            _valleyHeightQuad[3] = new PointF(l, b);
            g.FillPolygon(_res.Brush(a, red, green, blue), _valleyHeightQuad);
        }

        // ------------------------------------------------------------------ 월드 바깥(우주)

        private CosmosBackdrop _cosmos;

        /// <summary>월드 바깥: 지형이 끊기는 가장자리 너머는 우주(<see cref="CosmosBackdrop"/>: 성운, 별, 별똥별)로 채우고, 가장자리에 안쪽 그늘과 바깥으로 번지는 푸른 빛을 얹는다.</summary>
        private void DrawApron(IGfx g, ViewState v, float cw, float wx0, float wy0, float wx1, float wy1)
        {
            float sw = v.Width, sh = v.Height;
            float worldW = _map.WorldWidth, worldH = _map.WorldHeight;          // 청크 격자(cw 의 배수)가 아니라 맵의 실제 끝에서 우주가 시작한다(오른쪽/아래 가장자리에는 청크 덤이 남는다)
            float lx = v.ToScreenX(0f), rx = v.ToScreenX(worldW), ty = v.ToScreenY(0f), by = v.ToScreenY(worldH);
            bool outL = lx > 0f, outR = rx < sw, outT = ty > 0f, outB = by < sh;
            if (!(outL || outR || outT || outB)) return;
            if (_cosmos == null) _cosmos = new CosmosBackdrop(_res);
            long now = Environment.TickCount64;
            float camX = (float)v.CamX * (float)v.Scale, camY = (float)v.CamY * (float)v.Scale;
            float x0 = Math.Max(lx, 0f), x1 = Math.Min(rx, sw);
            if (outL) _cosmos.DrawSpace(g, new RectangleF(0f, 0f, Math.Min(lx, sw), sh), camX, camY, now);
            if (outR) _cosmos.DrawSpace(g, new RectangleF(Math.Max(rx, 0f), 0f, sw - Math.Max(rx, 0f), sh), camX, camY, now);
            if (x1 > x0)
            {
                if (outT) _cosmos.DrawSpace(g, new RectangleF(x0, 0f, x1 - x0, Math.Min(ty, sh)), camX, camY, now);
                if (outB) _cosmos.DrawSpace(g, new RectangleF(x0, Math.Max(by, 0f), x1 - x0, sh - Math.Max(by, 0f)), camX, camY, now);
            }
            float y0 = Math.Max(ty, 0f), y1 = Math.Min(by, sh);
            if (outL && lx < sw) _cosmos.DrawRim(g, lx, -1, false, y0, y1, now);
            if (outR && rx > 0f) _cosmos.DrawRim(g, rx, +1, false, y0, y1, now);
            if (outT && ty < sh) _cosmos.DrawRim(g, ty, -1, true, x0, x1, now);
            if (outB && by > 0f) _cosmos.DrawRim(g, by, +1, true, x0, x1, now);
        }

        // ------------------------------------------------------------------ 오브젝트

        /// <summary>화면에 걸리는 오브젝트의 번호를 모은다. 월드 범위는 호출하는 쪽이 정한다(여유 포함).</summary>
        public void CollectVisible(float wx0, float wy0, float wx1, float wy1, List<int> into)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            int offset = into.Count;
            LastCandidateCount = 0;
            if (_queryStamp == int.MaxValue) { Array.Clear(_seen, 0, _seen.Length); _queryStamp = 0; }
            ++_queryStamp;
            int x0 = Cell(wx0), x1 = Cell(wx1), y0 = Cell(wy0), y1 = Cell(wy1);
            // Wide views use the original linear path to avoid excessive empty-cell traversal.
            if ((long)x1-x0 > 64 || (long)y1-y0 > 64 || ((long)x1-x0+1)*((long)y1-y0+1) > _objectCells.Count)
            {
                for (int i = 0; i < _bx0.Length; i++) TestCandidate(i, wx0, wy0, wx1, wy1, into);
            }
            else
            {
                for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    if (_objectCells.TryGetValue(CellKey(x,y), out var list))
                        foreach (int i in list) TestCandidate(i, wx0, wy0, wx1, wy1, into);
                foreach (int i in _largeObjects) TestCandidate(i, wx0, wy0, wx1, wy1, into);
                // Preserve original index order, including equal-Y draw ties.
                into.Sort(offset, into.Count-offset, Comparer<int>.Default);
            }
            LastVisibleCount = into.Count-offset;
            LastCollectMs = (System.Diagnostics.Stopwatch.GetTimestamp()-start)*1000.0/System.Diagnostics.Stopwatch.Frequency;
        }

        public MapObject ObjectAt(int index) { return _map.Objects[index]; }

        private static readonly bool DirectAtlas = GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableDirectAtlas;

        private Bitmap Sprite(string name, bool flip)
        {
            if (_atlas == null || _atlasPages == null || string.IsNullOrEmpty(name)) return null;
            Dictionary<string, Bitmap> cache = flip ? _spritesFlip : _sprites;
            Bitmap b;
            if (cache.TryGetValue(name, out b)) return b;
            AtlasRect r;
            if (!_atlas.Sprites.TryGetValue(name, out r)) { cache[name] = null; return null; }
            b = new Bitmap(r.W, r.H, PixelFormat.Format32bppPArgb);
            try
            {
                using (Graphics gg = Graphics.FromImage(b)) lock (AtlasGate) gg.DrawImage(_atlasPages[r.Page], new Rectangle(0, 0, r.W, r.H), new Rectangle(r.X, r.Y, r.W, r.H), GraphicsUnit.Pixel);
                if (flip) b.RotateFlip(RotateFlipType.RotateNoneFlipX);
                cache[name] = b;
                return b;
            }
            catch
            {
                b.Dispose();
                throw;
            }
        }

        private static Color Hash(string s, int alpha)
        {
            uint h = 2166136261u; foreach (char c in s) h = (h ^ c) * 16777619u;
            return Color.FromArgb(alpha, 90 + (int)(h & 127), 90 + (int)((h >> 8) & 127), 90 + (int)((h >> 16) & 127));
        }

        // HQ05D: use the same interpolated position as WorldRenderer's painter sort.
        private static readonly bool HqOcclusion = GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableHqOcclusion;

        // Visual canopy variation only: never change MapObject.Scale or server colliders.
        private bool HasBambooVariation(ObjectTemplate t, MapObject o) => ObjectVisual.HasBambooVariation(_map,t,o,_terrainTilePx != MapBaker.TilePx);
        private void BambooVisualSize(ObjectTemplate t, MapObject o, ref float w, ref float h)
        {
            ObjectVisual.Size(_map,t,o,_terrainTilePx != MapBaker.TilePx,out w,out h);
        }

        private bool ShouldFade(ObjectTemplate t, MapObject o, int index, Entity me, long now)
        {
            if (me == null) return false;
            // Opt-in roof sprite: its anchor and visual bounds are authored with the pavilion.
            // Keep the ordinary tree/building occlusion path unchanged.
            if (string.Equals(t.Sprite, "bamboo_water_pavilion_roof_01", StringComparison.Ordinal))
            {
                if (o.Rotation != 0f && o.Rotation != 360f) return false;
                me.PosAt(now, out float px, out float py);
                // Interior footprint in local world units, relative to the roof anchor.
                float scale = o.Scale;
                return scale > 0f && Math.Abs(px - o.X) <= 10f * scale &&
                    py >= o.Y - 8f * scale && py <= o.Y + 4f * scale;
            }
            if (t.Sprite == "r27_south_gate_roof")
            {
                if (o.Scale <= 0f || (o.Rotation != 0f && o.Rotation != 360f)) return false;
                me.PosAt(now, out float px, out float py);
                return Math.Abs(px - o.X) <= 5f * o.Scale &&
                    py >= o.Y - 19f * o.Scale && py <= o.Y - 5f * o.Scale;
            }
            if (!t.FadeWhenBehind) return false;
            // WV15C2: the opaque house is still a single sprite. Use the
            // interpolated actor position even with HQ occlusion disabled.
            if (_map.ZoneId == 1 && t.Sprite == "bamboo_house_01")
            {
                if (o.Rotation != 0f && o.Rotation != 360f) return false;
                me.PosAt(now, out float houseX, out float houseY);
                return houseY < o.Y && houseY > _fadeY0[index] &&
                    houseX >= _fadeX0[index] && houseX <= _fadeX1[index];
            }
            // Elevated terrain needs the same projected bounds in both quality modes.
            if (ValleyWalk?.Enabled == true && (o.Rotation == 0f || o.Rotation == 360f))
            {
                me.PosAt(now, out float hx, out float hy);
                float heroDepth = hy - ValleyWalk.ProjectedLift(hx, hy);
                float objectLift = NaturalObjectLift(o, t);
                if (objectLift != 0f || heroDepth != hy)
                    return heroDepth < o.Y - objectLift &&
                        heroDepth > _fadeY0[index] - objectLift &&
                        hx >= _fadeX0[index] && hx <= _fadeX1[index];
            }
            if (!HqOcclusion)
                return me.Y < o.Y && me.Y > _fadeY0[index] && me.X >= _fadeX0[index] && me.X <= _fadeX1[index];
            // Rotated sprites do not support alpha in the bitmap fallback.
            if (o.Rotation != 0f && o.Rotation != 360f) return false;
            me.PosAt(now, out float x, out float y);
            return y - (ValleyWalk?.ProjectedLift(x, y) ?? 0f) < o.Y - NaturalObjectLift(o, t) && y > _fadeY0[index] && x >= _fadeX0[index] && x <= _fadeX1[index];
        }

        // H07H: bounded, per-scene fade state; no per-frame image attribute allocation.
        private ImageAttributes SmoothOcclusion(int index, bool targetFade, bool roof, long now)
        {
            float target = targetFade ? (roof ? .25f : FadeAlpha) : 1f;
            long elapsed = now - _occlusionTime[index];
            float alpha = _occlusionAlpha[index];
            if (!_occlusionSeen[index] || elapsed < 0 || elapsed > 500)
                alpha = target; // first sight / re-entry: do not replay stale transitions
            else
            {
                float step = elapsed / (targetFade ? 180f : 260f);
                alpha = alpha < target ? Math.Min(target, alpha + step) : Math.Max(target, alpha - step);
            }
            _occlusionSeen[index] = true;
            _occlusionTime[index] = now;
            _occlusionAlpha[index] = alpha;
            int level = Math.Clamp((int)Math.Round(alpha * 32f), 0, 32);
            if (level == 32) return null;
            if (_smoothFadeAttrs[level] == null)
            {
                var attr = new ImageAttributes();
                var matrix = new ColorMatrix();
                matrix.Matrix33 = level / 32f;
                GfxAttr.SetColorMatrix(attr, matrix);
                _smoothFadeAttrs[level] = attr;
            }
            return _smoothFadeAttrs[level];
        }

        /// <summary>오브젝트 하나를 그린다. me 가 있으면 영웅이 이 오브젝트 그림 뒤(위쪽)에 서 있을 때 반투명하게 한다(FadeWhenBehind 템플릿만).</summary>
        private float NaturalObjectLift(MapObject o, ObjectTemplate t)
        {
            string sprite = t.Sprite;
            if (string.IsNullOrEmpty(sprite) || IsGardenStructure(sprite)) return 0f;
            if (!IsBambooPlant(sprite) && !sprite.StartsWith("rock_", StringComparison.Ordinal) &&
                !sprite.StartsWith("tree_", StringComparison.Ordinal) && !sprite.StartsWith("spring_tree_", StringComparison.Ordinal) &&
                !sprite.StartsWith("village_cherry_", StringComparison.Ordinal)) return 0f;
            return ValleyWalk?.ProjectedLift(o.X, o.Y) ?? 0f;
        }

        public float ObjectProjectedDepth(int index)
        {
            MapObject o = _map.Objects[index];
            if (!_map.Templates.TryGetValue(o.Template, out var t)) return o.Y;
            // WV16E: horizontal rail depth follows its front edge, not its centre.
            // Vertical side rails keep their original anchor (a single long sprite).
            if (_map.ZoneId == 1 && t.Sprite == "bamboo_water_rail_ew" &&
                (o.Rotation == 0f || o.Rotation == 360f) && o.Scale > 0f)
                return o.Y + (1f - t.PivotY) * t.Height * o.Scale;
            return o.Y - NaturalObjectLift(o, t);
        }

        public void DrawObject(IGfx g, ViewState v, int index, Entity me, long now)
        {
            MapObject o = _map.Objects[index];
            ObjectTemplate t;
            if (!_map.Templates.TryGetValue(o.Template, out t)) return;
            string sprite = t.Sprite;
            float w = t.Width * o.Scale, h = t.Height * o.Scale;
            BambooVisualSize(t, o, ref w, ref h);
            float groundLift = v.Px(NaturalObjectLift(o, t));
            PointF[] p = _corner;                                                                  // 0 왼쪽 위, 1 오른쪽 위, 2 왼쪽 아래, 3 오른쪽 아래
            for (int i = 0; i < 4; ++i)
            {
                ObjectVisual.Corner(t,o,w,h,i,out float rx,out float ry);
                p[i] = new PointF(v.ToScreenX(rx), v.ToScreenY(ry) - groundLift);
            }
            // Stretch the existing eastern waterfall towards the raised source; keep its foot fixed.
            bool easternFall = _map.ZoneId == 1 && sprite == "spring_waterfall_hd" && !o.Flip &&
                (o.Rotation == 0f || o.Rotation == 360f) && Math.Abs(o.X-430f)<1f && Math.Abs(o.Y-233f)<1f;
            if (easternFall && TerrainHeights != null && TerrainHeights.TryGetSurfaceHeight(430f, 207f, out float sourceHeight) && sourceHeight > 0f)
            {
                float lift = Math.Min(sourceHeight * .55f * (float)v.Scale, Math.Abs(p[2].Y - p[0].Y) * .30f);
                p[0].Y -= lift; p[1].Y -= lift;
                // WV13E: preserve the original impact point when stretching the source.
                // Animation receives the same projected top and bottom as the sprite.
            }
            float sx = v.ToScreenX(o.X), sy = v.ToScreenY(o.Y) - groundLift, foot = t.FootRadius * o.Scale * (float)v.Scale;
            if (_contactKinds[index] == 0)
                DrawMapShadow(g, v, sprite, sx, sy, Math.Abs(w * (float)v.Scale), Math.Abs(h * (float)v.Scale), foot, p);

            bool fade = ShouldFade(t, o, index, me, now);
            bool roof = sprite == "bamboo_water_pavilion_roof_01" || sprite == "r27_south_gate_roof";
            bool smooth = (roof || (t.FadeWhenBehind && sprite != null && sprite.StartsWith("bamboo_", StringComparison.Ordinal))) &&
                (o.Rotation == 0f || o.Rotation == 360f);
            ImageAttributes fadeAttr = smooth ? SmoothOcclusion(index, fade, roof, now) : (fade ? _fadeAttr : null);
            fade = fadeAttr != null;

            bool uprightPlant = o.Rotation == 0f || o.Rotation == 360f;
            float plantSway = uprightPlant && !fade ? Sway(sprite, o, p[2].Y - p[0].Y, now, v.Settings.Quality) : 0f;
            bool bend = IsBambooPlant(sprite) && _bambooBendBudget > 0 &&
                p[2].Y - p[0].Y >= 64f && Math.Abs(plantSway) >= .5f &&
                Math.Max(p[0].X, p[1].X) + 12f >= 0 && Math.Min(p[0].X, p[1].X) - 12f <= v.Width &&
                p[2].Y >= 0 && p[0].Y <= v.Height;
            // WF09A: independent PNG layers; legacy atlas remains the fallback.
            if (sprite == "r28_lotus_garden" && !o.Flip && uprightPlant && !fade &&
                p[1].X > p[0].X && p[2].Y > p[0].Y &&
                p[1].X >= 0 && p[0].X <= v.Width && p[2].Y >= 0 && p[0].Y <= v.Height &&
                EnsureEnvironmentLayers())
            {
                float layerW = p[1].X-p[0].X, layerH = p[2].Y-p[0].Y;
                var previousComposite = g.CompositingMode;
                try
                {
                g.CompositingMode = CompositingMode.SourceOver;
                g.DrawImage(_environmentLayers[0], p[0].X, p[0].Y, layerW, layerH);
                bool animated = false;
                if (WaterGpuOverlay.Enabled && v.Settings.Quality != GfxQuality.Low && layerW >= 48f && layerH >= 48f)
                {
                    _lotusGpu ??= new LotusGpuMotion();
                    animated = _lotusGpu.TryDraw(g, _environmentLayers[1], _environmentLayers[2],
                        p[0].X, p[0].Y, layerW, layerH, now, v.Settings.Quality == GfxQuality.High);
                }
                if (!animated)
                    for (int i=1; i<=2; i++) g.DrawImage(_environmentLayers[i], p[0].X, p[0].Y, layerW, layerH);
                for (int i=3; i<_environmentLayers.Length-1; i++)
                    g.DrawImage(_environmentLayers[i], p[0].X, p[0].Y, layerW, layerH);
                if (_particleBudget > 0) DrawLotusWaterfall(g,v,p[0].X,p[0].Y,layerW,layerH,now);
                }
                finally { g.CompositingMode = previousComposite; }
                return;
            }
            // Separate moving water from the static atlas sprite on both graphics backends.
            if (sprite == "r28_lotus_garden" && !o.Flip && uprightPlant && !fade &&
                v.Settings.DrawAir && v.Settings.Quality != GfxQuality.Low &&
                p[1].X - p[0].X >= 48f && p[2].Y - p[0].Y >= 48f &&
                p[1].X >= 0 && p[0].X <= v.Width && p[2].Y >= 0 && p[0].Y <= v.Height &&
                DrawLotusLayers(g, p, now, v.Settings.Quality))
            {
                if (_particleBudget > 0) DrawLotusWaterfall(g, v, p[0].X, p[0].Y,
                    p[1].X-p[0].X, p[2].Y-p[0].Y, now);
                return;
            }
            // WV16D: retain the deck/steps while fading the upper house silhouette.
            // This is a visual band split, not a separately authored roof mesh.
            if (_map.ZoneId == 1 && sprite == "bamboo_house_01" && fade && uprightPlant && !o.Flip)
            {
                Bitmap house = Sprite(sprite, false);
                if (house != null && house.Height >= 8)
                {
                    int cut = (int)(house.Height * .88f);
                    float dw = p[1].X - p[0].X, dh = p[2].Y - p[0].Y;
                    if (dw > 0f && dh > 0f)
                    {
                        float upper = dh * cut / house.Height;
                        g.DrawImage(house, new RectangleF(p[0].X, p[0].Y, dw, upper),
                            new RectangleF(0, 0, house.Width, cut), GraphicsUnit.Pixel, fadeAttr);
                        g.DrawImage(house, new RectangleF(p[0].X, p[0].Y + upper, dw, dh - upper),
                            new RectangleF(0, cut, house.Width, house.Height - cut), GraphicsUnit.Pixel, null);
                        return;
                    }
                }
            }
            // Optional atlas-aware backend; keep painter order, shadows and particles unchanged.
            if (!bend && DirectAtlas && g is IMapAtlasGfx atlasGfx && _atlas != null && _atlasPages != null &&
                !string.IsNullOrEmpty(sprite) && _atlas.Sprites.TryGetValue(sprite, out AtlasRect ar))
            {
                bool upright = o.Rotation == 0f || o.Rotation == 360f;
                float sway = plantSway;
                _tri[0] = new PointF(p[0].X + sway, p[0].Y);
                _tri[1] = new PointF(p[1].X + sway, p[1].Y);
                _tri[2] = p[2];
                bool drawn;
                lock (AtlasGate) drawn = atlasGfx.TryDrawAtlas(_atlasPages[ar.Page], new Rectangle(ar.X, ar.Y, ar.W, ar.H), _tri, o.Flip, upright ? fadeAttr : null);
                if (drawn)
                {
                    if (!fade && _particleBudget > 0)
                    {
                        if (_map.ZoneId == 1 && sprite == "spring_fountain_01" && (o.Rotation == 0f || o.Rotation == 360f))
                            DrawVillageFountain(g, v, p[0].X, p[0].Y, Math.Abs(p[1].X-p[0].X), Math.Abs(p[2].Y-p[0].Y), now);
                        else if (sprite == "r28_lotus_garden" && !o.Flip && (o.Rotation == 0f || o.Rotation == 360f))
                            DrawLotusWaterfall(g, v, p[0].X, p[0].Y, Math.Abs(p[1].X-p[0].X), Math.Abs(p[2].Y-p[0].Y), now);
                        else if (IsWaterfall(sprite))
                            {
                            if (easternFall)
                                DrawEasternWaterfall(g, v, p[0].X, p[0].Y, p[1].X-p[0].X, p[2].Y-p[0].Y, now);
                            else if (sprite.EndsWith("_hd", StringComparison.Ordinal) && !o.Flip && (o.Rotation == 0f || o.Rotation == 360f))
                                DrawWaterfallFlow(g, v, p[0].X, p[0].Y, Math.Abs(p[1].X-p[0].X), Math.Abs(p[2].Y-p[0].Y), now);
                            else DrawWaterfallSpray(g, v, sx, sy, Math.Abs(w * (float)v.Scale), now);
                        }
                        else
                        {
                            MapEnvironment.Object(g, v, _res, sprite, o, sx, sy, h * (float)v.Scale, now, _environmentWeather, ref _particleBudget);
                            DrawSeasonalAir(g, v, sprite, o, sx, sy, Math.Abs(w * (float)v.Scale), Math.Abs(h * (float)v.Scale), now);
                            DrawBambooLeaves(g, v, sprite, o, sx, sy, Math.Abs(w * (float)v.Scale), Math.Abs(h * (float)v.Scale), now);
                        }
                    }
                    return;
                }
            }

            Bitmap sp = Sprite(sprite, o.Flip);
            if (sp != null)
            {
                float sway = plantSway;
                if (bend) _bambooBendBudget--; // bound attempts, including cache misses
                if (bend && DrawBentBamboo(g, sp, p, sway))
                {
                    // Three strips drawn; do not draw the full sprite again.
                }
                else if (sway != 0f)
                {
                    _tri[0] = new PointF(p[0].X + sway, p[0].Y); _tri[1] = new PointF(p[1].X + sway, p[1].Y); _tri[2] = p[2];          // 윗변만 밀어 뿌리는 두고 윗부분이 흔들린다
                    g.DrawImage(sp, _tri);
                }
                else if (o.Rotation == 0f || o.Rotation == 360f)
                {
                    RectangleF dest = new RectangleF(p[0].X, p[0].Y, p[1].X - p[0].X, p[2].Y - p[0].Y);
                    g.DrawImage(sp, dest, new RectangleF(0, 0, sp.Width, sp.Height), GraphicsUnit.Pixel, fadeAttr);
                }
                else { _tri[0] = p[0]; _tri[1] = p[1]; _tri[2] = p[2]; g.DrawImage(sp, _tri); }          // 회전은 평행사변형으로(반투명은 생략)
                if (!fade && _particleBudget > 0)
                    {
                        if (_map.ZoneId == 1 && sprite == "spring_fountain_01" && (o.Rotation == 0f || o.Rotation == 360f))
                            DrawVillageFountain(g, v, p[0].X, p[0].Y, Math.Abs(p[1].X-p[0].X), Math.Abs(p[2].Y-p[0].Y), now);
                        else if (sprite == "r28_lotus_garden" && !o.Flip && (o.Rotation == 0f || o.Rotation == 360f))
                            DrawLotusWaterfall(g, v, p[0].X, p[0].Y, Math.Abs(p[1].X-p[0].X), Math.Abs(p[2].Y-p[0].Y), now);
                        else if (IsWaterfall(sprite))
                            {
                            if (easternFall)
                                DrawEasternWaterfall(g, v, p[0].X, p[0].Y, p[1].X-p[0].X, p[2].Y-p[0].Y, now);
                            else if (sprite.EndsWith("_hd", StringComparison.Ordinal) && !o.Flip && (o.Rotation == 0f || o.Rotation == 360f))
                                DrawWaterfallFlow(g, v, p[0].X, p[0].Y, Math.Abs(p[1].X-p[0].X), Math.Abs(p[2].Y-p[0].Y), now);
                            else DrawWaterfallSpray(g, v, sx, sy, Math.Abs(w * (float)v.Scale), now);
                        }
                        else
                        {
                            MapEnvironment.Object(g, v, _res, sprite, o, sx, sy, h * (float)v.Scale, now, _environmentWeather, ref _particleBudget);
                            DrawSeasonalAir(g, v, sprite, o, sx, sy, Math.Abs(w * (float)v.Scale), Math.Abs(h * (float)v.Scale), now);
                            DrawBambooLeaves(g, v, sprite, o, sx, sy, Math.Abs(w * (float)v.Scale), Math.Abs(h * (float)v.Scale), now);
                        }
                    }
                return;
            }
            // 그림이 없으면 색 사각형(에디터와 같은 색)
            _poly[0] = p[0]; _poly[1] = p[1]; _poly[2] = p[3]; _poly[3] = p[2];
            g.FillPolygon(_res.Brush(Hash(o.Template, 190)), _poly);
            g.DrawPolygon(_res.Pen(Color.FromArgb(150, 0, 0, 0), 1f), _poly);
        }

        // Stateless leaf trajectories: stable world phase, bounded draw count, no per-leaf allocations.
        private void DrawBambooLeaves(IGfx g, ViewState v, string sprite, MapObject o,
            float sx, float sy, float w, float h, long now)
        {
            if (!IsBambooPlant(sprite) || !v.Settings.DrawAir || _bambooLeafBudget <= 0 ||
                _particleBudget <= 0 || v.Scale < 5 || h < 36f || w < 24f) return;
            double seed = o.X * .371 + o.Y * .619;
            float storm = Math.Clamp(_environmentWeather.Storm, 0f, 1f);
            if (seed - Math.Floor(seed) > .25 + .30 * storm) return;
            float wind = (float)Math.Clamp(MapEnvironment.Wind(o.X, o.Y, now, _environmentWeather), -2.0, 2.0);
            int count = v.Settings.Quality == GfxQuality.High && v.Scale >= 8 && h >= 64f ? 2 : 1;
            for (int i = 0; i < count && _bambooLeafBudget > 0 && _particleBudget > 0; i++)
            {
                double cycle = now / 4200.0 + seed + i * .47;
                float f = (float)(cycle - Math.Floor(cycle));
                float envelope = Math.Min(1f, Math.Min(f * 8f, (1f-f)*6f));
                int alpha = 16 * (int)(envelope * 9f);
                if (alpha == 0) continue;
                float x = sx + w * (.20f * (float)Math.Sin(seed+i*2.1+f*6) + wind*f*.28f);
                float y = sy - h * (.78f - .72f*f);
                float angle = (float)(seed + f * 9 + i * 2);
                float r = Math.Clamp(h * .035f, 2f, 5f);
                ReactAir(v,ref x,ref y);
                if (!AirVisible(v,x,y,r)) continue;
                float dx = (float)Math.Cos(angle)*r, dy = (float)Math.Sin(angle)*r;
                float nx = -dy*.28f, ny = dx*.28f;
                _bambooLeaf[0] = new PointF(x-dx,y-dy);
                _bambooLeaf[1] = new PointF(x+nx,y+ny);
                _bambooLeaf[2] = new PointF(x+dx,y+dy);
                _bambooLeaf[3] = new PointF(x-nx,y-ny);
                g.FillPolygon(_res.Brush(alpha, 137, 172, 72), _bambooLeaf);
                _bambooLeafBudget--; _particleBudget--;
            }
        }

        // Zone2 foliage motes: deterministic world phase, no persistent particle allocations.
        private void DrawSeasonalAir(IGfx g, ViewState v, string sprite, MapObject o,
            float sx, float sy, float width, float height, long now)
        {
            if ((_map.ZoneId != 1 && _map.ZoneId != 2) || _summerAirBudget <= 0 || _particleBudget <= 0 ||
                !v.Settings.DrawAir || v.Scale < 5 || width < 24f || height < 12f || string.IsNullOrEmpty(sprite)) return;
            bool spring = _map.ZoneId == 1;
            if (spring && sprite.StartsWith("village_cherry_", StringComparison.Ordinal))
            {
                DrawVillagePetals(g, v, o, sx, sy, width, height, now);
                return;
            }
            bool bamboo = IsBambooPlant(sprite);
            bool flower = spring ? (sprite.StartsWith("spring_blossom_", StringComparison.Ordinal) ||
                sprite.StartsWith("flowers_", StringComparison.Ordinal) || sprite == "spring_flowerbed_01")
                : sprite == "summer_wildflower" || sprite == "summer_hydrangea";
            if (!bamboo && !flower) return;
            bool high = v.Settings.Quality == GfxQuality.High;
            float clear = Math.Clamp(1f - .85f * _environmentWeather.Rain - .85f * _environmentWeather.Storm, 0f, 1f);
            if (clear < .2f) return;
            bool night = ShadowStyle.Dark > .35f;
            if (night && !bamboo) return;
            double seed = o.X * .371 + o.Y * .619;
            double wind = Math.Clamp(MapEnvironment.Wind(o.X, o.Y, now, _environmentWeather), -2.0, 2.0);
            int count = high && (bamboo || (spring && flower && height >= 24f)) ? 2 : 1;
            if (spring && (v.Scale < 8 || bamboo)) count=1;
            for (int i = 0; i < count && _summerAirBudget > 0 && _particleBudget > 0; i++)
            {
                double t = now / (night ? 3600.0 : 2400.0) + seed + i * .618;
                float f = (float)(t - Math.Floor(t));
                float envelope = (float)Math.Sin(f * Math.PI);
                float x = sx + width * (.25f * (float)Math.Sin(seed + i * 2.4 + f * 4) + (float)wind * f * .12f);
                float y = sy - height * (night ? .12f + .12f * envelope : bamboo ? .65f - .45f * f : .2f + .45f * f);
                if (spring && flower) { x += width * (float)wind * f * .16f; y -= height * .12f * (float)Math.Sin(f * 6.2831853 + seed); }
                float r = Math.Clamp(width * (night ? .025f : .018f), 1f, spring && flower ? 2f : 3f);
                if (spring) ReactAir(v,ref x,ref y);
                if (x + r * 3 < 0 || x - r * 3 > v.Width || y + r * 3 < 0 || y - r * 3 > v.Height) continue;
                int a = 16 * (int)(clear * envelope * (night ? 9f : 6f));
                if (a <= 0) continue;
                if (night && high && _summerAirBudget > 1 && _particleBudget > 1)
                {
                    g.FillEllipse(_res.Brush(a / 4, 202, 239, 111), x-r*3, y-r*3, r*6, r*6);
                    _summerAirBudget--; _particleBudget--;
                }
                g.FillEllipse(night ? _res.Brush(a, 230, 250, 139) : bamboo ? (spring ? _res.Brush(a, 185, 220, 112) : _res.Brush(a, 166, 205, 91)) : (spring ? _res.Brush(a, 255, 235, 190) : _res.Brush(a, 248, 224, 153)),
                    x-r, y-r*.6f, r*2, r*1.2f);
                _summerAirBudget--; _particleBudget--;
            }
        }

        // Village effects use the existing frame budget and world clock; no persistent particles.
        private void DrawVillageFountain(IGfx g, ViewState v, float x, float y, float w, float h, long now)
        {
            if (!v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low || w < 32f || h < 24f ||
                x+w < 0 || y+h < 0 || x > v.Width || y > v.Height) return;
            bool high = v.Settings.Quality == GfxQuality.High;
            // Short projected jets and expanding basin ripples share the existing budget.
            int count = high ? 18 : 8;
            for (int i = 0; i < count && _particleBudget > 0; i++)
            {
                float f = (float)((now / 1100.0 + i * .61803398875) % 1.0);
                float side = i % 2 == 0 ? -1f : 1f;
                float spread = .14f + .12f * (i % 5) / 4f;
                float px = x+w*(.5f+side*spread*f);
                float py = y+h*(.24f+.48f*f-.19f*4f*f*(1f-f));
                int a = 16*(int)(10f*Math.Sin(f*Math.PI));
                if (a <= 0) continue;
                float r = Math.Clamp(w*.009f, 1f, 2.5f);
                if (high && w >= 48f && i % 3 == 0 && _particleBudget > 1)
                {
                    float prev = Math.Max(0f, f-.055f);
                    float tx = x+w*(.5f+side*spread*prev);
                    float ty = y+h*(.24f+.48f*prev-.19f*4f*prev*(1f-prev));
                    g.DrawLine(_res.Pen(a/2, 185, 232, 249, 1f), tx, ty, px, py);
                    _particleBudget--;
                }
                g.FillEllipse(_res.Brush(a, 218, 248, 255), px-r, py-r, r*2f, r*2f);
                _particleBudget--;
            }
            int rings = high ? 3 : 2;
            for (int i = 0; i < rings && _particleBudget > 0; i++)
            {
                float f = (float)((now / 1800.0+i/(double)rings)%1.0);
                float r = w*(.06f+.23f*f);
                int a = 16*(int)(6f*(1f-f));
                if (a <= 0) continue;
                g.DrawArc(_res.Pen(a, 220, 250, 255, 1f), x+w*.5f-r, y+h*.72f-r*.24f, r*2f, r*.48f, 0f, 360f);
                _particleBudget--;
            }
        }

        private void DrawVillagePetals(IGfx g, ViewState v, MapObject o, float sx, float sy, float w, float h, long now)
        {
            if (v.Settings.Quality == GfxQuality.Low) return;
            if (!v.Settings.DrawAir || w < 16f || h < 24f) return;
            int count = v.Scale < 8 ? 1 : v.Settings.Quality == GfxQuality.High && h >= 64f ? 4 : 2;
            double seed = o.X*.371+o.Y*.619;
            float wind = (float)Math.Clamp(MapEnvironment.Wind(o.X,o.Y,now,_environmentWeather), -2.0, 2.0);
            for (int i=0; i<count && _particleBudget>0 && _summerAirBudget>0; i++)
            {
                double t=now/3600.0+seed+i*.61803398875;
                float f=(float)(t-Math.Floor(t));
                float x=sx+w*(.25f*(float)Math.Sin(seed+i*2.4+f*5)+wind*f*.18f);
                float y=sy-h*(.78f-.73f*f*f);
                x += w*.08f*(float)Math.Sin(f*12+seed);
                float r=Math.Clamp(w*.018f,1.2f,3.5f);
                ReactAir(v,ref x,ref y);
                if (x+r<0 || x-r>v.Width || y+r<0 || y-r>v.Height) continue;
                int a=16*(int)(12f*Math.Sin(f*Math.PI)*(1f-.55f*Math.Clamp(_environmentWeather.Rain,0f,1f))*(1f-.35f*Math.Clamp(_environmentWeather.Storm,0f,1f)));
                if (a<=0) continue;
                float fold=.25f+.5f*Math.Abs((float)Math.Sin(t*12));
                DrawSpringPetal(g,x,y,r,(float)(seed+f*10+i*2),fold,a);
                _particleBudget--; _summerAirBudget--;
            }
        }

        private static bool IsWaterfall(string sprite) => !string.IsNullOrEmpty(sprite) &&
            (sprite.StartsWith("summer_waterfall_", StringComparison.Ordinal) || sprite.StartsWith("spring_waterfall_", StringComparison.Ordinal));

        private LotusGpuMotion _lotusGpu;
        private readonly string _environmentDir;
        private Bitmap[] _environmentLayers;
        private bool _environmentAttempted;
        private bool EnsureEnvironmentLayers()
        {
            if (_environmentAttempted) return _environmentLayers != null;
            _environmentAttempted = true;
            string[] names = { "scenery.png", "water_surface.png", "waterfall.png",
                "lotus_upper.png", "lotus_lower.png", "bridge_deck_support.png",
                "bridge_back_rail.png", "bridge_front_rail.png" };
            var layers = new Bitmap[names.Length];
            try
            {
                for (int i=0; i<names.Length; i++)
                {
                    using (var source = new Bitmap(Path.Combine(_environmentDir,names[i])))
                    {
                        if (source.Width != 512 || source.Height != 498)
                            throw new InvalidDataException("Invalid LotusGarden layer dimensions");
                        layers[i] = source.Clone(new Rectangle(0,0,512,498), PixelFormat.Format32bppArgb);
                    }
                }
                _environmentLayers = layers;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException ||
                ex is UnauthorizedAccessException || ex is ExternalException)
            {
                foreach (var layer in layers) layer?.Dispose();
                Console.Error.WriteLine("LotusGarden layer fallback: " + ex.Message);
                return false;
            }
        }

        private Bitmap _lotusFrontRail;
        // The front rail is extracted from the existing 512x498 atlas art.
        public bool LotusRailDepth(int index, out float depth)
        {
            depth = 0f;
            var o = _map.Objects[index];
            if (!_map.Templates.TryGetValue(o.Template, out var t) || t.Sprite != "r28_lotus_garden" ||
                o.Flip || (o.Rotation != 0f && o.Rotation != 360f)) return false;
            depth = o.Y + (290f / 498f - t.PivotY) * t.Height * o.Scale;
            return true;
        }

        public void DrawLotusFrontRail(IGfx g, ViewState v, int index)
        {
            if (!LotusRailDepth(index, out _)) return;
            var o = _map.Objects[index]; var t = _map.Templates[o.Template];
            if (EnsureEnvironmentLayers())
            {
                ObjectVisual.Corner(t,o,t.Width*o.Scale,t.Height*o.Scale,0,out float ax,out float ay);
                ObjectVisual.Corner(t,o,t.Width*o.Scale,t.Height*o.Scale,3,out float bx,out float by);
                float px=v.ToScreenX(ax), py=v.ToScreenY(ay);
                var previousComposite = g.CompositingMode;
                try
                {
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.DrawImage(_environmentLayers[_environmentLayers.Length-1],px,py,v.ToScreenX(bx)-px,v.ToScreenY(by)-py);
                }
                finally { g.CompositingMode = previousComposite; }
                return;
            }
            if (_lotusFrontRail == null)
            {
                var source = Sprite("r28_lotus_garden", false);
                if (source == null || source.Width != 512 || source.Height != 498) return;
                // Trace the front rail silhouette, including posts, not the rear rail.
                Point[] outline = { new Point(105,233),new Point(115,233),new Point(115,251),
                    new Point(159,239),new Point(159,220),new Point(170,220),new Point(170,238),
                    new Point(229,240),new Point(229,220),new Point(240,220),new Point(240,243),
                    new Point(294,264),new Point(294,243),new Point(305,243),new Point(305,289),
                    new Point(294,289),new Point(294,278),new Point(240,260),new Point(240,286),
                    new Point(229,286),new Point(229,259),new Point(170,253),new Point(170,276),
                    new Point(159,276),new Point(159,254),new Point(115,266),new Point(105,266) };
                var layer = new Bitmap(512,498,PixelFormat.Format32bppArgb);
                try
                {
                    using (var path = new GraphicsPath())
                    {
                        path.AddPolygon(outline);
                        for (int y=220;y<290;y++) for (int x=105;x<306;x++)
                        {
                            if (!path.IsVisible(x+.5f,y+.5f)) continue;
                            Color c=source.GetPixel(x,y);
                            // Exclude blue water and green foliage inside the hand-traced mask.
                            if (c.R < c.G || c.G < c.B || c.R-c.B < 18) continue;
                            layer.SetPixel(x,y,c);
                        }
                    }
                    _lotusFrontRail=layer;
                }
                catch { layer.Dispose(); return; }
            }
            ObjectVisual.Corner(t,o,t.Width*o.Scale,t.Height*o.Scale,0,out float x0,out float y0);
            ObjectVisual.Corner(t,o,t.Width*o.Scale,t.Height*o.Scale,3,out float x1,out float y1);
            float sx=v.ToScreenX(x0), sy=v.ToScreenY(y0);
            g.DrawImage(_lotusFrontRail,sx,sy,v.ToScreenX(x1)-sx,v.ToScreenY(y1)-sy);
        }

        private Bitmap _lotusBase;
        private Bitmap[] _lotusFrames;
        private Rectangle _lotusRegion;
        private Bitmap[] _lotusPoolFrames;

        // Cached texture frames: no per-frame pixel processing or texture mutation.
        private bool DrawLotusLayers(IGfx g, PointF[] p, long now, GfxQuality quality)
        {
            if (_lotusFrames == null)
            {
                Bitmap source = Sprite("r28_lotus_garden", false);
                if (source == null) return false;
                int sw = source.Width, sh = source.Height;
                int left = (int)(sw*.66f), top = (int)(sh*.12f);
                int rw = Math.Max(1, (int)(sw*.15f)), rh = Math.Max(1, (int)(sh*.19f));
                var region = new Rectangle(left, top, rw, rh);
                Bitmap baseImage = null;
                var frames = new Bitmap[24];
                var poolFrames = new Bitmap[24];
                try
                {
                    baseImage = source.Clone(new Rectangle(0,0,sw,sh), PixelFormat.Format32bppArgb);
                    for (int k=0; k<frames.Length; k++)
                        frames[k] = new Bitmap(rw,rh,PixelFormat.Format32bppArgb);
                    for (int j=0; j<rh; j++) for (int i=0; i<rw; i++)
                    {
                        float u = (left+i+.5f)/sw, t = (top+j+.5f)/sh;
                        Color c = source.GetPixel(left+i,top+j);
                        // Narrow curved stream, excludes rocks and the bridge.
                        float q = Math.Max(0f,Math.Min(1f,(t-.13f)/.15f));
                        float center = .765f-.039f*q;
                        float edge = Math.Max(0f,1f-Math.Abs(u-center)/(.019f+.008f*q));
                        float end = Math.Max(0f,Math.Min(1f,Math.Min((t-.13f)*90f,(.28f-t)*90f)));
                        float pale = Math.Max(0f,Math.Min(1f,(Math.Min(c.G,c.B)-c.R+18f)/45f));
                        float mask = edge*end*pale*(c.A/255f);
                        if (mask <= .01f) continue;
                        // Reconstruct a subdued backing from the original water colour.
                        int br=(int)(c.R*(1-mask)+55*mask), bg=(int)(c.G*(1-mask)+103*mask), bb=(int)(c.B*(1-mask)+112*mask);
                        baseImage.SetPixel(left+i,top+j,Color.FromArgb(c.A,br,bg,bb));
                        for(int k=0;k<frames.Length;k++)
                        {
                            // Advect source detail down the curved stream; wrap only the sampled detail.
                            double phase = q - k/(double)frames.Length;
                            float sampleQ = (float)(phase-Math.Floor(phase));
                            float sampleU = u + .039f*(q-sampleQ);
                            int sx = Math.Max(0,Math.Min(sw-1,(int)(sampleU*sw)));
                            int sy = Math.Max(0,Math.Min(sh-1,(int)((.13f+.15f*sampleQ)*sh)));
                            Color detail = source.GetPixel(sx,sy);
                            float pulse = (float)(.5+.5*Math.Sin(2*Math.PI*(q*3-k/(double)frames.Length*3+u*17)));
                            int alpha = (int)(mask*(155+100*pulse));
                            frames[k].SetPixel(i,j,Color.FromArgb(alpha,
                                (c.R+detail.R)/2,(c.G+detail.G)/2,(c.B+detail.B)/2));
                        }
                    }
                    // Two conservative water-only regions. Colour gating excludes foliage,
                    // bridge and rocks; the original alpha silhouette is never expanded.
                    for (int k=0;k<poolFrames.Length;k++)
                    {
                        int pw=Math.Max(1,sw/2), ph=Math.Max(1,sh/2);
                        var pool = new Bitmap(pw,ph,PixelFormat.Format32bppArgb);
                        poolFrames[k]=pool;
                        for(int j=0;j<ph;j++) for(int i=0;i<pw;i++)
                        {
                            float u=(i+.5f)/pw, t=(j+.5f)/ph;
                            float upper=1f-((u-.50f)/.23f)*((u-.50f)/.23f)-((t-.35f)/.075f)*((t-.35f)/.075f);
                            float lower=1f-((u-.48f)/.25f)*((u-.48f)/.25f)-((t-.69f)/.13f)*((t-.69f)/.13f);
                            float edge=Math.Max(0f,Math.Min(1f,Math.Max(upper,lower)*4f));
                            if(edge<=0f) continue;
                            Color c=source.GetPixel(Math.Min(sw-1,(int)(u*sw)),Math.Min(sh-1,(int)(t*sh)));
                            float water=Math.Max(0f,Math.Min(1f,(Math.Min(c.G,c.B)-c.R-12f)/35f));
                            if(water<=0f || c.A<240) continue;
                            double wave=2*Math.PI*(u*8+t*13-k/(double)poolFrames.Length);
                            double wave2=2*Math.PI*(u*17-t*7+k/(double)poolFrames.Length);
                            float light=(float)Math.Max(0,Math.Sin(wave)*.7+Math.Sin(wave2)*.3);
                            int a=(int)(edge*water*light*36f);
                            if(a>0) pool.SetPixel(i,j,Color.FromArgb(a,174,231,228));
                        }
                    }
                    _lotusRegion=region; _lotusBase=baseImage; _lotusFrames=frames; _lotusPoolFrames=poolFrames;
                }
                catch { baseImage?.Dispose(); foreach(var frame in frames) frame?.Dispose(); foreach(var frame in poolFrames) frame?.Dispose(); return false; }
            }
            float w=p[1].X-p[0].X,h=p[2].Y-p[0].Y;
            g.DrawImage(_lotusBase,p[0].X,p[0].Y,w,h);
            int step=quality==GfxQuality.High?40:80;
            int frameIndex=(int)((now/step)%_lotusFrames.Length);
            if(frameIndex<0) frameIndex+=_lotusFrames.Length;
            if (_lotusPoolFrames != null) g.DrawImage(_lotusPoolFrames[frameIndex],p[0].X,p[0].Y,w,h);
            var r=_lotusRegion;
            g.DrawImage(_lotusFrames[frameIndex],p[0].X+w*r.X/_lotusBase.Width,
                p[0].Y+h*r.Y/_lotusBase.Height,w*r.Width/_lotusBase.Width,h*r.Height/_lotusBase.Height);
            return true;
        }

        // Lotus garden atlas profile: measured on the original 512 x 498 composite.
        // Only the waterfall and its immediate impact pool are animated; no tile water is added.
        private void DrawLotusWaterfall(IGfx g, ViewState v, float x, float y, float w, float h, long now)
        {
            if (!v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low || w < 48f || h < 48f) return;
            if (x + w < 0 || x > v.Width || y + h < 0 || y > v.Height) return;
            bool high = v.Settings.Quality == GfxQuality.High && w >= 150f;
            int count = Math.Min(high ? 22 : 10, Math.Max(0, _particleBudget - (high ? 8 : 4)) / 2);
            for (int i = 0; i < count; i++)
            {
                double phase = now / (520.0 + (i % 5) * 73.0) + i * .61803398875;
                float f = (float)(phase - Math.Floor(phase));
                float q = f * (.55f + .45f * f);
                float lane = ((i * 7 % 19) / 18f - .5f) * .039f;
                float u = .765f - .035f * q + lane;
                float t = .145f + .122f * q;
                float end = Math.Min(.274f, t + .014f + .025f * q);
                int a = 16 + 16 * (int)(5f * Math.Sin(f * Math.PI));
                g.DrawLine(_res.Pen(a, 221, 247, 252, high && i % 3 == 0 ? 2f : 1f),
                    x+w*u, y+h*t, x+w*(u-.004f), y+h*end);
                _particleBudget--;
            }
            // Small expanding ripples confined to the visible impact pool.
            int rings = high ? 3 : 2;
            for (int i = 0; i < rings && _particleBudget > 0; i++)
            {
                double phase = now / 1350.0 + i / (double)rings;
                float f = (float)(phase - Math.Floor(phase));
                float r = w * (.014f + .057f*f);
                int a = 8 * (int)(10f * (1f-f) * Math.Min(1f, f*9f));
                if (a <= 0) continue;
                g.DrawArc(_res.Pen(a, 219, 247, 249, 1f), x+w*.724f-r, y+h*.294f-r*.24f,
                    r*2f, r*.48f, 5f, 170f);
                _particleBudget--;
            }
            // Foam and mist stay at the waterfall foot, not the bridge or grass.
            int spray = high ? 14 : 6;
            for (int i = 0; i < spray && _particleBudget > 0; i++)
            {
                bool mist = i % 3 == 0;
                double phase = now / (mist ? 1250.0 : 480.0 + (i%4)*65.0) + i*.61803398875;
                float f = (float)(phase - Math.Floor(phase));
                float env = (float)Math.Sin(f*Math.PI);
                int a = 8 * (int)((mist ? 5f : 14f)*env);
                if (a <= 0) continue;
                float side = i%2 == 0 ? -1f : 1f;
                float px = x+w*(.724f+side*(.008f+.040f*f));
                float py = y+h*(.286f-(mist ? .032f*f : .036f*4f*f*(1f-f)));
                float r = Math.Max(.65f,w*(mist ? .009f+.013f*f : .003f+.003f*(1f-f)));
                g.FillEllipse(_res.Brush(a, 224, 248, 250), px-r, py-r*.55f, r*2f, r*1.1f);
                _particleBudget--;
            }
        }

        // WV08C: separate procedural overlay, shared by atlas and bitmap paths.
        private void DrawEasternWaterfall(IGfx g, ViewState v, float x, float y, float w, float h, long now)
        {
            if (!v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low || w < 24f || h < 24f ||
                x+w < 0 || x > v.Width || y+h < 0 || y > v.Height) return;
            bool high = v.Settings.Quality == GfxQuality.High && w >= 64f;
            int lanes = Math.Min(high ? 20 : 9, Math.Max(0, _particleBudget - (high ? 9 : 5)) / 3);
            // Keep the animated streaks within the existing sprite's central water band.
            for (int i = 0; i < lanes; i++)
            {
                double phase = now / (650.0 + (i%5)*110.0) + i*.61803398875;
                float f = (float)(phase-Math.Floor(phase));
                float q = f*(.22f+.78f*f);
                float u = .43f+.19f*((i*7%19)/18f);
                float a = .20f+.56f*q;
                float b = Math.Min(.76f, a+.025f+.055f*q);
                if (b <= a) continue;
                int alpha = 8+8*(int)(7*Math.Sin(f*Math.PI));
                g.DrawLine(_res.Pen(alpha, 225, 249, 255, 1f), x+w*u, y+h*a,
                    x+w*(u-.008f), y+h*b);
                _particleBudget--;
            }
            int rings = high ? 3 : 2;
            for (int i=0; i<rings && _particleBudget>0; i++)
            {
                double phase = now/1600.0+i/(double)rings;
                float f = (float)(phase-Math.Floor(phase));
                float r = w*(.04f+.15f*f);
                int alpha = 8*(int)(8*(1-f)*Math.Min(1f,f*8f));
                if (alpha<=0) continue;
                g.DrawArc(_res.Pen(alpha, 218, 245, 250, 1f), x+w*.5f-r,
                    y+h*.81f-r*.23f, r*2f, r*.46f, 12f, 156f);
                _particleBudget--;
            }
            // Keep foam inside the existing impact pool; reserve spray budget.
            int foam = Math.Min(high ? 6 : 3, Math.Max(0, _particleBudget - (high ? 4 : 2)) / 2);
            for (int i = 0; i < foam; i++)
            {
                double phase = now / 1050.0 + i * .61803398875;
                float f = (float)(phase - Math.Floor(phase));
                float side = i % 2 == 0 ? -1f : 1f;
                float cx = x + w * (.5f + side * (.025f + .10f * f));
                float cy = y + h * (.77f + .035f * f);
                float r = Math.Max(.75f, w * (.012f + .018f * f));
                int alpha = 8 * (int)(9f * Math.Sin(f * Math.PI));
                if (alpha <= 0) continue;
                g.FillEllipse(_res.Brush(alpha, 224, 248, 250), cx-r, cy-r*.25f, r*2f, r*.5f);
                _particleBudget--;
            }
            DrawWaterfallSpray(g, v, x+w*.5f, y+h*.76f, w*.62f, now);
        }

        // HD composite overlays: deterministic phases, bounded draw calls, no new textures.
        private void DrawWaterfallFlow(IGfx g, ViewState v, float x, float y, float w, float h, long now)
        {
            if (!v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low || w < 24f || h < 24f) return;
            if (x + w < 0 || x > v.Width || y + h < 0 || y > v.Height) return;
            bool high = v.Settings.Quality == GfxQuality.High && w >= 64f;
            int count = high ? 16 : 7;
            // Reserve part of the shared budget for impact effects.
            int flowLimit = Math.Min(count, _particleBudget / 2);
            for (int i = 0; i < flowLimit; i++)
            {
                double phase = now / (720.0 + (i % 4) * 95.0) + i * .61803398875;
                float f = (float)(phase - Math.Floor(phase));
                float fall = f * (.45f + .55f * f);
                float envelope = (float)Math.Sin(f * Math.PI);
                float px = x + w * (.43f + .19f * ((i * 7 % 17) / 16f));
                float py = y + h * (.32f + .32f * fall);
                int alpha = 8 + 8 * (int)(envelope * 5f);
                float length = h * (.018f + .045f * fall);
                g.DrawLine(_res.Pen(alpha, 224, 249, 255, 1f), px, py, px - w * .008f, py + length);
                _particleBudget--;
            }
            // Impact rings are drawn before spray so the mist covers their origin.
            int rings = high ? 3 : 1;
            for (int i = 0; i < rings && _particleBudget > 0; i++)
            {
                double phase = now / 1900.0 + i / (double)rings;
                float f = (float)(phase - Math.Floor(phase));
                float r = w * (.045f + .21f * f);
                int a = 8 * (int)(6f * (1f - f) * Math.Min(1f, f * 8f));
                if (a <= 0) continue;
                g.DrawArc(_res.Pen(a, 218, 245, 250, 1f), x+w*.5f-r, y+h*.81f-r*.23f, r*2f, r*.46f, 12f, 156f);
                _particleBudget--;
            }
            DrawWaterfallSpray(g, v, x+w*.50f, y+h*.76f, w*.62f, now);
        }

        // Visual-only impact mist and ballistic spray; shared frame particle budget.
        private void DrawWaterfallSpray(IGfx g, ViewState v, float sx, float sy, float width, long now)
        {
            if (!v.Settings.DrawAir || v.Settings.Quality == GfxQuality.Low || width < 24f) return;
            if (sx + width < 0 || sx - width > v.Width || sy + width < 0 || sy - width > v.Height) return;
            bool high = v.Settings.Quality == GfxQuality.High && width >= 40f;
            int count = high ? 12 : 5;
            float fog = Math.Clamp(_environmentWeather.Fog, 0f, 1f);
            float rain = Math.Clamp(_environmentWeather.Rain, 0f, 1f);
            // Interleave mist and droplets so both survive a reduced frame budget.
            for (int i = 0; i < count && _particleBudget > 0; i++)
            {
                bool mist = i % 3 == 0;
                double t = now / (mist ? 2300.0 : 850.0 + (i % 4) * 100.0) + i * .61803398875;
                float f = (float)(t - Math.Floor(t));
                float envelope = (float)Math.Sin(f * Math.PI);
                int a = 8 * (int)((mist ? 4f * (1f + .5f*fog + .25f*rain) : 9f) * envelope);
                if (a <= 0) continue;
                float side = i % 2 == 0 ? -1f : 1f;
                float x = sx + side * width * (.035f + (mist ? .26f : .38f) * f) * (.65f + .1f * (i % 4));
                // Slow mist expansion, with ballistic droplets returning to the pool.
                float y = sy - width * (mist ? .045f + .19f * f : .24f * 4f * f * (1f-f));
                if (mist) x += width * .045f * f * (float)Math.Sin(now / 2100.0 + i * .7);
                float r = Math.Max(1f, width * (mist ? .045f + .09f * f : .009f + .008f * (1f-f)));
                g.FillEllipse(_res.Brush(a, 214, 245, 247), x-r, y-r*.55f, r*2f, r*1.1f);
                _particleBudget--;
            }
        }

        // Foundation profiles are normalized atlas coordinates, not collision geometry.
        private static bool HasFoundation(string sprite) => !string.IsNullOrEmpty(sprite) &&
            (sprite == "bamboo_house_01" || sprite.StartsWith("house_", StringComparison.Ordinal) || sprite.StartsWith("shop_", StringComparison.Ordinal));

        public void DrawFoundationShadow(IGfx g, ViewState v, int index)
        {
            MapObject o = _map.Objects[index];
            if (!_map.Templates.TryGetValue(o.Template, out var t) || !HasFoundation(t.Sprite)) return;
            float w = t.Width * o.Scale, h = t.Height * o.Scale;
            if (w <= 0f || h <= 0f || w * v.Scale < 3 || h * v.Scale < 3) return;
            // Front corner and side wall differ between the cottage, long houses and stalls.
            float left = 0.08f, right = 0.94f, back = 0.68f, front = 0.96f, corner = 0.57f;
            if (t.Sprite == "house_k1") { left = 0.09f; right = 0.94f; back = 0.73f; corner = 0.53f; }
            else if (t.Sprite.StartsWith("house_", StringComparison.Ordinal)) { left = 0.04f; right = 0.96f; back = 0.76f; corner = 0.77f; }
            else if (t.Sprite == "shop_cloth" || t.Sprite == "shop_tavern") { back = 0.64f; corner = 0.62f; }
            FoundationPoint(v, o, t, w, h, 0, left, (back + front) * 0.5f);
            FoundationPoint(v, o, t, w, h, 1, 0.46f, back);
            FoundationPoint(v, o, t, w, h, 2, right, (back + front) * 0.5f);
            FoundationPoint(v, o, t, w, h, 3, corner, front);
            float cx = 0f, cy = 0f;
            for (int i = 0; i < 4; i++) { cx += _foundation[i].X * 0.25f; cy += _foundation[i].Y * 0.25f; }
            // Ground art is drawn before the contact shadow, in the same local coordinate space.
            DrawFoundationArt(g, v, o, t, w, h, "ground_foundation_dirt", -0.10f, back - 0.05f, 1.20f, front - back + 0.18f);
            // Entrance/service frontage is measured in unflipped atlas coordinates.
            // Keep the art non-blocking; the existing server collider remains authoritative.
            if (TryEntrance(t.Sprite, out float entrance, out float threshold, out float span))
                DrawFoundationArt(g, v, o, t, w, h, "ground_foundation_steps", entrance - span * 0.5f, threshold, span, 0.16f);
            ShadowStyle.Lit(out int r, out int gg, out int b, out float mul, out float len);
            bool detail = w * v.Scale >= 18;
            if (HqShadows && _map.ZoneId == 1 && detail && v.Scale >= 5 && v.Settings.Quality != GfxQuality.Low)
                DrawHqCast(g, v, cx, cy, (float)(w * v.Scale) * 0.39f, (float)(h * v.Scale) * 0.12f,
                    (float)(Math.Min(h * 0.34f, w * 0.40f) * v.Scale), 48f);
            else if ((_map.ZoneId == 1 || _map.ZoneId == 2) && detail && v.Settings.Quality != GfxQuality.Low)
                FoundationLayer(g, cx, cy, 1.18f, 1.18f, 30f * mul, r, gg, b, (float)(w * v.Scale) * 0.09f * len, (float)(h * v.Scale) * 0.025f * len);
            if (detail)
            {
                bool hqContact = HqShadows && ShadowStyle.HqContactEnabled(v, (float)(w * v.Scale) * 0.39f);
                FoundationLayer(g, cx, cy, hqContact ? 1.30f : 1.24f, hqContact ? 1.48f : 1.42f,
                    (hqContact ? 32f : 25f) * mul, r, gg, b, 0f, 0f);
            }
            FoundationLayer(g, cx, cy, 1.12f, 1.20f, 52f * mul, r, gg, b, 0f, 0f);
            FoundationLayer(g, cx, cy, 1.02f, 1.08f, 105f * mul, r, gg, b, 0f, 0f);
        }

        private static bool TryEntrance(string sprite, out float u, out float q, out float span)
        {
            q = 0.94f; span = 0.30f;
            if (sprite.EndsWith("_premium3", StringComparison.Ordinal))
                sprite = sprite.Substring(0, sprite.Length - "_premium3".Length);
            switch (sprite)
            {
                case "house_k1": u = 0.43f; q = 0.94f; span = 0.28f; return true;
                case "house_k2": u = 0.49f; return true;
                case "house_k3": u = 0.49f; return true;
                case "house_k4": u = 0.49f; return true;
                case "house_k5": u = 0.49f; return true;
                case "shop_alchemy": u = 0.38f; q = 0.93f; span = 0.34f; return true;
                case "shop_armory": u = 0.40f; span = 0.34f; return true;
                case "shop_produce": u = 0.32f; span = 0.38f; return true;
                case "shop_general": u = 0.39f; span = 0.38f; return true;
                default: u = 0f; return false;
            }
        }

        private static bool IsGardenStructure(string sprite) => !string.IsNullOrEmpty(sprite) &&
            (sprite.StartsWith("bamboo_water_", StringComparison.Ordinal) ||
             sprite == "bamboo_house_01" || sprite == "bamboo_bench_01");

        private static bool HasNaturalContact(string sprite) => !string.IsNullOrEmpty(sprite) &&
            (sprite.StartsWith("tree_", StringComparison.Ordinal) || (sprite.StartsWith("spring_tree_", StringComparison.Ordinal) || sprite.StartsWith("village_cherry_", StringComparison.Ordinal)) ||
             sprite.StartsWith("pine_", StringComparison.Ordinal) || sprite.StartsWith("bamboo_", StringComparison.Ordinal) ||
             sprite.StartsWith("spring_bamboo_", StringComparison.Ordinal) || sprite.StartsWith("rock_", StringComparison.Ordinal) || IsVillageProp(sprite));

        internal static bool IsGardenNightLight(string sprite) =>
            sprite == "bamboo_water_pavilion_base_01" ||
            sprite == "bamboo_water_bridge_ns" || sprite == "bamboo_water_bridge_ew";

        internal static bool IsVillageLantern(string sprite) => sprite == "village_stone_lantern" || sprite == "village_post_lantern" || sprite == "h07e_stone_lantern";

        private static bool IsVillageProp(string sprite) => IsVillageLantern(sprite) || sprite == "village_carved_bench" || sprite == "village_garden_fence" || sprite == "fence_h" || sprite == "prop_bench" || sprite == "prop_bench_bush" || sprite == "crate" || sprite == "barrel" || sprite == "lamp" || sprite == "spring_lantern_01" || sprite == "sign";

        public bool HasNaturalContactAt(int index) =>
            _contactKinds[index] == 2;

        // Small alpha-only canopy masks, created on demand in the world pass.
        private readonly Dictionary<string, Bitmap> _bambooShadowMasks = new Dictionary<string, Bitmap>();
        private int _silhouetteBudget;
        private readonly PointF[] _bambooShadowQuad = new PointF[3];

        private bool DrawBambooSilhouette(IGfx g, ViewState v, MapObject o, ObjectTemplate t, float w, float h)
        {
            if (!HqShadows || v.Settings.Quality != GfxQuality.High || v.Scale < 5 || w < 36f || _silhouetteBudget <= 0 ||
                (o.Rotation != 0f && o.Rotation != 360f) || _map.ZoneId != 1) return false;
            if (t.Sprite != "bamboo_a" && t.Sprite != "bamboo_b" && t.Sprite != "bamboo_c") return false;
            ShadowStyle.Lit(out int r, out int gg, out int b, out float mul, out float len);
            if (mul < .35f || len < .15f) return false;
            int strength = Math.Clamp((int)Math.Round(mul * 4f), 1, 5);
            string key = t.Sprite + (o.Flip ? "_flip" : "") + "_" + strength;
            if (!_bambooShadowMasks.TryGetValue(key, out Bitmap mask))
            {
                Bitmap art = Sprite(t.Sprite, o.Flip);
                if (art == null) return false;
                mask = new Bitmap(128, 128, PixelFormat.Format32bppPArgb);
                try
                {
                    using (Graphics gr = Graphics.FromImage(mask))
                    using (var attr = new ImageAttributes())
                    {
                        gr.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        attr.SetColorMatrix(new ColorMatrix(new float[][] {
                            new float[] {0,0,0,0,0}, new float[] {0,0,0,0,0},
                            new float[] {0,0,0,0,0}, new float[] {0,0,0,.07f * strength,0},
                            new float[] {.08f,.12f,.07f,0,1} }));
                        gr.DrawImage(art, new Rectangle(0,0,128,128), 0,0,art.Width,art.Height,GraphicsUnit.Pixel,attr);
                    }
                    _bambooShadowMasks.Add(key, mask);
                }
                catch { mask.Dispose(); return false; }
            }
            float x = v.ToScreenX(o.X), y = (v.ToScreenY(o.Y) - v.Px(NaturalObjectLift(o, t)));
            float cast = Math.Min(h * .62f, w * .72f) * Math.Clamp(len, .15f, 1.25f);
            float spread = w * .85f, depth = Math.Max(h * .32f, cast * .24f + 1f);
            float pivot = o.Flip ? 1f - t.PivotX : t.PivotX;
            // Project the sprite's alpha onto the ground, anchored at its foot.
            float left = x - spread * pivot;
            float top = y - depth * t.PivotY;
            float dx = cast * ShadowStyle.CastX, dy = cast * ShadowStyle.CastY;
            float bendX = Sway(t.Sprite, o, h, _bambooFrameNow, v.Settings.Quality) * .65f;
            dx += bendX; // preserve the projected pivot while the canopy moves
            float shiftX = dx * t.PivotY;
            float shiftY = dy * t.PivotY;
            _bambooShadowQuad[0] = new PointF(left + shiftX, top + shiftY);
            _bambooShadowQuad[1] = new PointF(left + shiftX + spread, top + shiftY);
            _bambooShadowQuad[2] = new PointF(left + shiftX - dx, top + shiftY + depth - dy);
            g.DrawImage(mask, _bambooShadowQuad);
            _silhouetteBudget--;
            return true;
        }

        public void DrawNaturalContact(IGfx g, ViewState v, int index)
        {
            MapObject o = _map.Objects[index];
            if (!_map.Templates.TryGetValue(o.Template, out var t) || !HasNaturalContact(t.Sprite)) return;
            float w = t.Width * o.Scale, h = t.Height * o.Scale;
            BambooVisualSize(t, o, ref w, ref h);
            float sw = Math.Abs(w * (float)v.Scale), sh = Math.Abs(h * (float)v.Scale);
            if (sw < 3f || sh < 3f) return;
            // Garden architecture is not vegetation: no dirt patches, forest shafts or canopy shadows.
            if (IsGardenStructure(t.Sprite))
            {
                DrawGardenShadow(g, v, o, t, sw, sh);
                return;
            }
            bool bamboo = IsBambooPlant(t.Sprite);
            bool rock = t.Sprite.StartsWith("rock_");
            if (!IsVillageProp(t.Sprite) && sw >= (bamboo ? 36f : 24f) && v.Scale >= 5)
            {
                float width = bamboo ? 0.48f : rock ? 0.70f : 0.42f;
                float depth = rock ? 0.18f : 0.12f;
                float u = o.Flip ? 1f - t.PivotX : t.PivotX;
                DrawFoundationArt(g, v, o, t, w, h, "ground_foundation_dirt", u - width * 0.5f,
                    t.PivotY - depth * 0.5f, width, depth);
            }
            // World-anchored foliage light patches, before the sorted object pass.
            bool springLight = _map.ZoneId == 1 && (bamboo || (t.Sprite.StartsWith("spring_tree_", StringComparison.Ordinal) || t.Sprite.StartsWith("village_cherry_", StringComparison.Ordinal)));
            if (((_map.ZoneId == 2 && bamboo) || springLight) && sw >= 36f && v.Scale >= 5 &&
                v.Settings.DrawAir && v.Settings.Quality != GfxQuality.Low && _summerLightBudget > 0)
            {
                float daylight = Math.Clamp(1f - ShadowStyle.Dark * 2f, 0f, 1f);
                float clear = Math.Clamp(1f - .65f * _environmentWeather.Rain - .35f * _environmentWeather.Storm, 0f, 1f);
                float x = v.ToScreenX(o.X), y = (v.ToScreenY(o.Y) - v.Px(NaturalObjectLift(o, t)));
                int count = v.Settings.Quality == GfxQuality.High ? 3 : 1;
                for (int i = 0; i < count && _summerLightBudget > 0; i++)
                {
                    double phase = o.X * .71 + o.Y * .43 + i * 2.39996;
                    float cx = x + sw * (.43f * (float)Math.Cos(phase) + .12f * ShadowStyle.CastX);
                    float cy = y + sw * (.19f * (float)Math.Sin(phase) + .12f * ShadowStyle.CastY);
                    float r = sw * (.08f + .025f * i);
                    if (cx + r < 0 || cx - r > v.Width || cy + r < 0 || cy - r > v.Height) continue;
                    float pulse = .8f + .2f * (float)Math.Sin(Environment.TickCount64 * .001 + phase);
                    int a = 4 * (int)(daylight * clear * pulse * 7f);
                    if (a <= 0) continue;
                    int warmth = (int)Math.Round(Math.Clamp(_environmentWeather.Dusk, 0f, 1f) * 4f);
                    g.FillEllipse(springLight ? _res.Brush(a, 255, 239 - warmth * 5, 187 - warmth * 7) : _res.Brush(a, 249, 231, 159),
                        cx-r, cy-r*.45f, r*2f, r*.9f);
                    _summerLightBudget--;
                }
            }
            if (_ambientPatchBudget > 0 && v.Scale >= 5 && sw >= 24f && (bamboo || rock))
            {
                // Sparse stable selection limits overlapping forest shading.
                double seed = o.X * .371 + o.Y * .619;
                if (rock || seed - Math.Floor(seed) < .35)
                {
                    ShadowStyle.AmbientPatch(g, _res, v.ToScreenX(o.X), (v.ToScreenY(o.Y) - v.Px(NaturalObjectLift(o, t))),
                        sw * (bamboo ? .48f : .40f), sw * (bamboo ? .24f : .18f),
                        bamboo ? 26f : 32f, v.Settings.Quality == GfxQuality.High);
                    _ambientPatchBudget--;
                }
            }
            if (bamboo) DrawForestAtmosphere(g, v, o, sw, sh, v.Px(NaturalObjectLift(o, t)));
            // Natural types do not use the building corner array.
            if (bamboo && DrawBambooSilhouette(g, v, o, t, sw, sh))
            {
                float contact = Math.Min(sw * .30f, Math.Max(t.FootRadius * o.Scale * (float)v.Scale * .85f, sw * .19f));
                ShadowStyle.HqContact(g, _res, v.ToScreenX(o.X), (v.ToScreenY(o.Y) - v.Px(NaturalObjectLift(o, t))), contact, contact * .42f, 126f, true);
            }
            else
                DrawMapShadow(g, v, t.Sprite, v.ToScreenX(o.X), (v.ToScreenY(o.Y) - v.Px(NaturalObjectLift(o, t))), sw, sh,
                    Math.Abs(t.FootRadius * o.Scale * (float)v.Scale), _corner);
        }

        // Ground-pass approximation: no shadow is painted over depth-sorted actors.
        // Roof and base share an anchor; the base alone owns the contact shadow.
        private void DrawGardenShadow(IGfx g, ViewState v, MapObject o, ObjectTemplate t, float w, float h)
        {
            float x = v.ToScreenX(o.X), y = v.ToScreenY(o.Y);
            bool detail = v.Settings.Quality != GfxQuality.Low && w >= 18f;
            bool high = HqShadows && detail && v.Settings.Quality == GfxQuality.High;
            switch (t.Sprite)
            {
                case "bamboo_water_pavilion_base_01":
                    ShadowStyle.Contact(g, _res, x, y - h * .36f, w * .47f, h * .48f, 110f, detail);
                    if (HqShadows && _map.ZoneId == 1 && detail)
                        ShadowStyle.AmbientPatch(g, _res, x, y - h * .36f,
                            w * .51f, h * .58f, 42f, high);
                    break;
                case "bamboo_house_01":
                    ShadowStyle.Contact(g, _res, x, y, w * .38f, h * .16f, 105f, detail);
                    if (HqShadows && detail)
                        DrawHqCast(g, v, x, y, w * .38f, h * .18f, Math.Min(h * .55f, w * .40f), 76f);
                    break;
                case "bamboo_bench_01":
                    ShadowStyle.Contact(g, _res, x, y, w * .42f, h * .20f, 78f, detail);
                    break;
                case "bamboo_water_pavilion_roof_01":
                    if (HqShadows && detail)
                        DrawHqCast(g, v, x, y - h * .22f, w * .46f, h * .27f,
                            Math.Min(h * .65f, w * .32f), 76f);
                    break;
                case "bamboo_water_bridge_ns":
                case "bamboo_water_bridge_ew":
                    ShadowStyle.Contact(g, _res, x, y, w * .56f, h * .56f, 78f, detail);
                    if (high) ShadowStyle.Canopy(g, _res, x, y, w * .48f, h * .44f,
                        Math.Min(w,h) * .16f, 48f, false);
                    break;
                case "bamboo_water_rail_ns":
                case "bamboo_water_rail_ew":
                    if (HqShadows && detail)
                        DrawHqCast(g, v, x, y, w * .52f, h * .52f, Math.Min(w,h) * .65f, 40f);
                    break;
            }
        }

        // Ground-pass stylized shafts and mist, independent of zone ID.
        private void DrawForestAtmosphere(IGfx g, ViewState v, MapObject o, float w, float h, float groundLift)
        {
            if (_forestAtmosphereBudget <= 0 || !v.Settings.DrawAir || v.Scale < 5 || w < 36f || v.Settings.Quality == GfxQuality.Low || h < 24f) return;
            double seed = o.X * .371 + o.Y * .619;
            // Stable sparse selection avoids a shaft at every bamboo clump.
            if (seed - Math.Floor(seed) > .28) return;
            float x = v.ToScreenX(o.X), y = v.ToScreenY(o.Y) - groundLift;
            if (x+w < 0 || x-w > v.Width || y+w < 0 || y-h > v.Height) return;
            long now = _bambooFrameNow;
            float wind = (float)Math.Clamp(MapEnvironment.Wind(o.X, o.Y, now, _environmentWeather), -2.0, 2.0);
            float rain = Math.Clamp(_environmentWeather.Rain, 0f, 1f);
            float storm = Math.Clamp(_environmentWeather.Storm, 0f, 1f);
            float fog = Math.Clamp(_environmentWeather.Fog, 0f, 1f);
            float day = Math.Clamp(1f - ShadowStyle.Dark * 2f, 0f, 1f);
            float clear = Math.Clamp(1f - .65f*rain - .8f*storm - .6f*fog, 0f, 1f);
            bool high = v.Settings.Quality == GfxQuality.High;
            float moon = _map.ZoneId == 1 ? Math.Clamp(_environmentWeather.Night, 0f, 1f) : 0f;
            int layers = high ? 3 : 1;
            for (int i = 0; i < layers && _forestAtmosphereBudget > 0; i++)
            {
                float pulse = .8f + .2f*(float)Math.Sin(now/2400.0 + seed);
                int a = 4*(int)(Math.Max(day, moon*.72f)*clear*pulse*(high ? 3f : 4f));
                if (a <= 0) break;
                float top = x-w*.22f + wind*w*.035f;
                float end = x+w*.30f + wind*w*.06f;
                float r = w*(.14f-i*.035f);
                _forestRay[0] = new PointF(top-r*.25f, y-h*.70f);
                _forestRay[1] = new PointF(top+r*.25f, y-h*.70f);
                _forestRay[2] = new PointF(end+r, y+w*.10f);
                _forestRay[3] = new PointF(end-r, y+w*.10f);
                g.FillPolygon(moon > .45f ? _res.Brush(a, 154, 190, 245) : _res.Brush(a, 255, 239, 190), _forestRay);
                _forestAtmosphereBudget--;
            }
            float density = Math.Clamp(.04f + .48f*fog + .12f*rain + .04f*(1f-day) + .18f*moon - .20f*storm, 0f, 1f);
            int mistAlpha = 4*(int)(density*4f);
            if (mistAlpha <= 0) return;
            for (int i = 0; i < (high ? 3 : 1) && _forestAtmosphereBudget > 0; i++)
            {
                float drift = w*(.18f*(float)Math.Sin(now/3500.0 + seed+i*2.1) + wind*.06f);
                float r = w*(.30f+i*.08f);
                g.FillEllipse(moon > .45f ? _res.Brush(mistAlpha, 151, 184, 222) : _res.Brush(mistAlpha, 211, 229, 220), x+drift-r, y-w*.08f-i*w*.04f, r*2f, w*.15f);
                _forestAtmosphereBudget--;
            }
        }

        public bool HasFoundationAt(int index)
        {
            return _contactKinds[index] == 1;
        }

        private void DrawFoundationArt(IGfx g, ViewState v, MapObject o, ObjectTemplate t, float w, float h,
            string sprite, float u, float q, float width, float height)
        {
            Bitmap art = Sprite(sprite, o.Flip);
            if (art == null) return;
            if (o.Flip) u = 1f - u - width;
            for (int i = 0; i < 3; i++)
            {
                float px = u + (i == 1 ? width : 0f), py = q + (i == 2 ? height : 0f);
                ColliderMath.Rotate((px - t.PivotX) * w, (py - t.PivotY) * h, o.Rotation, out float rx, out float ry);
                _tri[i] = new PointF(v.ToScreenX(o.X + rx), v.ToScreenY(o.Y + ry) - v.Px(NaturalObjectLift(o, t)));
            }
            g.DrawImage(art, _tri);
        }

        private void FoundationPoint(ViewState v, MapObject o, ObjectTemplate t, float w, float h, int i, float u, float q)
        {
            if (o.Flip) u = 1f - u;
            ColliderMath.Rotate((u - t.PivotX) * w, (q - t.PivotY) * h, o.Rotation, out float rx, out float ry);
            _foundation[i] = new PointF(v.ToScreenX(o.X + rx), v.ToScreenY(o.Y + ry));
        }

        private void FoundationLayer(IGfx g, float cx, float cy, float sx, float sy, float alpha, int r, int gg, int b, float dx, float dy)
        {
            int a = Math.Clamp((int)Math.Round(alpha / 4f) * 4, 0, 255);
            if (a == 0) return;
            for (int i = 0; i < 4; i++)
                _foundationLayer[i] = new PointF(cx + (_foundation[i].X - cx) * sx + dx, cy + (_foundation[i].Y - cy) * sy + dy);
            g.FillPolygon(_res.Brush(a, r, gg, b), _foundationLayer);
        }

        private static bool HqShadows => GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableHqShadows;

        // Bounded screen-space penumbra approximation; retain the existing contact pass.
        private void DrawHqCast(IGfx g, ViewState v, float x, float y, float rx, float ry, float cast, float alpha)
        {
            ShadowStyle.Lit(out int r, out int gg, out int b, out float mul, out float len);
            cast *= Math.Clamp(len, 0f, 1.25f);
            bool high = v.Settings.Quality == GfxQuality.High;
            int layers = high && rx >= 12f ? 4 : 2;
            for (int i = 0; i < layers; i++)
            {
                float t = i / (float)(layers - 1);
                float a = alpha * Math.Clamp(mul, 0f, 1.25f) * (1f / layers);
                int opacity = Math.Clamp((int)Math.Round(a / 4f) * 4, 0, 255);
                if (opacity == 0) continue;
                ObjectShadow.CastLayer(x,y,rx,ry,cast,t,out float cx,out float cy,out float ex,out float ey);
                cx += cast * .72f * (ShadowStyle.CastX - 1f);
                cy += cast * (.72f * ShadowStyle.CastY - .24f);
                g.FillEllipse(_res.Brush(opacity, r, gg, b), cx - ex, cy - ey, ex * 2f, ey * 2f);
            }
        }

        private void DrawMapShadow(IGfx g, ViewState v, string sprite, float x, float y, float w, float h, float foot, PointF[] p)
        {
            if (NoShadow(sprite) || w < 3f || h < 3f) return;
            bool detail = v.Settings.Quality != GfxQuality.Low && v.Scale >= 5 && w >= 18f;
            bool bamboo = IsBambooPlant(sprite);
            bool tree = sprite.StartsWith("tree_") || (sprite.StartsWith("spring_tree_") || sprite.StartsWith("village_cherry_")) || sprite.StartsWith("pine_");
            if (tree || bamboo)
            {
                bool summer = _map.ZoneId == 2;
                bool spring = _map.ZoneId == 1;
                bool high = (summer || spring) && v.Settings.Quality == GfxQuality.High && detail;
                float rx = w * (bamboo ? 0.34f : 0.38f);
                if (summer) rx *= bamboo ? 1.12f : 1.06f;
                else if (spring) rx *= bamboo ? 1.06f : 1.04f;
                bool hqCast = HqShadows && spring && detail;
                if (hqCast)
                    DrawHqCast(g, v, x, y, rx * (bamboo ? 0.78f : 1f), rx * (bamboo ? 0.36f : 0.49f),
                        Math.Min(h * (bamboo ? 0.40f : 0.30f), w * 0.48f), bamboo ? 42f : 54f);
                else if (!bamboo || w >= 18f)
                    ShadowStyle.Canopy(g, _res, x, y, rx, rx * (bamboo ? 0.38f : 0.46f), Math.Min(h * (summer ? 0.25f : 0.20f), w * 0.48f), summer ? 82f : 70f, detail);
                // A second small canopy lobe approximates broken foliage shadows.
                if (!hqCast && high && w >= 36f && ShadowStyle.Dark < 0.45f)
                    ShadowStyle.Canopy(g, _res, x - rx * 0.35f, y + rx * 0.12f, rx * 0.42f, rx * 0.22f, Math.Min(h * 0.12f, w * 0.25f), spring ? 28f : 36f, false);
                float contact = Math.Min(w * 0.30f, Math.Max(foot * 0.85f, w * (bamboo ? 0.19f : 0.10f)));
                if (hqCast && ShadowStyle.HqContactEnabled(v, contact))
                    ShadowStyle.HqContact(g, _res, x, y, contact, contact * (bamboo ? 0.42f : 0.48f),
                        bamboo ? 126f : 118f, high);
                else
                    ShadowStyle.Contact(g, _res, x, y, contact, contact * (bamboo ? 0.42f : 0.48f), bamboo ? 126f : 118f, detail);
                return;
            }
            if (IsBuilding(sprite))
            {
                // Use the rotated bottom edge, not signed screen width.
                float bx = (p[2].X + p[3].X) * 0.5f;
                float by = (p[2].Y + p[3].Y) * 0.5f;
                float rx = Math.Max(w * 0.20f, Math.Abs(p[3].X - p[2].X) * 0.46f);
                float ry = Math.Max(h * 0.065f, Math.Abs(p[3].Y - p[2].Y) * 0.32f);
                if (HqShadows && _map.ZoneId == 1 && detail)
                    DrawHqCast(g, v, bx, by - h * 0.035f, rx, ry, Math.Min(h * 0.34f, w * 0.40f), 48f);
                else if ((_map.ZoneId == 1 || _map.ZoneId == 2) && v.Settings.Quality != GfxQuality.Low && detail)
                    ShadowStyle.Canopy(g, _res, bx, by - h * 0.035f, rx, ry, Math.Min(h * 0.16f, w * 0.30f), 52f, false);
                if (HqShadows && detail && ShadowStyle.HqContactEnabled(v, rx))
                    ShadowStyle.HqContact(g, _res, bx, by - h * 0.035f, rx, ry, 112f,
                        v.Settings.Quality == GfxQuality.High);
                else
                    ShadowStyle.Contact(g, _res, bx, by - h * 0.035f, rx, ry, 112f, detail);
                return;
            }
            if (IsVillageProp(sprite))
            {
                bool wide = sprite == "village_carved_bench" || sprite == "village_garden_fence" || sprite == "fence_h" || sprite == "prop_bench" || sprite == "prop_bench_bush";
                float rx = w * (wide ? 0.38f : 0.25f);
                ShadowStyle.Contact(g, _res, x, y, rx, rx * (wide ? 0.30f : 0.42f), 98f, detail);
                return;
            }
            bool low = sprite == "summer_moss_pebble" || sprite.StartsWith("rock_") || sprite.StartsWith("bush_") || sprite == "stump" || sprite == "log";
            float radius = Math.Max(w * (low ? 0.33f : 0.20f), Math.Min(foot, w * 0.48f));
            ShadowStyle.Contact(g, _res, x, y - radius * 0.08f, radius, radius * 0.44f, sprite.StartsWith("rock_") ? 118f : low ? 90f : 65f, detail);
        }

        private static bool IsBuilding(string sprite) => ObjectShadow.IsBuilding(sprite);

        private static bool NoShadow(string sprite) => ObjectShadow.NoShadow(sprite);

        private static bool IsBambooPlant(string sprite) => !string.IsNullOrEmpty(sprite) &&
            !IsGardenStructure(sprite) && (sprite.StartsWith("bamboo_", StringComparison.Ordinal) ||
            sprite.StartsWith("spring_bamboo_", StringComparison.Ordinal));

        // Three cached horizontal strips, shared by all instances of the same sprite/flip.
        private readonly Dictionary<Bitmap, Bitmap[]> _bambooBendStrips = new Dictionary<Bitmap, Bitmap[]>();
        private const long MaxBambooBendBytes = 8L * 1024 * 1024;
        private long _bambooBendBytes;
        private bool DrawBentBamboo(IGfx g, Bitmap art, PointF[] p, float sway)
        {
            if (art.Height < 3) return false;
            if (!_bambooBendStrips.TryGetValue(art, out Bitmap[] strips))
            {
                long bytes = (long)art.Width * art.Height * 4;
                if (_bambooBendStrips.Count >= 12 || bytes > MaxBambooBendBytes - _bambooBendBytes) return false;
                strips = new Bitmap[3];
                try
                {
                    for (int i = 0; i < 3; i++)
                    {
                        int a = i * art.Height / 3, b = (i + 1) * art.Height / 3;
                        strips[i] = art.Clone(new Rectangle(0, a, art.Width, b-a), PixelFormat.Format32bppPArgb);
                    }
                    _bambooBendStrips.Add(art, strips);
                    _bambooBendBytes += bytes;
                }
                catch
                {
                    foreach (Bitmap strip in strips) strip?.Dispose();
                    return false;
                }
            }
            float height = p[2].Y - p[0].Y;
            for (int i = 0; i < 3; i++)
            {
                float a = (i * art.Height / 3) / (float)art.Height;
                float b = ((i + 1) * art.Height / 3) / (float)art.Height;
                float da = sway * (1-a) * (1-a), db = sway * (1-b) * (1-b);
                _tri[0] = new PointF(p[0].X + da, p[0].Y + height*a);
                _tri[1] = new PointF(p[1].X + da, p[0].Y + height*a);
                _tri[2] = new PointF(p[0].X + db, p[0].Y + height*b);
                g.DrawImage(strips[i], _tri);
            }
            return true;
        }

        /// <summary>바람에 흔들리는 식물의 윗변 가로 이동량(화면 픽셀). 나무/덤불/풀/꽃만, 높이에 비례하고 오브젝트마다 위상이 다르다. 0 이면 흔들리지 않는다.</summary>
        private float Sway(string sprite, MapObject o, float heightPx, long now, GfxQuality quality)
        {
            if (string.IsNullOrEmpty(sprite) || IsGardenStructure(sprite) || heightPx < 12f || quality == GfxQuality.Low) return 0f;
            float amp, speed;
            if (IsBambooPlant(sprite)) { amp = .042f; speed = 1.25f; }
            else if (sprite.StartsWith("tree_") || (sprite.StartsWith("spring_tree_") || sprite.StartsWith("village_cherry_"))) { amp = .015f; speed = .75f; }
            else if (sprite.StartsWith("pine_")) { amp = .009f; speed = .65f; }
            else if (sprite == "summer_reed") { amp = .055f; speed = 1.3f; }
            else if (sprite == "summer_fern" || sprite == "summer_hydrangea") { amp = .028f; speed = 1f; }
            else if (sprite == "summer_wildflower" || sprite == "tuft_summer" || sprite == "tuft" || sprite.StartsWith("flowers_") || sprite.StartsWith("spring_blossom_") || sprite == "spring_flowerbed_01" || sprite == "village_mixed_bed") { amp = .065f; speed = 1.5f; }
            else if (sprite.StartsWith("bush_")) { amp = .023f; speed = 1f; }
            else return 0f;
            if (quality == GfxQuality.Medium && heightPx < 24f) return 0f;
            double t = now * .001, ph = o.X * .37 + o.Y * .21;
            double wind = MapEnvironment.Wind(o.X, o.Y, now, _environmentWeather);
            double local = Math.Sin(t * speed * 2.1 + ph);
            if (IsBambooPlant(sprite))
            {
                // Long travelling gust front plus a small independent canopy motion.
                double front = Math.Sin(t * .62 - o.X * .035 - o.Y * .022);
                double gust = .72 + .28 * Math.Sin(t * .23 - o.X * .012 - o.Y * .009);
                // Secondary canopy oscillation is spatially coherent but not identical per plant.
                local = local * .75 + .25 * Math.Sin(t * 3.4 + ph * 1.7);
                double rain = Math.Clamp(_environmentWeather.Rain, 0f, 1f);
                double storm = Math.Clamp(_environmentWeather.Storm, 0f, 1f);
                wind = Math.Clamp((wind * .72 + front * .28) * gust * (1 + .25 * rain + .65 * storm), -2.0, 2.0);
                local *= .55;
            }
            float lod = Math.Clamp((heightPx - 12f) / 24f, 0f, 1f);
            return Math.Clamp((float)(wind * .75 + local * .25) * amp * heightPx * lod, -12f, 12f);
        }

        /// <summary>광원 오브젝트(가로등/모닥불) 목록. 보이는 영역과 겹치는 것만.</summary>
        public void CollectLights(float wx0, float wy0, float wx1, float wy1, List<int> into)
        {
            if (_lightObjs == null)
            {
                _lightObjs = new List<int>();
                for (int i = 0; i < _map.Objects.Count; ++i) { string n = _map.Objects[i].Template; if (n == "campfire" || n == "lamp" || (_map.Templates.TryGetValue(n, out var t) && (IsVillageLantern(t.Sprite) || t.Sprite == "spring_lantern_01" || t.Sprite == "lamp" || t.Sprite == "campfire" || IsBuildingLight(t.Sprite) || (_map.ZoneId == 1 && IsGardenNightLight(t.Sprite))))) _lightObjs.Add(i); }
            }
            for (int k = 0; k < _lightObjs.Count; ++k)
            {
                MapObject o = _map.Objects[_lightObjs[k]];
                if (o.X >= wx0 && o.X <= wx1 && o.Y >= wy0 && o.Y <= wy1) into.Add(_lightObjs[k]);
            }
        }
        private List<int> _lightObjs;

        public void Dispose()
        {
            if (_terrainDisposed) return;
            _terrainDisposed = true;
            _landscape?.Dispose(); _landscape = null;
            _terrainCancel.Cancel();
            // The worker owns no disposable resources; observe faults even after zone exit.
            var pending = _pendingTerrain;
            _pendingTerrain = null;
            _terrainSnapshot = null;
            if (pending != null) _ = pending.ContinueWith(t => { var ignored = t.Exception; _terrainCancel.Dispose(); },
                System.Threading.CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            else _terrainCancel.Dispose();
            _gpuWater?.Dispose(); _gpuWater = null;
            _waterReflection?.Dispose(); _waterReflection = null;
            foreach (Baked b in _chunks.Values) ReleaseSceneImage(b.Bmp);
            _chunks.Clear();
            foreach (Baked b in _previewChunks.Values) ReleaseSceneImage(b.Bmp);
            _previewChunks.Clear();
            _previewTiles.Clear();
            _trimCandidates.Clear();
            _lightObjs?.Clear();
            if (_cosmos != null) { _cosmos.Dispose(); _cosmos = null; }
            foreach (var parts in _walkMeshTextures.Values) foreach (var part in parts) ReleaseSceneImage(part);
            _walkMeshTextures.Clear();
            _walkMesh = null;
            _valleyWaterGpu?.Dispose(); _valleyWaterGpu = null;
            ReleaseSceneImage(_valleyEmptyLayer); _valleyEmptyLayer = null;
            _lotusGpu?.Dispose(); _lotusGpu = null;
            if (_environmentLayers != null) foreach (var layer in _environmentLayers) ReleaseSceneImage(layer);
            _environmentLayers = null;
            ReleaseSceneImage(_lotusFrontRail); _lotusFrontRail = null;
            ReleaseSceneImage(_lotusBase); _lotusBase = null;
            if (_lotusFrames != null) foreach (var frame in _lotusFrames) ReleaseSceneImage(frame);
            _lotusFrames = null;
            if (_northwestFrames != null) foreach (var frame in _northwestFrames) ReleaseSceneImage(frame);
            _northwestFrames = null;
            if (_northwestLakeFrames != null) foreach (var frame in _northwestLakeFrames) ReleaseSceneImage(frame);
            _northwestLakeFrames = null;
            if (_nwForeground != null) foreach (var img in _nwForeground) ReleaseSceneImage(img);
            _nwForeground = null;
            if (_svForeground != null) foreach (var img in _svForeground) ReleaseSceneImage(img);
            _svForeground = null;
            ReleaseSceneImage(_svFountainAtlas); ReleaseSceneImage(_svFallAtlas); ReleaseSceneImage(_svForegroundAtlas);
            _svFountainAtlas = null; _svFallAtlas = null; _svForegroundAtlas = null;
            if (_svFountainFrames != null) foreach (var img in _svFountainFrames) ReleaseSceneImage(img);
            if (_svFallFrames != null) foreach (var img in _svFallFrames) ReleaseSceneImage(img);
            _svFountainFrames = null; _svFallFrames = null;
            if (_lotusPoolFrames != null) foreach (var frame in _lotusPoolFrames) ReleaseSceneImage(frame);
            _lotusPoolFrames = null;
            foreach (Bitmap b in _sprites.Values) if (b != null) ReleaseSceneImage(b);
            foreach (Bitmap b in _spritesFlip.Values) if (b != null) ReleaseSceneImage(b);
            foreach (Bitmap[] strips in _bambooBendStrips.Values)
                foreach (Bitmap strip in strips) ReleaseSceneImage(strip);
            _bambooBendStrips.Clear();
            _bambooBendBytes = 0;
            foreach (Bitmap mask in _bambooShadowMasks.Values) ReleaseSceneImage(mask);
            _bambooShadowMasks.Clear();
            _sprites.Clear(); _spritesFlip.Clear();
            ReleaseAtlas();
            _tilePx.Clear();
            _wrapAttr?.Dispose(); _wrapAttr = null;
            _fadeAttr?.Dispose(); _fadeAttr = null;
            foreach (var attr in _smoothFadeAttrs) attr?.Dispose();
        }
    }

    // Independent pond textures; isolated GL context follows WaterGpuOverlay's existing backend.
    internal sealed class LotusGpuMotion : IDisposable
    {
        [DllImport("opengl32.dll")] private static extern IntPtr wglGetCurrentDC();
        [DllImport("opengl32.dll")] private static extern IntPtr wglGetCurrentContext();
        [DllImport("opengl32.dll")] private static extern bool wglMakeCurrent(IntPtr dc, IntPtr rc);
        private global::Core.Gfx.GlContext _ctx;
        private uint _program, _vao, _water, _fall, _color, _fbo;
        private Bitmap _bitmap;
        private byte[] _pixels;
        private bool _failed, _hasFrame, _high;
        private long _lastFrame;
        private int _w, _h;
        private readonly Dictionary<string,int> _uniforms = new();
        private const string Vs = @"#version 330 core
out vec2 uv;
void main(){vec2 c=vec2(float(gl_VertexID & 1),float((gl_VertexID >> 1)&1)); uv=vec2(c.x,1.0-c.y); gl_Position=vec4(c*2.0-1.0,0.0,1.0);}";
        private const string Fs = @"#version 330 core
in vec2 uv;
out vec4 oColor;
uniform sampler2D uWater, uFall;
uniform float uTime;
uniform int uHigh;
void main(){
 vec4 w=texture(uWater,uv), f=texture(uFall,uv);
 float a=sin(uv.x*91.0+uv.y*47.0-uTime*2.0);
 float b=cos(uv.y*115.0-uv.x*32.0-uTime*1.4);
 vec4 wr=texture(uWater,clamp(uv+vec2(a,b)*0.003,0.0,1.0));
 vec3 wc=mix(w.rgb,wr.rgb,smoothstep(0.1,0.9,wr.a)*0.65);
 float sparkle=pow(max(0.0,a*b),8.0)*(uHigh==1?0.13:0.07);
 wc=mix(wc,vec3(0.75,0.96,0.94),sparkle);
 // Fixed destination alpha; upstream samples travel downwards without moving silhouette.
 float lane=sin(uv.x*180.0+sin(uv.y*50.0)*0.7);
 float travel=0.5+0.5*sin(uv.y*150.0-uTime*16.0+lane*1.8);
 vec2 fu=uv+vec2(lane*0.0015,-0.004-0.009*travel);
 vec4 fr=texture(uFall,clamp(fu,0.0,1.0));
 vec3 fc=mix(f.rgb,fr.rgb,smoothstep(0.08,0.8,fr.a)*0.7);
 fc=mix(fc,vec3(0.91,0.99,1.0),travel*0.16);
 // Premultiplied alpha composition, waterfall over water. No expansion of either mask.
 oColor=vec4(fc*f.a+wc*w.a*(1.0-f.a),f.a+w.a*(1.0-f.a));
}";
        private static uint Compile(uint type, string source)
        {
            uint s=Gl.CreateShader(type);
            try { Gl.ShaderSource(s,1,new[]{source},null); Gl.CompileShader(s); Gl.GetShaderiv(s,Gl.COMPILE_STATUS,out int ok);
                if(ok==0){var log=new StringBuilder(2048); Gl.GetShaderInfoLog(s,log.Capacity,out int len,log); throw new InvalidOperationException(log.ToString());} return s; }
            catch { Gl.DeleteShader(s); throw; }
        }
        private static void Filter(){ Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_MIN_FILTER,Gl.NEAREST); Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_MAG_FILTER,Gl.NEAREST); Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_WRAP_S,Gl.CLAMP_TO_EDGE); Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_WRAP_T,Gl.CLAMP_TO_EDGE); }
        private int Loc(string name)
        {
            if (!_uniforms.TryGetValue(name, out int location))
                _uniforms[name] = location = Gl.GetUniformLocation(_program, name);
            return location;
        }

        private static uint Upload(Bitmap image)
        {
            uint tex=Gl.GenTexture(); Gl.BindTexture(Gl.TEXTURE_2D,tex); Filter();
            Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_MIN_FILTER,Gl.LINEAR);
            Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_MAG_FILTER,Gl.LINEAR);
            var bd=image.LockBits(new Rectangle(0,0,image.Width,image.Height),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            try { Gl.TexImage2D(Gl.TEXTURE_2D,0,(int)Gl.RGBA8,image.Width,image.Height,0,Gl.BGRA,Gl.UNSIGNED_BYTE,bd.Scan0); }
            finally { image.UnlockBits(bd); }
            return tex;
        }
        private void Init(Bitmap water, Bitmap fall)
        {
            _ctx=new global::Core.Gfx.GlContext(); _ctx.Create();
            uint vs=0,fs=0;
            try { vs=Compile(Gl.VERTEX_SHADER,Vs); fs=Compile(Gl.FRAGMENT_SHADER,Fs); _program=Gl.CreateProgram(); Gl.AttachShader(_program,vs); Gl.AttachShader(_program,fs); Gl.LinkProgram(_program); Gl.GetProgramiv(_program,Gl.LINK_STATUS,out int ok); if(ok==0) throw new InvalidOperationException("Lotus shader link failed"); }
            finally { if(vs!=0) Gl.DeleteShader(vs); if(fs!=0) Gl.DeleteShader(fs); }
            _vao=Gl.GenVao(); _water=Upload(water); _fall=Upload(fall); _color=Gl.GenTexture(); _fbo=Gl.GenFbo();
        }
        internal bool TryDraw(IGfx g, Bitmap water, Bitmap fall, float x,float y,float w,float h,long now,bool high, bool tileMode = false)
        {
            if(_failed) return false;
            int tw=tileMode?(high?128:64):(high?512:256), th=tileMode?tw:(high?498:249);
            if(_hasFrame && _high==high && now>=_lastFrame && now-_lastFrame<(high?33:66)) { g.DrawImage(_bitmap,x,y,w,h); return true; }
            _hasFrame=false;
            IntPtr dc=wglGetCurrentDC(),rc=wglGetCurrentContext();
            try {
                if(_ctx==null) Init(water,fall); else _ctx.EnsureCurrent();
                if(_bitmap==null || _w!=tw || _h!=th) {
                    _bitmap?.Dispose(); _bitmap=new Bitmap(tw,th,PixelFormat.Format32bppPArgb); _pixels=new byte[tw*th*4]; _w=tw; _h=th;
                    Gl.BindTexture(Gl.TEXTURE_2D,_color); Filter(); Gl.TexImage2D(Gl.TEXTURE_2D,0,(int)Gl.RGBA8,tw,th,0,Gl.RGBA,Gl.UNSIGNED_BYTE,IntPtr.Zero);
                    Gl.BindFramebuffer(Gl.FRAMEBUFFER,_fbo); Gl.FramebufferTexture2D(Gl.FRAMEBUFFER,Gl.COLOR_ATTACHMENT0,Gl.TEXTURE_2D,_color,0);
                    if(Gl.CheckFramebufferStatus(Gl.FRAMEBUFFER)!=Gl.FRAMEBUFFER_COMPLETE) throw new InvalidOperationException("Lotus FBO incomplete");
                }
                Gl.BindFramebuffer(Gl.FRAMEBUFFER,_fbo); Gl.Viewport(0,0,tw,th); Gl.Disable(Gl.BLEND); Gl.Disable(Gl.DEPTH_TEST); Gl.Disable(Gl.SCISSOR_TEST); Gl.Disable(Gl.CULL_FACE);
                Gl.UseProgram(_program); Gl.BindVertexArray(_vao);
                Gl.ActiveTexture(Gl.TEXTURE0); Gl.BindTexture(Gl.TEXTURE_2D,_water); Gl.Uniform1i(Loc("uWater"),0);
                Gl.ActiveTexture(Gl.TEXTURE0+1u); Gl.BindTexture(Gl.TEXTURE_2D,_fall); Gl.Uniform1i(Loc("uFall"),1);
                Gl.Uniform1f(Loc("uTime"),(float)(now/1000.0%(100*Math.PI))); Gl.Uniform1i(Loc("uHigh"),high?1:0);
                Gl.DrawArrays(Gl.TRIANGLE_STRIP,0,4); Gl.ReadBuffer(Gl.COLOR_ATTACHMENT0); Gl.PixelStorei(Gl.PACK_ALIGNMENT,1);
                var pin=GCHandle.Alloc(_pixels,GCHandleType.Pinned); try { Gl.ReadPixels(0,0,tw,th,Gl.BGRA,Gl.UNSIGNED_BYTE,pin.AddrOfPinnedObject()); } finally { pin.Free(); }
                if(Gl.GetError()!=0) throw new InvalidOperationException("Lotus GL error");
                var bd=_bitmap.LockBits(new Rectangle(0,0,tw,th),ImageLockMode.WriteOnly,PixelFormat.Format32bppPArgb);
                try { for(int i=0;i<th;i++) Marshal.Copy(_pixels,(th-1-i)*tw*4,IntPtr.Add(bd.Scan0,i*bd.Stride),tw*4); } finally { _bitmap.UnlockBits(bd); }
                GfxImages.Touch(_bitmap); _lastFrame=now; _high=high; _hasFrame=true;
            } catch(Exception ex) { _failed=true; Release(); Console.Error.WriteLine("Lotus GPU fallback: "+ex.Message); return false; }
            finally { wglMakeCurrent(dc,rc); }
            g.DrawImage(_bitmap,x,y,w,h); return true;
        }
        private void Release() { try { _ctx?.Dispose(); } catch(Exception ex) { Console.Error.WriteLine("Lotus GPU cleanup: "+ex.Message); } finally { _ctx=null; _bitmap?.Dispose(); _bitmap=null; _pixels=null; _hasFrame=false; } }
        public void Dispose() { _failed=true; if(_ctx==null && _bitmap==null) return; IntPtr dc=wglGetCurrentDC(),rc=wglGetCurrentContext(); try { Release(); } finally { wglMakeCurrent(dc,rc); } }
    }
}
