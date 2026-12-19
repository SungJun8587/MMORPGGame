using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using Core.Graphics.Chunked;
using Core.Gfx.ChunkTextures;

namespace GameViewer.App.Render
{
    // One region, one render context. Borrow catalog/pool, own streaming session.
    // This bridge is opt-in plumbing: do not replace legacy ground until the full
    // offscreen pass can reject partial coverage and preserve authored layer ordering.
    internal sealed class LandscapeLodFrameBridge : IDisposable
    {
        private readonly LandscapeChunkCatalog catalog;
        private readonly LodStreamingSession streaming;
        private readonly LodSelector selector;

        internal LandscapeLodFrameBridge(LandscapeChunkCatalog catalog,
            ChunkTexturePool pool, long cpuBudgetBytes, int maxConcurrentReads = 2)
        {
            this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            selector = new LodSelector(catalog.Source);
            streaming = new LodStreamingSession(catalog.Source, pool, cpuBudgetBytes,
                maxConcurrentReads);
        }

        internal LodFrameDiagnostics LastFrame => streaming.LastFrame;
        internal LodMemoryDiagnostics GetMemoryDiagnostics() => streaming.GetMemoryDiagnostics();
        internal ChunkStreamingSnapshot GetStreamingDiagnostics(int level)
            => streaming.GetStreamingDiagnostics(level);

        // draw must immediately submit the texture; the ID is borrowed for that callback only.
        // Returns false for unsupported projection or incomplete coverage. A false after drawing
        // means the caller must discard the entire offscreen pass, not overlay legacy ground.
        internal bool TryDraw(ViewState view, ChunkUploadBudget budget,
            Action<uint, RectangleF> draw, int maxPromotions = 2)
        {
            ArgumentNullException.ThrowIfNull(view);
            ArgumentNullException.ThrowIfNull(draw);
            if (view.Is3D || view.Width <= 0 || view.Height <= 0 ||
                !double.IsFinite(view.Scale) || view.Scale <= 0 ||
                !float.IsFinite(view.Ky) || view.Ky <= 0) return SuspendAndReject();

            double ppu = catalog.PixelsPerUnit;
            double left = (view.ToWorldX(0) - catalog.X) * ppu;
            double top = (view.ToWorldY(0) - catalog.Y) * ppu;
            double right = (view.ToWorldX(view.Width) - catalog.X) * ppu;
            double bottom = (view.ToWorldY(view.Height) - catalog.Y) * ppu;
            double ratio = view.Scale * Math.Max(1.0, view.Ky) / ppu;
            if (!double.IsFinite(left) || !double.IsFinite(top) ||
                !double.IsFinite(right) || !double.IsFinite(bottom) ||
                right <= left || bottom <= top ||
                !double.IsFinite(ratio) || ratio <= 0) return SuspendAndReject();

            var (visible, _) = ChunkGrid.SplitChunks(catalog.Source.GetSource(0),
                left, top, right - left, bottom - top, 0);

            var keys = new List<ChunkKey>(visible.Count);
            var bounds = new Dictionary<ChunkKey, RectangleF>(visible.Count);
            foreach (var key in visible)
            {
                if (catalog.IsEmpty(key)) continue;
                var world = catalog.WorldBounds(key);
                float x0 = (float)Math.Round(view.ToScreenX(world.Left));
                float y0 = (float)Math.Round(view.ToScreenY(world.Top));
                float x1 = (float)Math.Round(view.ToScreenX(world.Right));
                float y1 = (float)Math.Round(view.ToScreenY(world.Bottom));
                if (!float.IsFinite(x0) || !float.IsFinite(y0) ||
                    !float.IsFinite(x1) || !float.IsFinite(y1)) return SuspendAndReject();
                if (x1 <= x0 || y1 <= y0 || x1 <= 0 || y1 <= 0 ||
                    x0 >= view.Width || y0 >= view.Height) continue;
                keys.Add(key);
                bounds.Add(key, RectangleF.FromLTRB(x0, y0, x1, y1));
            }

            int desired = selector.Select(ratio);
            streaming.RunFrame(keys, desired, budget,
                (key, texture) => draw(texture, bounds[key.Key]), maxPromotions);
            var frame = streaming.LastFrame;
            return frame.Drawn == frame.Visible;
        }

        // Direct integration point for a current GpuGroundBatch (premultiplied blend).
        internal bool TryDraw(ViewState view, ChunkUploadBudget budget,
            GpuGroundBatch target, int maxPromotions = 2)
        {
            ArgumentNullException.ThrowIfNull(target);
            return TryDraw(view, budget, target.DrawResident, maxPromotions);
        }

        private bool SuspendAndReject()
        {
            streaming.Suspend();
            return false;
        }

        internal void Suspend() => streaming.Suspend();
        internal Task StopAsync() => streaming.StopAsync();

        // Final GPU cleanup is render-thread only; source and pool remain caller-owned.
        public void Dispose() => streaming.Dispose();
    }
}
