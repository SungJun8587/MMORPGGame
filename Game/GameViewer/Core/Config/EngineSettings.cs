namespace GameViewer.Core.Config
{
    public sealed class EngineSettings
    {
        public WindowLayoutSettings WindowLayout { get; set; } = new WindowLayoutSettings();
        public HudLayoutSettings HudLayout { get; set; } = new HudLayoutSettings();
        public int Version { get; set; } = 1;
        public GraphicsSettings Graphics { get; set; } = new GraphicsSettings();
        public CameraSettings Camera { get; set; } = new CameraSettings();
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
        public bool Enable3D { get; set; } = true;
        public bool EnableForestBackdrop { get; set; } = true;
        public bool Enable3DZone { get; set; } = false;
        public bool EnableSceneFramebuffer { get; set; } = false;
        public bool EnableGpuWater { get; set; } = false;
        public bool EnablePostProcessing { get; set; } = false;
        public bool Enable3DMonster { get; set; } = true;
        public bool EnablePbr { get; set; } = false;
        public bool EnableGlUi { get; set; } = true;
        public bool EnableDirectAtlas { get; set; } = false;
        public bool EnableTextCache { get; set; } = true;
        public bool EnablePanda { get; set; } = true;
        // HQ features are opt-in where they add rendering or startup cost.
        public bool EnableHqTerrain { get; set; } = false;
        public bool EnableHqAsync { get; set; } = true;
        public bool EnableHqGpuCache { get; set; } = true;
        public bool EnableHqLod { get; set; } = true;
        public bool EnableHqOcclusion { get; set; } = false;
        public bool EnableHqDiskCache { get; set; } = false;
        public bool EnableHqLight { get; set; } = false;
        public bool EnableHqShadows { get; set; } = false;
        public int HqAnisotropy { get; set; } = 8;
    }
    public sealed class CameraSettings
    {
        public double WorldDefaultScale { get; set; } = 14.4;
        public double WorldMinScale { get; set; } = 5;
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
    }
}
