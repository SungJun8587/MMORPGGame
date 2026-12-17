using System;
using System.Drawing;
using System.Drawing.Imaging;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private bool _statusVisible = true;
    private const int StatusHeight = 72;
    private bool StatusActive => _statusVisible && _cam.Height >= 220 && _cam.Width >= 320;
    private int ContentBottom => _cam.Height - (StatusActive ? StatusHeight : 0);
    private bool OverStatus() => StatusActive && MouseState.Position.Y >= ContentBottom;
    private int _statusTexture, _statusWidth;
    private double _statusNext;
    private string? _statusKey;

    private void DrawStatus(Batch b)
    {
        if (!StatusActive) return;
        int width = _cam.Width;
        if (_statusTexture == 0 || width != _statusWidth || _clock >= _statusNext)
        {
            _statusNext = _clock + .2;
            bool locked = _tool switch { Tool.Tile => _lockTile, Tool.Block => _lockBlock,
                Tool.Object or Tool.Select or Tool.Forest => _lockObject, Tool.Spawn => _lockSpawn, _ => false };
            var (x,y) = MouseCell();
            string cell = !OverPanel() && _map.InBounds(x,y) ? $"셀 {x}, {y} | 청크 {x/ChunkRenderer.Size}, {y/ChunkRenderer.Size}" : "셀 —";
            string state = Editing ? "편집 중" : _dirtyFile ? "저장 필요" : "저장 완료";
            string target = _tool == Tool.Tile ? CurrentTile()?.Name ?? "-" : _tool.ToString();
            string first = $"{state} | Zone {_map.ZoneId} | {_map.Width}×{_map.Height} | {cell} | Zoom {_cam.Zoom:P0} | {target} | {(locked ? "잠김" : "편집 가능")}";
            string second = $"FPS {fps:F0} | CPU {renderMs:F1} ms | Undo {_history.UndoCount} / Redo {_history.RedoCount} | 오브젝트 {_map.Objects.Count} / 스폰 {_map.Spawns.Count} | 청크 {_chunks?.VisibleChunks ?? 0}/{_chunks?.CachedChunks ?? 0} | GPU 캐시 {((_chunks?.CachedBytes ?? 0)+(_landscape?.CachedBytes ?? 0))/1048576.0:F1} MiB";
            string third = ToolbarHover() ?? LeftPaletteHover() ?? (_clock < _msgUntil ? _msg : "Ctrl+S 저장 | Ctrl+Z 취소 | Ctrl+Y 다시 실행 | F1 도움말");
            string key = $"{width}|{first}|{second}|{third}";
            if (_statusKey != key || _statusTexture == 0)
            {
                b.Flush();
                using var bmp = new Bitmap(width, StatusHeight, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                using (var font = new Font("Malgun Gothic", 9))
                using (var normal = new SolidBrush(Color.FromArgb(225,231,239)))
                using (var accent = new SolidBrush(locked || _dirtyFile || Editing ? Color.FromArgb(255,211,105) : Color.FromArgb(145,230,180)))
                using (var muted = new SolidBrush(Color.FromArgb(167,184,205)))
                using (var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                {
                    g.Clear(Color.FromArgb(27,32,40));
                    g.DrawString(first,font,accent,new RectangleF(8,3,width-16,21),fmt);
                    g.DrawString(second,font,normal,new RectangleF(8,26,width-16,21),fmt);
                    g.DrawString(third,font,muted,new RectangleF(8,49,width-16,21),fmt);
                }
                if (_statusTexture == 0) _statusTexture = GL.GenTexture();
                GL.BindTexture(TextureTarget.Texture2D,_statusTexture);
                var bits = bmp.LockBits(new Rectangle(0,0,width,StatusHeight),ImageLockMode.ReadOnly,System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try { GL.TexImage2D(TextureTarget.Texture2D,0,PixelInternalFormat.Rgba,width,StatusHeight,0,OpenTK.Graphics.OpenGL4.PixelFormat.Bgra,PixelType.UnsignedByte,bits.Scan0); }
                finally { bmp.UnlockBits(bits); }
                GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMinFilter,(int)TextureMinFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMagFilter,(int)TextureMagFilter.Linear);
                _statusKey = key; _statusWidth = width;
            }
        }
        b.Texture(_statusTexture); b.Sprite(0,ContentBottom,width,StatusHeight,0,0,1,1,Color4.White); b.Texture(0);
    }
    private void DisposeStatus()
    {
        if (_statusTexture != 0) { GL.DeleteTexture(_statusTexture); _statusTexture = 0; }
        _statusKey = null;
    }
}
