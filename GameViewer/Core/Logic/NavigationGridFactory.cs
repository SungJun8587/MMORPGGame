using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using GameViewer.Core.Data;

namespace GameViewer.Core.Logic;

public static class NavigationGridFactory
{
    private readonly record struct Shape(bool Circle, float X, float Y, float W, float H, float R);
    private sealed class Snapshot
    {
        public float MinX, MinY, MaxX, MaxY;
        public Shape[] Rows;
        public bool Same(Snapshot other) => MinX == other.MinX && MinY == other.MinY &&
            MaxX == other.MaxX && MaxY == other.MaxY && Rows.AsSpan().SequenceEqual(other.Rows);
    }
    private sealed class Entry
    {
        public Snapshot Source;
        public Task<NavigationGrid> Work;
    }
    private static readonly ConditionalWeakTable<GameData, Entry> Cache = new();
    // Capture only on the owner thread. Workers never enumerate live GameData.
    private static Snapshot Capture(GameData data)
    {
        var rows = new List<Shape>();
        foreach (var row in data.Blocks)
            rows.Add(new Shape(row.IsCircle, row.X, row.Y, row.W, row.H, row.R));
        return new Snapshot { MinX = data.WorldMinX, MinY = data.WorldMinY,
            MaxX = data.WorldMaxX, MaxY = data.WorldMaxY, Rows = rows.ToArray() };
    }
    public static Task<NavigationGrid> PrepareAsync(GameData data)
    {
        var snapshot = Capture(data);
        var entry = Cache.GetValue(data, _ => new Entry());
        lock (entry)
        {
            if (entry.Work != null && entry.Source.Same(snapshot) &&
                !entry.Work.IsFaulted && !entry.Work.IsCanceled &&
                (!entry.Work.IsCompleted || entry.Work.Result != null)) return entry.Work;
            entry.Source = snapshot;
            entry.Work = Task.Run(() => { try { return Build(snapshot); } catch (Exception) { return null; } });
            return entry.Work;
        }
    }
    public static bool TryBuild(GameData data, out NavigationGrid grid)
    {
        grid = data == null ? null : Build(Capture(data));
        return grid != null;
    }
    private static NavigationGrid Build(Snapshot data)
    {
        var grid = new NavigationGrid();
        if (!grid.Init(data.MinX, data.MinY, data.MaxX, data.MaxY, NavigationGrid.DefaultCellSize)) return null;
        const float margin = NavigationGrid.DefaultMargin;
        foreach (var row in data.Rows)
        {
            if (!float.IsFinite(row.X) || !float.IsFinite(row.Y)) return null;
            if (row.Circle)
            {
                if (!float.IsFinite(row.R) || row.R <= 0) return null;
                grid.AddCircle(row.X, row.Y, row.R + margin);
            }
            else
            {
                if (!float.IsFinite(row.W) || !float.IsFinite(row.H) || row.W <= 0 || row.H <= 0) return null;
                grid.AddRect(row.X - margin, row.Y - margin, row.W + 2 * margin, row.H + 2 * margin);
            }
        }
        return grid;
    }
}
