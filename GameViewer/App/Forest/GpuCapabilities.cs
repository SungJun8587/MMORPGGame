using System;
using Core.Gfx;

namespace GameViewer.App.Forest
{
    internal sealed class GpuCapabilities
    {
        internal readonly int MaxTexture;
        internal readonly bool Framebuffer, Fence, UnpackPbo;
        internal readonly long Generation;

        private GpuCapabilities(int max, bool framebuffer, bool fence, bool pbo, long generation)
        {
            MaxTexture = max; Framebuffer = framebuffer; Fence = fence; UnpackPbo = pbo; Generation = generation;
        }

        internal static GpuCapabilities Inspect(GlContext ctx)
        {
            if (!ctx.IsCurrent) throw new InvalidOperationException("GPU capability query requires its owner context");
            Gl.GetIntegerv(0x0D33u, out int max);
            bool good = Gl.GetError() == 0 && max > 0;
            bool fbo = good && ctx.SupportsProcedure("glGenFramebuffers") &&
                ctx.SupportsProcedure("glBindFramebuffer") && ctx.SupportsProcedure("glFramebufferTexture2D") &&
                ctx.SupportsProcedure("glCheckFramebufferStatus");
            bool sync = good && ctx.SupportsProcedure("glFenceSync") &&
                ctx.SupportsProcedure("glWaitSync") && ctx.SupportsProcedure("glDeleteSync");
            bool pbo = sync && ctx.SupportsProcedure("glClientWaitSync") &&
                ctx.SupportsProcedure("glGenBuffers") && ctx.SupportsProcedure("glBindBuffer") &&
                ctx.SupportsProcedure("glBufferData") && ctx.SupportsProcedure("glBufferSubData");
            return new GpuCapabilities(good ? max : 0, fbo, sync, pbo, ctx.ContextGeneration);
        }

        internal bool Fits(int width, int height) =>
            width > 0 && height > 0 && width <= MaxTexture && height <= MaxTexture &&
            (long)width * height <= 4194304;

        public override string ToString() =>
            $"maxTexture={MaxTexture} fbo={Framebuffer} fence={Fence} unpackPbo={UnpackPbo} generation={Generation}";
    }
}
