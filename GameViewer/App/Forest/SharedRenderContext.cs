using System;
using Core.Gfx;
using GameViewer.Core.Config;

namespace GameViewer.App.Forest
{
    // UI-thread only. Sharing is experimental; no texture ownership is transferred.
    internal static class SharedRenderContext
    {
        internal static bool Create(GlContext target, GlContext source, Action<string> log)
        {
            var graphics = EngineConfig.Current.Graphics;
            bool requested = EngineConfig.GpuFeatureRequested(nameof(GraphicsSettings.EnableSharedRenderContexts), graphics.EnableSharedRenderContexts);
            bool direct = EngineConfig.GpuFeatureRequested(nameof(GraphicsSettings.EnableGpuDirectActorComposition), graphics.EnableGpuDirectActorComposition);
            // Explicit share=true still works independently; automatic sharing is
            // only useful for a requested direct actor path and live GPU ground.
            if (requested && (graphics.EnableSharedRenderContexts || (direct && graphics.EnableGpuGroundRendering)) &&
                source != null && source.IsCreated)
            {
                try { target.Create(source); }
                catch (Exception ex)
                {
                    // Create cleans up on failure. Do not reuse a partially live context.
                    if (target.IsCreated) throw;
                    log?.Invoke("WGL sharing unavailable; using independent context: " + ex.Message);
                    target.Create();
                    return false;
                }
                if (!target.SharesObjectsWith(source))
                {
                    // Do not advertise sharing simply because context creation succeeded.
                    target.Dispose();
                    target.Create();
                    log?.Invoke("WGL share identity rejected; independent context active.");
                    return false;
                }
                log?.Invoke("WGL shared context created; verified share identity.");
                return true;
            }
            target.Create();
            return false;
        }
    }
}
