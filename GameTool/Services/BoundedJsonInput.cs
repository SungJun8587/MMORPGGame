using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Game.Tool;

/// <summary>Bounds the actual bytes read, not just initial file length; accepts an optional UTF-8 BOM.</summary>
internal static class BoundedJsonInput
{
    internal static byte[] Read(Stream stream, int maxBytes, CancellationToken token)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, (long)maxBytes - data.Length + 1));
            if (count == 0) return data.ToArray();
            if (data.Length + count > maxBytes) throw new IOException("파일 읽기 크기 제한 초과");
            data.Write(buffer, 0, count);
        }
    }

    internal static JsonDocument Parse(byte[] bytes, JsonDocumentOptions options)
    {
        int offset = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
        return JsonDocument.Parse(bytes.AsMemory(offset), options);
    }
}
