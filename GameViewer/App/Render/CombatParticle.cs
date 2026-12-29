using System.Drawing;

namespace GameViewer.App.Render
{
    internal enum CombatParticleShape : byte { Disc, Glow }
    internal readonly record struct CombatParticle(RectangleF Bounds, Color Color, CombatParticleShape Shape = CombatParticleShape.Disc);
}
