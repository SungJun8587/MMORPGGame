namespace Core.Graphics.Chunked;

/// <summary>IEEE CRC-32 of decoded RGBA8 bytes, not cryptographic authentication.</summary>
public static class CimgCrc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (int i = 0; i < table.Length; i++)
        {
            uint c = (uint)i;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            table[i] = c;
        }
        return table;
    }

    public static uint Compute(ReadOnlySpan<byte> bytes, CancellationToken ct = default)
    {
        uint c = uint.MaxValue;
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            c = Table[(int)((c ^ bytes[i]) & 255)] ^ (c >> 8);
        }
        ct.ThrowIfCancellationRequested();
        return ~c;
    }
}
