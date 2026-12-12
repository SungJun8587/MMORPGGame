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
            if (EngineConfig.Current.Graphics.EnableSharedRenderContexts && source != null && source.IsCreated)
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
                log?.Invoke("WGL shared context created; Bitmap composition remains active.");
                return true;
            }
            target.Create();
            return false;
        }
    }
}
