using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Core.Gfx;

namespace GameViewer.App.Render
{
    // A transactional, image-only IGfx. Unsupported operations reject the entire
    // offscreen pass; callers MUST inspect Accepted and redraw on CPU on failure.
    internal sealed class GpuGroundGfxAdapter : IGfx, IGpuGroundGfx, IDisposable
    {
        private readonly IGpuGroundGfx target;
        private readonly Matrix transform = new Matrix();
        private bool disposed;
        // UC08CD: caller-owned bridges, in authored layer order. Only attach to
        // a disposable offscreen pass whose result is checked via Accepted.
        internal Func<int, ViewState, Action<uint, RectangleF>, bool> UnifiedLayerDraw { get; set; }
        internal bool HasUnifiedLayers => UnifiedLayerDraw != null;
        internal void DrawUnifiedLayer(int index, ViewState view)
        {
            if (!Accepted && Rejection != "unified layer incomplete") return;
            var e = transform.Elements;
            if (!(target is IGpuGroundResidentGfx batch) || e[0] != 1 || e[1] != 0 ||
                e[2] != 0 || e[3] != 1 || CompositingMode != CompositingMode.SourceOver)
            { Reject("unsupported unified layer state"); return; }
            if (!UnifiedLayerDraw(index, view, (texture, dest) =>
            {
                dest.Offset(e[4], e[5]);
                batch.DrawResident(texture, dest);
            })) Reject("unified layer incomplete");
        }
        // RQ09C: defer LOD state changes until the entire GPU pass is accepted.
        private readonly System.Collections.Generic.List<Action> lodChanges =
            new System.Collections.Generic.List<Action>();
        internal void StageLodChange(Action change) => lodChanges.Add(change);
        internal bool PrepareOptional(Bitmap image, bool request = true, bool directional = false) =>
            target is IGpuGroundPrewarm prewarm && prewarm.PrepareOptional(image, request, directional);
        internal void ProtectFallback(Bitmap image)
        {
            if (target is IGpuGroundPrewarm prewarm) prewarm.ProtectFallback(image);
        }
        internal void StageSuperseded(Bitmap image)
        {
            if (target is IGpuGroundPrewarm prewarm)
                StageLodChange(() => prewarm.MarkSuperseded(image));
        }
        internal void CommitLodChanges()
        {
            if (!Accepted) return;
            foreach (var change in lodChanges) change();
            lodChanges.Clear();
        }
        internal bool Accepted { get; private set; } = true;
        internal string Rejection { get; private set; }
        internal GpuGroundGfxAdapter(IGpuGroundGfx target, float dx, float dy)
        {
            this.target = target ?? throw new ArgumentNullException(nameof(target));
            transform.Translate(dx, dy);
        }
        private void Reject(string reason) { Accepted = false; Rejection ??= reason; }
        public SmoothingMode SmoothingMode { get; set; }
        public InterpolationMode InterpolationMode { get; set; }
        public CompositingMode CompositingMode { get; set; } = CompositingMode.SourceOver;
        public PixelOffsetMode PixelOffsetMode { get; set; }
        public TextRenderingHint TextRenderingHint { get; set; }
        public float[] GetTransformElements() => transform.Elements;
        private sealed class Saved
        {
            internal GpuGroundGfxAdapter Owner;
            internal float[] Elements;
            internal SmoothingMode Smooth;
            internal InterpolationMode Interpolation;
            internal CompositingMode Composite;
            internal PixelOffsetMode Pixel;
            internal TextRenderingHint Text;
        }
        public GfxState Save() => new GfxState(new Saved { Owner=this, Elements=transform.Elements,
            Smooth=SmoothingMode, Interpolation=InterpolationMode, Composite=CompositingMode,
            Pixel=PixelOffsetMode, Text=TextRenderingHint });
        public void Restore(GfxState state)
        {
            if (!(state?.Token is Saved s) || s.Owner != this) { Reject("foreign state"); return; }
            var e=s.Elements;
            using (var m=new Matrix(e[0],e[1],e[2],e[3],e[4],e[5]))
            { transform.Reset(); transform.Multiply(m); }
            SmoothingMode=s.Smooth; InterpolationMode=s.Interpolation;
            CompositingMode=s.Composite; PixelOffsetMode=s.Pixel; TextRenderingHint=s.Text;
        }
        public void ResetTransform() => transform.Reset();
        public void TranslateTransform(float dx,float dy) => transform.Translate(dx,dy);
        public void RotateTransform(float degrees) => transform.Rotate(degrees);
        public void ScaleTransform(float sx,float sy) => transform.Scale(sx,sy);
        public void SetClip(RectangleF rect, CombineMode mode) => Reject("rectangle clip");
        public void SetClip(GraphicsPath path, CombineMode mode) => Reject("path clip");
        public bool TryDrawGround(Bitmap source, RectangleF destination) =>
            TryDrawGround(source, destination, null, out _);

