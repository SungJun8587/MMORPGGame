using System;
using Core.Gfx.ChunkTextures;
using Xunit;

namespace Core.Tests;

public sealed class AdaptiveUploadControllerTests
{
    [Fact]
    public void SpikeReducesImmediatelyAndBoundsHold()
    {
        var c = new AdaptiveUploadController();
        Assert.Equal(2L * 1024 * 1024, c.Observe(40, 10).MaxBytes);
        for (int i = 0; i < 100; i++) c.Observe(40, 10);
        Assert.Equal(new ChunkUploadBudget(1024L * 1024, 1, 0.5), c.Budget);
    }

    [Fact]
    public void EmaAndRecoveryRequireSustainedHeadroom()
    {
        var c = new AdaptiveUploadController(alpha: 1);
        c.Observe(40, 10);
        var reduced = c.Budget;
        for (int i = 0; i < 7; i++) c.Observe(10, 10);
        Assert.Equal(reduced, c.Budget);
        c.Observe(10, 10);
        Assert.True(c.Budget.MaxBytes > reduced.MaxBytes);
        for (int i = 0; i < 100; i++) c.Observe(10, 10);
        Assert.Equal(ChunkUploadBudget.Default, c.Budget);
    }

    [Fact]
    public void IdleDoesNotRecoverAndResetRestoresDefaults()
    {
        var c = new AdaptiveUploadController(alpha: 0.2);
        c.Observe(40, 10);
        c.Observe(10, 0);
        Assert.Equal(34.0, c.FrameEmaMilliseconds, 8);
        for (int i = 0; i < 100; i++) c.Observe(10, 0);
        Assert.Equal(2L * 1024 * 1024 / 2, c.Budget.MaxBytes);
        c.Reset();
        Assert.Equal(0.0, c.FrameEmaMilliseconds);
        Assert.Equal(ChunkUploadBudget.Default, c.Budget);
    }

    [Fact]
    public void RejectsInvalidSamplesAndBounds()
    {
        var c = new AdaptiveUploadController();
        Assert.Throws<ArgumentOutOfRangeException>(() => c.Observe(double.NaN, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => c.Observe(10, -1));
        Assert.Throws<ArgumentException>(() => new AdaptiveUploadController(
            minimum: new ChunkUploadBudget(100, 2, 2),
            maximum: new ChunkUploadBudget(50, 2, 2)));
    }
}
