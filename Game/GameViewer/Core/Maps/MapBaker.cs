//***************************************************************************
// MapBaker.cs : 맵의 지면 한 덩어리(청크)를 픽셀로 굽는다. GL/GDI 와 무관한 순수 계산이라 콘솔 테스트로 확인한다.
// 칸마다 바닥 타일(칸별 밝기 변화 포함)을 깔고, TileBlend 가 정한 대로 우선순위가 높은 이웃 타일을 변/모서리에서 안쪽으로 번지게 섞는다.
// 번지는 깊이는 TileLook.Wobble 로 격자 점마다 정하므로 이웃 칸/이웃 청크와 끊김 없이 이어지고, 에디터(GL)와 같은 모양이 나온다.
// 그림 파일에서 읽은 타일 픽셀은 호출하는 쪽(App)이 tilePixels 로 준다. 돌려주지 않으면(null) TileDef.Color 한 가지 색이다.
//***************************************************************************
using System;
using System.Collections.Generic;
using Game.MapCore;

namespace GameViewer.Core.Maps
{
    public static class MapBaker
    {
        public const int TilePx = 32, ChunkTiles = 16;
        public const int Outside = 0;                       // 맵 밖(투명)

        private static int Shade(int argb, float k)
        {
            int r = Math.Min(255, (int)(((argb >> 16) & 255) * k + 0.5f)), g = Math.Min(255, (int)(((argb >> 8) & 255) * k + 0.5f)), b = Math.Min(255, (int)((argb & 255) * k + 0.5f));
            return unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
        }

        private static int Mix(int a, int b, float t)
        {
            if (t <= 0f) return a;
            if (t >= 1f) return b;
            int ar = (a >> 16) & 255, ag = (a >> 8) & 255, ab = a & 255, br = (b >> 16) & 255, bg = (b >> 8) & 255, bb = b & 255;
            return unchecked((int)0xFF000000) | ((int)(ar + (br - ar) * t + 0.5f) << 16) | ((int)(ag + (bg - ag) * t + 0.5f) << 8) | (int)(ab + (bb - ab) * t + 0.5f);
        }

        private static float Lerp(float a, float b, float t) { return a + (b - a) * t; }

        private static float Smooth(float t)
        {
            t = Math.Max(0f, Math.Min(1f, t));
            return t * t * (3f - 2f * t);
        }

        // Remove baked sprite borders and make opposite edges converge. Work on a
        // private copy so the atlas/provider cache is never mutated.
        private static int[] Seamless(int[] source, int n)
        {
            if (n < 8) return source;
            int[] result = new int[source.Length];
            int inset = Math.Max(1, n / 16), band = Math.Max(2, n / 5);
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                int sx = inset + x * (n - 1 - 2 * inset) / (n - 1);
                int sy = inset + y * (n - 1 - 2 * inset) / (n - 1);
                float wx = 0.5f * Smooth(1f - Math.Min(x, n - 1 - x) / (float)band);
                float wy = 0.5f * Smooth(1f - Math.Min(y, n - 1 - y) / (float)band);
                int a = Mix(source[sy*n+sx], source[sy*n+n-1-sx], wx);
                int b = Mix(source[(n-1-sy)*n+sx], source[(n-1-sy)*n+n-1-sx], wx);
                result[y*n+x] = Mix(a, b, wy);
            }
            return result;
        }

        /// <summary>타일 종류의 픽셀(tilePx x tilePx, ARGB). 호출한 쪽이 돌려주면 그것을, 아니면 한 가지 색을 쓴다. 결과는 bake 한 번 동안 보관한다.</summary>
        private static int[] PixelsOf(MapFile map, ushort id, int tilePx, Func<ushort, int[]> provider, Dictionary<ushort, int[]> cache)
        {
            if (cache.TryGetValue(id, out int[] px)) return px;
            px = provider != null ? provider(id) : null;
            if (px == null || px.Length != tilePx * tilePx)
            {
                TileDef d = map.FindTileDef(id);
                int color = d != null ? unchecked((int)0xFF000000) | (d.Color & 0xFFFFFF) : unchecked((int)0xFF4C4C4C);
                px = new int[tilePx * tilePx];
                for (int i = 0; i < px.Length; ++i) px[i] = color;
            }
            TileDef def = map.FindTileDef(id);
            if (def != null && def.Blend) px = Seamless(px, tilePx);
            cache[id] = px;
            return px;
        }

