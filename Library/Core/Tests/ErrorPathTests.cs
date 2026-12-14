// ErrorPathTests.cs : 로그 출력이 막히거나 콜백이 던지는 상황, 저장 실패 되돌리기 검증.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Core.Util;
using Xunit;

namespace Core.Tests;

public class ErrorPathTests
{
    private sealed class ThrowingValue
    {
        public override string ToString() => throw new InvalidOperationException("ToString");
    }

    private sealed class BlockedWriter : TextWriter
    {
        public readonly ManualResetEventSlim Release = new ManualResetEventSlim(false);
        public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value)
        {
            Entered.Set();
            Release.Wait();
        }
    }

    [Fact]
    public void ShutdownWaitsOnceWhenConsoleIsBlocked()
    {
        TextWriter original = Console.Out;
        var blocked = new BlockedWriter();
        try
        {
            Console.SetOut(blocked);
            LogManager.Info("blocked console line");
            Assert.True(blocked.Entered.Wait(5000));

            var sw = Stopwatch.StartNew();
            LogManager.Instance.Shutdown();
            Assert.True(sw.ElapsedMilliseconds < 9000, "Shutdown ms = " + sw.ElapsedMilliseconds);
        }
        finally
        {
            blocked.Release.Set();
            LogManager.Instance.Flush();
            Console.SetOut(original);
        }
    }

    [Fact]
    public void LogCallDoesNotThrowWhenArgumentToStringThrows()
    {
        LogManager.Info("value={0}", new ThrowingValue());
        LogThrottle.Error("errorpath.tostring", 1000, "value={0}", new ThrowingValue());
    }

    [Fact]
    public void RequeueMergesOlderValueIntoNewerOne()
    {
        var queue = new WriteBehindQueue<int, string>(merge: (older, newer) => older + newer);
        var drained = new List<KeyValuePair<int, string>>();
        queue.Enqueue(1, "a", 0);
        queue.DrainAll(drained);
        queue.Enqueue(1, "b", 1);

        Assert.True(queue.Requeue(1, drained[0].Value, 2));
        Assert.True(queue.TryGet(1, out string value));
        Assert.Equal("ab", value);
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public void RequeueWithoutMergeKeepsNewerValue()
    {
        var queue = new WriteBehindQueue<int, string>();
        queue.Enqueue(1, "new", 0);

        Assert.False(queue.Requeue(1, "old", 1));
        Assert.True(queue.TryGet(1, out string value));
        Assert.Equal("new", value);
    }

    [Fact]
    public void EventBusContinuesWhenOnErrorThrows()
    {
        var bus = new EventBus();
        bus.OnError = _ => throw new InvalidOperationException("OnError");
        bool second = false;
        bus.Subscribe<int>(_ => throw new InvalidOperationException("handler"));
        bus.Subscribe<int>(_ => second = true);

        bus.Publish(1);

        Assert.True(second);
    }
}
