using System;
using System.Collections.Generic;
using System.IO;

namespace Core.Graphics.Chunked;

/// <summary>Owns one CIMG reader per aligned LOD, ordered finest to coarsest.
/// Dispose only after all loaders borrowing Source have stopped.</summary>
public sealed class CimgLodSet : IDisposable
{
    private readonly ChunkedImageFile[] _files;
    private bool _disposed;
    public LodChunkSource Source { get; }

    public CimgLodSet(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count < 1 || paths.Count > 16)
            throw new ArgumentOutOfRangeException(nameof(paths));
        var opened = new List<ChunkedImageFile>(paths.Count);
        try
        {
            var names = new HashSet<string>(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (string path in paths)
            {
                string full = Path.GetFullPath(path);
                if (!names.Add(full))
                    throw new ArgumentException("Duplicate LOD file.", nameof(paths));
                opened.Add(new ChunkedImageFile(full));
            }
            _files = opened.ToArray();
            Source = new LodChunkSource(_files);
        }
        catch
        {
            foreach (var file in opened) file.Dispose();
            throw;
        }
    }

    public CimgFileInfo GetInfo(int level)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)level >= (uint)_files.Length)
            throw new ArgumentOutOfRangeException(nameof(level));
        return _files[level].Info;
    }

    public void Dispose()
    {
        if (_disposed) return;
        foreach (var file in _files) file.Dispose();
        _disposed = true;
    }
}
