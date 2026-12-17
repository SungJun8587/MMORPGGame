using System;
namespace Core.Gfx.ChunkTextures;

// Optional capability; rows are tightly packed straight RGBA8.
public interface IChunkTextureRowDevice : IChunkTextureDevice
{
    void UploadRows(uint texture, int width, int height, int y, int rows, ReadOnlyMemory<byte> rgba);
}
