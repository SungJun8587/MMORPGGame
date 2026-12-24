using System.Drawing;

namespace GameViewer.App.Render
{
    // Frame-local, immutable sprite borrowed from the current MapScene.
    internal readonly record struct WorldGpuSprite(Bitmap Image, RectangleF Destination);
}
