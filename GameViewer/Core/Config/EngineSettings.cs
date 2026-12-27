namespace GameViewer.Core.Config
{
    public sealed class EngineSettings
    {
        public WindowLayoutSettings WindowLayout { get; set; } = new WindowLayoutSettings();
        public HudLayoutSettings HudLayout { get; set; } = new HudLayoutSettings();
        public int Version { get; set; } = 1;
        public GraphicsSettings Graphics { get; set; } = new GraphicsSettings();
        public CameraSettings Camera { get; set; } = new CameraSettings();
        public DisplaySettings Display { get; set; } = new DisplaySettings();
        public PostProcessingSettings PostProcessing { get; set; } = new PostProcessingSettings();
        public DiagnosticsSettings Diagnostics { get; set; } = new DiagnosticsSettings();
    }
    public sealed class HudLayoutSettings
    {
        public int MiniMapScale { get; set; } = 100;
        public int CombatScale { get; set; } = 100;
        public int TopScale { get; set; } = 100;
        public int TargetScale { get; set; } = 100;
        public int InfoScale { get; set; } = 100;
        public int LogScale { get; set; } = 100;
        public int TrackerScale { get; set; } = 100;
        public int MenuScale { get; set; } = 100;
        public int LockedMask { get; set; }
        public bool SnapHud { get; set; }
        public bool TrackerManual { get; set; } = false;
        public int TrackerX { get; set; } = 0;
        public int TrackerY { get; set; } = 20;
        public int MenuX { get; set; } = 100;
        public int MenuY { get; set; } = 0;
        public bool TargetManual { get; set; } = false;
        public int TargetX { get; set; } = 0;
        public int TargetY { get; set; } = 20;
        public int LogX { get; set; } = 0;
        public int LogY { get; set; } = 100;
        public int MiniMapX { get; set; } = 100;
        public int MiniMapY { get; set; } = 100;
        public int TopX { get; set; } = 0;
        public int TopY { get; set; } = 0;
        public int InfoX { get; set; } = 0;
        public int InfoY { get; set; } = 0;
        public int CombatX { get; set; } = 50;
        public int CombatY { get; set; } = 100;
    }
    public sealed class WindowLayoutSettings
    {
        public System.Collections.Generic.Dictionary<string, WindowLayoutEntry> Windows { get; set; } = new();
    }
    public sealed class WindowLayoutEntry
    {
        public int? Order { get; set; }
        public bool Pinned { get; set; }
        public bool Locked { get; set; }
        public float? X { get; set; }
        public float? Y { get; set; }
    }
    public sealed class GraphicsSettings
    {
        public const string DefaultRenderer = "gdi";
        public const double DefaultEntityScale = 1.45;
        public string Renderer { get; set; } = DefaultRenderer;
        public double EntityScale { get; set; } = DefaultEntityScale;
        // In-world visual size only; independent of global sprite scale and camera zoom.
        public const float DefaultActorScaleMultiplier = 1.15f;
        public float HeroScaleMultiplier { get; set; } = DefaultActorScaleMultiplier;
        public float PetScaleMultiplier { get; set; } = DefaultActorScaleMultiplier;
        public static float ActorScale(float value) => CameraSettings.VisualMultiplier(value, DefaultActorScaleMultiplier);
        public bool EnableGpuGroundProbe { get; set; } = false;
        public bool EnableGpuGroundRendering { get; set; } = false;
        // Experimental ordered GDI/GL split; enable after on-device comparison.
        public bool EnableGpuAutoActivation { get; set; } = true;
        public bool EnableGpuWorldObjectRuns { get; set; } = false;
        // Device validation required: bounded transactional prefixes per frame,
        // exact pixel untinted actors only; requires shared WGL contexts.
        public bool EnableGpuDirectActorComposition { get; set; } = false;
        public bool EnableGpuMiniMapLayer { get; set; } = false;
        public bool EnableGpuHudStaticLayer { get; set; } = false;
        public int GpuGroundCacheBudgetMiB { get; set; } = 256;
        public int GpuGroundUploadBudgetMiB { get; set; } = 8;
        public int GpuGroundMaxUploadsPerFrame { get; set; } = 2;
        // Loader-only soft time allowance; live upload count/byte caps are unchanged.
        public double GpuGroundWarmupUploadBudgetMs { get; set; } = 6.0;
        public int GpuGroundWarmupMaxUploadsPerFrame { get; set; } = 4;
        public int GpuGroundWarmupUploadBudgetMiB { get; set; } = 16;
        // Maximum extra loader wait AFTER CPU ground/models are ready. Zero disables.
        public int GpuGroundRevealWaitMs { get; set; } = 3500;
        // CPU rasterizes only cold visible chunks; the original full GDI
        // transaction remains the fallback for unsupported/over-budget work.
        public bool EnableGpuGroundChunkRecovery { get; set; } = true;
        // Two rotating full-resolution overlay textures; no changes to filtering or VSync.
        public bool EnableOverlayTextureRing { get; set; } = true;
        // RP48 opt-in: fenced PBO uploads, CPU fallback on busy/unsupported.
        public bool EnableOverlayPboUpload { get; set; } = false;
        public bool EnableAsyncMonsterReadback { get; set; } = false;
        public bool EnableSharedRenderContexts { get; set; } = false;
        public int TargetFrameRate { get; set; } = 60;
        public bool Enable3D { get; set; } = true;
        public bool EnableForestBackdrop { get; set; } = true;
        public bool Enable3DZone { get; set; } = false;
        public bool EnableSceneFramebuffer { get; set; } = false;
        public bool EnableGpuWater { get; set; } = false;
        public bool EnablePostProcessing { get; set; } = false;
        public bool Enable3DMonster { get; set; } = true;
        public bool EnableIdleMonsterAnimationLod { get; set; } = false;
        public int MonsterReadbackBudgetMiB { get; set; } = 0;
        public bool EnablePbr { get; set; } = false;
        public bool EnableGlUi { get; set; } = true;
        public bool EnableDirectAtlas { get; set; } = false;
        public bool EnableTextCache { get; set; } = true;
        public bool EnablePanda { get; set; } = true;
        // HQ features are opt-in where they add rendering or startup cost.
        public bool EnableHqTerrain { get; set; } = false;
        public bool EnableHqAsync { get; set; } = true;
        public bool EnableLandscapeEdgeBlend { get; set; } = false;
        public float LandscapeEdgeBlendWorld { get; set; } = 1.5f;
        public int LandscapeCacheMiB { get; set; } = 256;
        public int LandscapeDecodeConcurrency { get; set; } = 3;
        public int LandscapePrefetchMargin { get; set; } = 48;
        public bool LandscapePreviewFallback { get; set; } = true;
        public int LandscapePreviewCacheMiB { get; set; } = 32;
        public int ModelGpuCacheMiB { get; set; } = 256;
        public int ModelGpuKeepSeconds { get; set; } = 60;
        public int WorldFrameHoldMs { get; set; } = 100;
        public bool WaitForInitialGround { get; set; } = true;
        public bool EnableHqGpuCache { get; set; } = true;
        public bool EnableHqLod { get; set; } = true;
        public bool EnableHqOcclusion { get; set; } = false;
        public bool EnableHqDiskCache { get; set; } = false;
        public bool EnableHqLight { get; set; } = false;
        public bool EnableHqShadows { get; set; } = false;
        public int HqAnisotropy { get; set; } = 8;
    }
    public sealed class DisplaySettings
    {
        public const int DefaultWindowWidth = 1490;
        public const int DefaultWindowHeight = 814;
        public int WindowWidth { get; set; } = DefaultWindowWidth;
        public int WindowHeight { get; set; } = DefaultWindowHeight;
    }
    public sealed class CameraSettings
    {
        public const double DefaultPixelsPerUnit = 24;
        public double PixelsPerUnit { get; set; } = DefaultPixelsPerUnit;
        // Retained for compatibility with old engine JSON; not used as the startup scale.
        public double WorldDefaultScale { get; set; } = 14.4;
        // Multipliers relative to SV44 world presentation; previews are unaffected.
        public float Zone1StartZoomMultiplier { get; set; } = 1.00f; // Legacy setting; not used for initial camera.
        public double Zone1InitialScale { get; set; } = 7.8;
        public float Zone1HeroMultiplier { get; set; } = 1.368421f;
        public float Zone1PetMultiplier { get; set; } = 1.424242f;
        public float Zone1NpcMultiplier { get; set; } = 1.321429f;
        public float Zone1PlateMultiplier { get; set; } = .90f;
        public static float VisualMultiplier(float value, float fallback) => float.IsFinite(value) ? System.Math.Clamp(value, .5f, 2f) : fallback;
        public double WorldMinScale { get; set; } = 4.5;
        public bool AllowWideTerrainView { get; set; } = true;
        public double WorldMaxScale { get; set; } = 30;
        public float? Pitch { get; set; }
        public float? Fov { get; set; }
    }
    public sealed class PostProcessingSettings
    {
        public float MediumBloomStrength { get; set; } = .12f;
        public float HighBloomStrength { get; set; } = .22f;
    }
    public sealed class DiagnosticsSettings
    {
        public bool EnablePerformanceLog { get; set; }
        // GPU pixel probes force synchronous readback; opt in separately.
        public bool EnableInitialImageProbe { get; set; } = false;
    }
}