        // Zone1 natural surfaces: mix a second, world-anchored texture frequency.
        // The same coordinates are used for base and blended neighbors, including
        // across chunk boundaries. Structured bridge and water art is unchanged.
        private static bool Vary(MapFile map, ushort id)
        {
            if (map.ZoneId != 1) return false;
            var d = map.FindTileDef(id);
            return d != null && d.Blend && (d.Name == "grass" || d.Name == "meadow" ||
                d.Name == "dirt" || d.Name == "stone" || d.Name == "forest floor" || d.Name == "petal floor");
        }

        private static bool IsWater(MapFile map, int x, int y)
            => map.InBounds(x, y) && map.FindTileDef(map.Tiles[y * map.Width + x])?.Name == "water";

        // Visual shoreline coverage only. Never changes collision or tile ownership.
        private static float ShoreCell(MapFile map, int x, int y, float fallback)
        {
            if (!map.InBounds(x, y)) return fallback;
            var d = map.FindTileDef(map.Tiles[y * map.Width + x]);
            if (d == null || d.Name == "bridge" || !d.Blend) return fallback;
            return d.Name == "water" ? 1f : 0f;
        }

        private static int Sample(int[] pixels, int pi, int secondary, bool vary)
            => vary ? Mix(pixels[pi], pixels[secondary], 0.35f) : pixels[pi];

        private static float GroundHash(int x, int y)
        {
            unchecked
            {
                uint h = (uint)x * 374761393u + (uint)y * 668265263u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return ((h ^ (h >> 16)) & 65535u) / 65535f;
            }
        }

        private static float GroundNoise(float x, float y)
        {
            int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
            float u = Smooth(x - ix), v = Smooth(y - iy);
            return Lerp(Lerp(GroundHash(ix, iy), GroundHash(ix+1, iy), u),
                Lerp(GroundHash(ix, iy+1), GroundHash(ix+1, iy+1), u), v);
        }

        private static bool Natural(TileDef d) => d != null &&
            (d.Name == "grass" || d.Name == "meadow" || d.Name == "dirt" || d.Name == "forest floor");

        // Continuous road coverage from four cell centres. Other materials
        // (water, bridge, stone, forest) retain their existing blend rules.
        private static float RoadCell(MapFile map, int x, int y, float fallback, bool meadow = false, bool forest = false)
        {
            if (!map.InBounds(x,y)) return fallback;
            var d = map.FindTileDef(map.Tiles[y*map.Width+x]);
            return Natural(d) ? (d.Name == (forest ? "forest floor" : meadow ? "meadow" : "dirt") ? 1f : 0f) : fallback;
        }

        // Filter cell-centre coverage before interpolation. The same world cell
        // always yields the same value, including across chunk boundaries.
        private static float SoftRoadCell(MapFile map, int x, int y)
        {
            float c = RoadCell(map, x, y, 0f);
            float sum = 0f;
            for (int j = -1; j <= 1; ++j)
                for (int i = -1; i <= 1; ++i)
                    sum += RoadCell(map, x+i, y+j, c) *
                        (i == 0 ? 2f : 1f) * (j == 0 ? 2f : 1f);
            return .25f*c + .75f*sum/16f;
        }

        // Zone1 encounter landscape anchors (tile coordinates, visual only).
        private static readonly float[] HuntCenters = {
            52.5f, 164.5f,
            67.5f, 189.5f,
            39.5f, 204.5f,
            164.5f, 174.5f,
            184.5f, 189.5f,
            204.5f, 209.5f,
            224.5f, 179.5f,
            159.5f, 219.5f,
            229.5f, 224.5f,
            224.5f, 77.5f,
            168.5f, 69.5f,
            74.5f, 49.5f,
            49.5f, 229.5f,
            89.5f, 224.5f,
            29.5f, 174.5f,
            74.5f, 79.5f,
            230.5f, 90.5f
        };

        private static float HuntCell(int x, int y)
        {
            float weight = 0f;
            for (int i = 0; i < HuntCenters.Length; i += 2)
            {
                float dx = x + .5f - HuntCenters[i], dy = y + .5f - HuntCenters[i+1];
                weight = Math.Max(weight, Smooth(1f - (dx*dx + dy*dy)/225f));
            }
            return weight;
        }

        private static int NaturalColor(int source, float toneWeight, float grain, bool dirt)
        {
            int dark = unchecked((int)(dirt ? 0xFF80694Bu : 0xFF526D36u));
            int light = unchecked((int)(dirt ? 0xFFC0A47Bu : 0xFF91A75Au));
            int tone = Mix(dark, light, toneWeight);
            return Shade(Mix(source, tone, .32f), .92f + .16f*grain);
        }

