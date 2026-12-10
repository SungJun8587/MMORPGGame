using System;
using Game.Terrain;

namespace Game.ZoneCore;

/// <summary>Validated diagnostic height data. Does not authorize movement.</summary>
public sealed class ValleyPreviewHeight
{
    private readonly WalkHeightProfile _profile;
    public uint ZoneId { get; }
    public bool Enabled => _profile.Enabled;
    private ValleyPreviewHeight(uint zoneId, WalkHeightProfile profile)
    { ZoneId=zoneId; _profile=profile; }
    public static bool TryLoad(string path,uint zoneId,out ValleyPreviewHeight? result,out string error)
    {
        result=null; error=string.Empty;
        try
        {
            using var doc=WalkHeightProfile.Read(path);
            result=new ValleyPreviewHeight(zoneId,WalkHeightProfile.Parse(doc.RootElement,zoneId));
            return true;
        }
        catch(Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException ||
            ex is System.Text.Json.JsonException || ex is InvalidOperationException ||
            ex is FormatException || ex is System.Collections.Generic.KeyNotFoundException || ex is ArgumentException)
        { error=ex.Message; return false; }
    }
    // Preview policy: max rise/run 2.5; sample at <= 0.25 world units.
    public bool IsSegmentAllowed(float x0, float y0, float x1, float y1)
    {
        if (!float.IsFinite(x0) || !float.IsFinite(y0) ||
            !float.IsFinite(x1) || !float.IsFinite(y1)) return false;
        if (!Enabled) return true;
        double dx = (double)x1 - x0, dy = (double)y1 - y0;
        double length = Math.Sqrt(dx * dx + dy * dy);
        if (length == 0) return true;
        if (length > 2048) return false; // Bound work for enabled preview zones.
        if (_profile.CrossesRaisedShore(x0, y0, x1, y1)) return false;
        if (!_profile.MayIntersect(x0, y0, x1, y1)) return true;
        int steps = Math.Max(1, (int)Math.Ceiling(length / 0.25));
        double limit = 2.5 * length / steps + 0.0001;
        float previous = Sample(x0, y0);
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            float next = Sample((float)(x0 + dx * t), (float)(y0 + dy * t));
            if (Math.Abs(next - previous) > limit) return false;
            previous = next;
        }
        return true;
    }
    public float Sample(float x,float y) => _profile.Sample(x,y);
}
