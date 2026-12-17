using System;

namespace Core.Gfx.ChunkTextures
{
    // All calls on the owning render thread, with the owning context current.
    public interface IChunkTextureDevice
    {
        void VerifyAccess();
        uint Create(int width, int height);
        void Upload(uint texture, int width, int height, ReadOnlyMemory<byte> rgba);
        void Delete(uint texture);
    }
}