        /// <summary>청크 (chunkX, chunkY)(청크 단위 번호)의 픽셀을 ARGB 로 굽는다. 한 변 = chunkTiles * tilePx. 맵 밖은 Outside(투명).</summary>
        public static int[] BakeChunk(MapFile map, int chunkX, int chunkY, Func<ushort, int[]> tilePixels, int tilePx = TilePx, int chunkTiles = ChunkTiles)
        {
            int side = chunkTiles * tilePx;
            int[] outPx = new int[side * side];
            Dictionary<ushort, int[]> cache = new Dictionary<ushort, int[]>();
            List<BlendEdge> edges = new List<BlendEdge>(); List<BlendCorner> corners = new List<BlendCorner>();
            // Reuse neighbor buffers throughout this bake; only grow when needed.
            int[][] edgePx = new int[4][], cornerPx = new int[4][];
            bool[] edgeVary = new bool[4], cornerVary = new bool[4];
            bool[] edgeNatural = new bool[4];
            float[] coast = new float[9];
            float[] road = new float[9], meadow = new float[9], hunt = new float[9], forest = new float[9];
            int[] sampleX = new int[tilePx], sampleY = new int[tilePx];
            float[] smoothX = new float[tilePx], smoothY = new float[tilePx];
            int cx0 = chunkX * chunkTiles, cy0 = chunkY * chunkTiles;
            float inv = 1f / tilePx;
            for (int ty = 0; ty < chunkTiles; ++ty)
            {
                for (int tx = 0; tx < chunkTiles; ++tx)
                {
                    int x = cx0 + tx, y = cy0 + ty;
                    if (!map.InBounds(x, y)) continue;
                    int[] basePx = PixelsOf(map, map.Tiles[y * map.Width + x], tilePx, tilePixels, cache);
                    bool baseVary = Vary(map, map.Tiles[y * map.Width + x]);
                    float k00 = TileLook.Noise(x / 4, y / 4);
                    float k10 = TileLook.Noise(x / 4 + 1, y / 4);
                    float k01 = TileLook.Noise(x / 4, y / 4 + 1);
                    float k11 = TileLook.Noise(x / 4 + 1, y / 4 + 1);
                    TileDef ground = map.FindTileDef(map.Tiles[y * map.Width + x]);
                    float blendDepth = ground != null && ground.Name == "dirt"
                        ? 0.90f : Math.Min(0.95f, TileLook.BlendDepth * 1.65f);
                    TileBlend.Compute(map, x, y, edges, corners);
                    bool water = ground != null && ground.Name == "water";
                    // Zone1: distinguish dry banks from bridge decks. Keep collision and
                    // tile ownership unchanged; this is only baked color detail.
                    bool spring = map.ZoneId == 1;
                    bool bridge = ground != null && ground.Name == "bridge";
                    bool bankN = false, bankS = false, bankW = false, bankE = false;
                    if (spring && !water && !bridge)
                    {
                        bankN = IsWater(map, x, y - 1); bankS = IsWater(map, x, y + 1);
                        bankW = IsWater(map, x - 1, y); bankE = IsWater(map, x + 1, y);
                    }
                    bool bank = bankN || bankS || bankW || bankE;
                    bool coastTile = false;
                    int[] coastWater = null;
                    if (spring && !bridge && ground != null && ground.Blend)
                    {
                        float own = water ? 1f : 0f;
                        for (int j = -1; j <= 1; j++) for (int i = -1; i <= 1; i++)
                        {
                            float value = ShoreCell(map, x+i, y+j, own);
                            coast[(j+1)*3+i+1] = value;
                            coastTile |= value != own;
                        }
                        if (coastTile) coastWater = PixelsOf(map, 6, tilePx, tilePixels, cache);
                    }
                    bool natural = spring && Natural(ground);
                    int[] dirtPx = null, grassPx = null, meadowPx = null, forestPx = null;
                    if (natural)
                    {
                        for (int j=-1;j<=1;j++) for (int i=-1;i<=1;i++)
                            {
                            road[(j+1)*3+i+1] = SoftRoadCell(map,x+i,y+j);
                            meadow[(j+1)*3+i+1] = RoadCell(map,x+i,y+j,0f,true);
                            forest[(j+1)*3+i+1] = RoadCell(map,x+i,y+j,0f,false,true);
                            hunt[(j+1)*3+i+1] = HuntCell(x+i,y+j);
                        }
                        dirtPx = PixelsOf(map, 3, tilePx, tilePixels, cache);
                        grassPx = PixelsOf(map, 1, tilePx, tilePixels, cache);
                        meadowPx = PixelsOf(map, 2, tilePx, tilePixels, cache);
                        forestPx = PixelsOf(map, 8, tilePx, tilePixels, cache);
                    }

                    // 이웃 타일의 픽셀(밝기는 이웃 칸의 것: 이웃 칸 안쪽과 색이 이어진다)
                    if (edgePx.Length < edges.Count) Array.Resize(ref edgePx, edges.Count);
                    if (edgeVary.Length < edges.Count) Array.Resize(ref edgeVary, edges.Count);
                    if (edgeNatural.Length < edges.Count) Array.Resize(ref edgeNatural, edges.Count);
                    for (int i = 0; i < edges.Count; ++i)
                    {
                        edgeVary[i] = Vary(map, edges[i].Tile);
                        edgeNatural[i] = Natural(map.FindTileDef(edges[i].Tile));
                        edgePx[i] = PixelsOf(map, edges[i].Tile, tilePx, tilePixels, cache);
                    }
                    if (cornerPx.Length < corners.Count) Array.Resize(ref cornerPx, corners.Count);
                    if (cornerVary.Length < corners.Count) Array.Resize(ref cornerVary, corners.Count);
                    for (int i = 0; i < corners.Count; ++i)
                    {
                        cornerVary[i] = Vary(map, corners[i].Tile);
                        cornerPx[i] = PixelsOf(map, corners[i].Tile, tilePx, tilePixels, cache);
                    }

                    // Shared world-grid values: compute once per tile, not per pixel.
                    float nw = TileLook.Wobble(x, y), ne = TileLook.Wobble(x + 1, y);
                    float se = TileLook.Wobble(x + 1, y + 1), sw = TileLook.Wobble(x, y + 1);
                    for (int i = 0; i < tilePx; ++i)
                    {
                        float uv = (i + 0.5f) * inv;
                        sampleX[i] = (int)(((long)x * tilePx + i) * 5 / 7 % tilePx);
                        sampleY[i] = (int)(((long)y * tilePx + i) * 5 / 7 % tilePx) * tilePx;
                        smoothX[i] = Smooth(((x % 4) + uv) * 0.25f);
                        smoothY[i] = Smooth(((y % 4) + uv) * 0.25f);
                    }
                    for (int py = 0; py < tilePx; ++py)
                    {
                        float v = (py + 0.5f) * inv;
                        int row = (ty * tilePx + py) * side + tx * tilePx;
                        for (int px = 0; px < tilePx; ++px)
                        {
                            float u = (px + 0.5f) * inv;
                            int pi = py * tilePx + px;
                            float fx = smoothX[px];
                            float fy = smoothY[py];
                            float k = 1f + 0.23f * (Lerp(Lerp(k00, k10, fx), Lerp(k01, k11, fx), fy) - 1f);
                            int secondary = sampleY[py] + sampleX[px];
                            int col = Sample(basePx, pi, secondary, baseVary);
                            float shore = 0f;
                            float ripple = water ? 0.06f * (float)Math.Sin((x + u) * 5.1 + Math.Sin((y + v) * 3.7)) : 0f;
                            for (int i = 0; i < edges.Count; ++i)
                            {
                                float dist, depth;
                                switch (edges[i].Side)
                                {
                                    case 0: dist = v; depth = Lerp(nw, ne, u); break;
                                    case 1: dist = 1f - u; depth = Lerp(ne, se, v); break;
                                    case 2: dist = 1f - v; depth = Lerp(sw, se, u); break;
                                    default: dist = u; depth = Lerp(nw, sw, v); break;
                                }
                                float a = 1f - dist / (blendDepth * depth);
                                if (water)
                                {
                                    shore = Math.Max(shore, Smooth(1f - dist / Math.Max(0.01f, 1.15f * depth)));
                                    a = 1f - dist / Math.Max(0.01f, (1.05f + ripple) * depth);
                                }
                                if (a > 0f) col = Mix(col, Sample(edgePx[i], pi, secondary, edgeVary[i]), Smooth(a));
                            }
                            for (int i = 0; i < corners.Count; ++i)
                            {
                                int c = corners[i].Corner;
                                bool right = c == 1 || c == 2, down = c >= 2;
                                float ddx = right ? 1f - u : u, ddy = down ? 1f - v : v;
                                float dd = blendDepth * TileLook.CornerDepth * (down ? (right ? se : sw) : (right ? ne : nw));
                                if (ddx >= dd || ddy >= dd) continue;
                                col = Mix(col, Sample(cornerPx[i], pi, secondary, cornerVary[i]), Smooth(1f - (float)Math.Sqrt(ddx * ddx + ddy * ddy) / dd));
                            }
                            if (natural)
                            {
                                int ix = u < .5f ? 0 : 1, iy = v < .5f ? 0 : 1;
                                float ru = u + .5f - ix, rv = v + .5f - iy;
                                int ri = iy*3+ix;
                                float coverage = Lerp(Lerp(road[ri],road[ri+1],ru),
                                    Lerp(road[ri+3],road[ri+4],ru),rv);
                                float wx = x+u, wy = y+v;
                                // Warp the coverage field gently, without moving the logical road.
                                float irregular = (GroundNoise(wx*.85f,wy*.85f)-.5f)*.20f
                                    + (GroundNoise(wx*3f,wy*3f)-.5f)*.08f;
                                float a = Smooth((coverage-.18f+irregular * (4f*coverage*(1f-coverage)))/.54f);
                                float shoulder = Smooth((coverage-.035f)/.32f) * (1f-a);
                                float meadowWeight = Lerp(Lerp(meadow[ri],meadow[ri+1],ru),
                                    Lerp(meadow[ri+3],meadow[ri+4],ru),rv);
                                float broad = GroundNoise(wx*.23f,wy*.23f);
                                float patch = GroundNoise(wx*1.7f,wy*1.7f);
                                float grain = GroundNoise(wx*22f,wy*22f);
                                float toneWeight = .50f + .32f*(broad-.5f) + .26f*(patch-.5f) + .10f*(grain-.5f);
                                float huntWeight = Lerp(Lerp(hunt[ri],hunt[ri+1],ru),
                                    Lerp(hunt[ri+3],hunt[ri+4],ru),rv);
                                huntWeight *= .45f + .55f*patch;
                                int grass = NaturalColor(Mix(Sample(grassPx,pi,secondary,true),
                                    Sample(meadowPx,pi,secondary,true), Smooth(Math.Max(meadowWeight, .65f*huntWeight))),toneWeight,grain,false);
                                grass = Shade(grass, .89f + .16f*broad + .09f*patch);
                                grass = Mix(grass, unchecked((int)0xFF8D9D58u), .20f*Smooth((patch-.52f)/.35f));
                                grass = Mix(grass, unchecked((int)0xFF7E8150u), .20f*huntWeight);
                                // Sparse baked ground flecks, anchored to world pixels.
                                float fleck = GroundHash((int)(wx*32f),(int)(wy*32f));
                                if (patch > .60f && fleck > .985f)
                                    grass = Mix(grass, unchecked((int)0xFFC5C68Au), .45f);
                                else if (fleck < .025f)
                                    grass = Shade(grass,.84f);
                                // Fine world-anchored grass blades and grit, independent of tile repetition.
                                float fine = GroundNoise(wx*31f,wy*11f);
                                float blades = Smooth((fine-.58f)/.32f);
                                grass = Mix(grass, unchecked((int)0xFF9AA76Au), .24f*blades);
                                grass = Shade(grass, .91f + .15f*GroundNoise(wx*19f,wy*37f));
                                int dirt = NaturalColor(Sample(dirtPx,pi,secondary,true),toneWeight,grain,true);
                                dirt = Shade(dirt, .94f + .12f*GroundNoise(wx*25f,wy*25f));
                                // Preserve original blend at interfaces with non-natural materials.
                                float keep = 0f;
                                for (int i=0;i<edges.Count;i++)
                                {
                                    if (edgeNatural[i]) continue;
                                    float d = edges[i].Side == 0 ? v : edges[i].Side == 1 ? 1f-u : edges[i].Side == 2 ? 1f-v : u;
                                    keep = Math.Max(keep,Smooth(1f-d/.65f));
                                }
                                float forestWeight = Lerp(Lerp(forest[ri],forest[ri+1],ru),
                                    Lerp(forest[ri+3],forest[ri+4],ru),rv);
                                float forestBlend = Smooth((forestWeight-.12f + irregular * 4f*forestWeight*(1f-forestWeight))/.76f);
                                int forestColor = Shade(Sample(forestPx,pi,secondary,true), .92f + .12f*patch);
                                grass = Mix(grass, forestColor, forestBlend);
                                grass = Mix(grass, dirt, (.26f + .18f*patch)*shoulder);
                                dirt = Shade(dirt, .89f + .15f*patch + .06f*grain);
                                dirt = Mix(dirt, unchecked((int)0xFFB2A184u), .16f*Smooth((grain-.65f)/.30f));
                                col = Mix(Mix(grass,dirt,a),col,keep);
                            }
                            if (coastTile)
                            {
                                int ix = u < .5f ? 0 : 1, iy = v < .5f ? 0 : 1;
                                float cu = u + .5f - ix, cv = v + .5f - iy;
                                int ci = iy*3+ix;
                                float coverage = Lerp(Lerp(coast[ci],coast[ci+1],cu),
                                    Lerp(coast[ci+3],coast[ci+4],cu),cv);
                                float noise = GroundNoise((x+u)*3f,(y+v)*3f);
                                float wet = Smooth((coverage + (noise-.5f)*.12f - .08f)/.60f);
                                if (!water)
                                {
                                    // Damp gravel/sand shoulder, not navigable water.
                                    int damp = Mix(col, unchecked((int)0xFF777B58u), .42f);
                                    col = Mix(col, damp, wet*.75f);
                                }
                                else
                                {
                                    float depth = Smooth((coverage-.42f)/.58f);
                                    int shallow = Mix(coastWater[pi], unchecked((int)0xFF679E89u), .48f);
                                    col = Mix(col, shallow, (1f-depth)*.42f);
                                }
                            }
                            if (water && shore > 0f)
                            {
                                // A restrained shallow-water tint, strongest away from the dry edge.
                                float shallow = 0.85f * shore * (1f - shore);
                                col = Mix(col, unchecked((int)0xFF70B5A5), shallow);
                            }
                            if (bank)
                            {
                                float d = 1f;
                                if (bankN) d = Math.Min(d, v);
                                if (bankS) d = Math.Min(d, 1f-v);
                                if (bankW) d = Math.Min(d, u);
                                if (bankE) d = Math.Min(d, 1f-u);
                                // Soft damp bank, fading completely within the dry tile.
                                float wet = Smooth(1f - d / .24f);
                                col = Mix(col, unchecked((int)0xFF465F48), .18f * wet);
                                k *= 1f - .08f * wet;
                            }
                            if (spring && !water && !bridge)
                            {
                                // Gentle world-edge shading, continuous across chunks.
                                float edge = Math.Min(Math.Min(x+u, map.Width-x-u), Math.Min(y+v, map.Height-y-v));
                                k *= 1f - .12f * Smooth(1f - edge / 3f);
                            }
                            outPx[row + px] = Shade(col, k);
                        }
                    }
                }
            }
            return outPx;
        }

