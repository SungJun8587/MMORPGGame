using System;
using System.Drawing;
using Core.Gfx.ChunkTextures;

namespace GameViewer.App.Render
{
    // Opt-in owner for a single landscape. Create and dispose with original GL context current.
    // The caller must discard rejected FBOs. Do not attach to the legacy CPU pass.
    internal sealed class UnifiedLandscapePass : IDisposable
    {
        private readonly LandscapeChunkCatalog[] catalogs;
        private readonly LandscapeLodFrameBridge[] bridges;
        private readonly GlChunkTextureDevice device;
        private readonly ChunkTexturePool pool;
        private bool disposed;

        internal UnifiedLandscapePass(LandscapeGround landscape, long cpuBytes, long gpuBytes)
        {
            ArgumentNullException.ThrowIfNull(landscape);
            if (cpuBytes <= 0 || gpuBytes <= 0) throw new ArgumentOutOfRangeException();
            catalogs = landscape.OpenUnifiedCatalogs();
            bridges = new LandscapeLodFrameBridge[catalogs.Length];
            try
            {
                device = new GlChunkTextureDevice();
                pool = new ChunkTexturePool(device, 8, gpuBytes);
                for (int i = 0; i < bridges.Length; i++)
                    bridges[i] = new LandscapeLodFrameBridge(catalogs[i], pool,
                        cpuBytes / bridges.Length + (i == 0 ? cpuBytes % bridges.Length : 0), 1);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // Fixed per-layer shares ensure aggregate byte/attempt/check limits.
        // Rotate the remainder so small count budgets do not starve later layers.
        private int rotation;
        internal void Attach(GpuGroundGfxAdapter adapter, ChunkUploadBudget budget)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentNullException.ThrowIfNull(adapter);
            if (budget.MaxBytes < 0 || budget.MaxUploads < 0 || budget.MaxChecks < 0 ||
                !double.IsFinite(budget.MaxMilliseconds) || budget.MaxMilliseconds < 0)
                throw new ArgumentOutOfRangeException(nameof(budget));
            int n = bridges.Length;
            if (n == 0) return;
            int start = rotation;
            rotation = (rotation + 1) % n;
            var visited = new bool[n];
            adapter.UnifiedLayerDraw = (index, view, draw) =>
            {
                if (disposed || (uint)index >= (uint)n || visited[index]) return false;
                visited[index] = true;
                int rank = (index - start + n) % n;
                var share = new ChunkUploadBudget(
                    budget.MaxBytes / n + (rank < budget.MaxBytes % n ? 1 : 0),
                    budget.MaxUploads / n + (rank < budget.MaxUploads % n ? 1 : 0),
                    budget.MaxMilliseconds / n,
                    budget.MaxChecks / n + (rank < budget.MaxChecks % n ? 1 : 0));
                return bridges[index].TryDraw(view, share, draw);
            };
        }

        public void Dispose()
        {
            if (disposed) return;
            // Stop workers before closing sources. Synchronous teardown, not for frame loop.
            foreach (var bridge in bridges) bridge?.Dispose();
            pool?.Dispose();
            device?.Dispose();
            foreach (var catalog in catalogs) catalog.Dispose();
            disposed = true;
        }
    }
}