        internal bool TryDrawGround(Bitmap source, RectangleF destination, Bitmap backup, out bool usedBackup)
        {
            usedBackup = false;
            if (disposed) throw new ObjectDisposedException(nameof(GpuGroundGfxAdapter));
            if (source == null) { Reject("missing bitmap"); return false; }
            var e=transform.Elements;
            if (e[0]!=1 || e[1]!=0 || e[2]!=0 || e[3]!=1)
            { Reject("non-translation transform"); return false; }
            destination.Offset(e[4],e[5]);
            // SourceCopy is required for base chunks; the offscreen pass owns blend state.
            bool copy=CompositingMode==CompositingMode.SourceCopy;
            if (copy) Gl.Disable(Gl.BLEND);
            bool ok;
            try {
                var mode = InterpolationMode;
                if (mode == InterpolationMode.HighQualityBilinear &&
                    (destination.Width > source.Width || destination.Height > source.Height) && !copy)
                    mode = InterpolationMode.HighQualityBicubic;
                ok = target is IGpuGroundHybridGfx hybrid
                    ? hybrid.TryDrawHybrid(source,destination,mode,PixelOffsetMode,copy,backup,out usedBackup)
                    : target.TryDrawGround(source,destination);
            }
            finally { if(copy) Gl.Enable(Gl.BLEND); }
            if (!ok) Reject("texture deferred");
            return ok;
        }
        public void DrawImage(Image image, RectangleF dest, RectangleF src, GraphicsUnit unit, ImageAttributes attributes)
        {
            if (!(image is Bitmap b) || unit!=GraphicsUnit.Pixel || attributes!=null ||
                src.X!=0 || src.Y!=0 || src.Width!=b.Width || src.Height!=b.Height)
            { Reject("image crop or attributes"); return; }
            TryDrawGround(b,dest);
        }
        // Only MapScene's known TileFlipXY full-image base draw uses this entry.
        // GPU clamp sampling is approximate at edges; validate visually before enabling.
        internal void DrawBaseChunk(Bitmap image, RectangleF dest) => TryDrawGround(image,dest);
        public void Dispose() { if (!disposed) { lodChanges.Clear(); transform.Dispose(); disposed=true; } }
        public void Clear(Color color) => Reject("Clear");
        public void DrawLine(Pen pen, float x1, float y1, float x2, float y2) => Reject("DrawLine");
        public void DrawLines(Pen pen, PointF[] points) => Reject("DrawLines");
        public void DrawRectangle(Pen pen, float x, float y, float w, float h) => Reject("DrawRectangle");
        public void FillRectangle(Brush brush, float x, float y, float w, float h) => Reject("FillRectangle");
        public void DrawEllipse(Pen pen, float x, float y, float w, float h) => Reject("DrawEllipse");
        public void FillEllipse(Brush brush, float x, float y, float w, float h) => Reject("FillEllipse");
        public void DrawArc(Pen pen, float x, float y, float w, float h, float startAngle, float sweepAngle) => Reject("DrawArc");
        public void FillPie(Brush brush, float x, float y, float w, float h, float startAngle, float sweepAngle) => Reject("FillPie");
        public void DrawPolygon(Pen pen, PointF[] points) => Reject("DrawPolygon");
        public void FillPolygon(Brush brush, PointF[] points) => Reject("FillPolygon");
        public void DrawPath(Pen pen, GraphicsPath path) => Reject("DrawPath");
        public void FillPath(Brush brush, GraphicsPath path) => Reject("FillPath");
        public void DrawCurve(Pen pen, PointF[] points, float tension) => Reject("DrawCurve");
        public void DrawBezier(Pen pen, float x1, float y1, float x2, float y2, float x3, float y3, float x4, float y4) => Reject("DrawBezier");
        public void DrawString(string text, Font font, Brush brush, RectangleF layout, StringFormat format) => Reject("DrawString");
        public void DrawString(string text, Font font, Brush brush, float x, float y, StringFormat format) => Reject("DrawString");
        public void DrawImage(Image image, PointF[] destParallelogram) => Reject("DrawImage");
        public SizeF MeasureString(string text, Font font) { Reject("MeasureString"); return SizeF.Empty; }
    }
}