        /// <summary>
        /// 맵 전체를 칸당 한 픽셀로 줄인 그림(너비 Width, 높이 Height, ARGB). 칸의 바탕색(TileDef.Color)에 칸별 밝기를 곱한다.
        /// 미니맵/월드맵 바탕으로 쓴다(번짐과 타일 그림은 넣지 않아 빠르다). 그림이 있는 타일도 TileDef.Color 가 대표색이다.
        /// </summary>
        public static int[] Overview(MapFile map)
        {
            int[] px = new int[map.Width * map.Height];
            Dictionary<ushort, int> colors = new Dictionary<ushort, int>();
            for (int y = 0; y < map.Height; ++y)
                for (int x = 0; x < map.Width; ++x)
                {
                    ushort id = map.Tiles[y * map.Width + x];
                    int c;
                    if (!colors.TryGetValue(id, out c)) { TileDef d = map.FindTileDef(id); c = d != null ? unchecked((int)0xFF000000) | (d.Color & 0xFFFFFF) : unchecked((int)0xFF4C4C4C); colors[id] = c; }
                    px[y * map.Width + x] = Shade(c, TileLook.Noise(x, y));
                }
            return px;
        }

        /// <summary>청크 번호 범위(맵 전체).</summary>
        public static void ChunkCount(MapFile map, int chunkTiles, out int cx, out int cy)
        {
            cx = (map.Width + chunkTiles - 1) / chunkTiles; cy = (map.Height + chunkTiles - 1) / chunkTiles;
        }
    }
}
