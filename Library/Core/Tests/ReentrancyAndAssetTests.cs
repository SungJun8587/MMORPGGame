using System.Net;
using System.Net.Sockets;
using System.Text;
using Core.Data;
using Core.Gfx;
using Core.Redis;
using Core.Util;
using Xunit;

namespace Core.Tests;

public sealed class ReentrancyAndAssetTests
{
    // 접속만 받고 곧바로 끊는 가짜 서버로 "대기 요청 만료" 콜백을 재연결 스레드에서 일으킨다.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PoolCanBeClearedFromExpiryCallback(bool reinitialize)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        var pool = new RedisConnectionPool();
        Task<Socket> accept = listener.AcceptSocketAsync();
        Assert.True(pool.Init("127.0.0.1", port, 0, 1));
        accept.Result.Dispose();
        listener.Stop();
        Thread.Sleep(500);

        using var done = new ManualResetEventSlim();
        string? callbackThread = null;
        Assert.True(pool.SendCommand(new[] { "PING" }, _ =>
        {
            callbackThread = Thread.CurrentThread.Name;
            pool.Clear();
            if (reinitialize) pool.Init("127.0.0.1", port, 0, 1);
            done.Set();
        }));
        Assert.True(done.Wait(20000));
        Assert.Equal("RedisPoolReconnect", callbackThread);
        pool.Dispose();
    }

    [Fact]
    public void SlowSinkFailureDoesNotEscapeRecord()
    {
        var metrics = new DbMetrics(new MetricRegistry(), slowMs: 1, slowSink: _ => throw new InvalidOperationException("sink"));
        metrics.Record("op", 10, false);
        Assert.Equal(1L, metrics.Slow);
    }

    // 스킨 삼각형 하나. 선택 항목(NORMAL, TEXCOORD_0, indices)은 넣지 않는다.
    private static string BareTriangle(int imageCount = 0, int imageBytes = 0)
    {
        var stream = new MemoryStream();
        var w = new BinaryWriter(stream);
        foreach (float f in new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }) w.Write(f);                     // 0: POSITION
        for (int i = 0; i < 12; i++) w.Write((byte)0);                                                  // 36: JOINTS
        for (int i = 0; i < 3; i++) { w.Write(1f); w.Write(0f); w.Write(0f); w.Write(0f); }             // 48: WEIGHTS
        foreach (float f in new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 }) w.Write(f); // 96: IBM
        w.Write(new byte[imageBytes]);                                                                  // 160: 이미지

        string uri = "data:application/octet-stream;base64," + Convert.ToBase64String(stream.ToArray());
        static string View(int offset, int length) => $"{{\"buffer\":0,\"byteOffset\":{offset},\"byteLength\":{length}}}";
        static string Accessor(int view, int type, int count, string shape) => $"{{\"bufferView\":{view},\"componentType\":{type},\"count\":{count},\"type\":\"{shape}\"}}";
        var json = new StringBuilder("{\"buffers\":[{\"uri\":\"" + uri + "\"}],\"bufferViews\":["
            + string.Join(",", View(0, 36), View(36, 12), View(48, 48), View(96, 64), View(160, imageBytes))
            + "],\"accessors\":["
            + string.Join(",", Accessor(0, 5126, 3, "VEC3"), Accessor(1, 5121, 3, "VEC4"), Accessor(2, 5126, 3, "VEC4"), Accessor(3, 5126, 1, "MAT4"))
            + "],\"nodes\":[{\"mesh\":0,\"skin\":0},{}],\"skins\":[{\"joints\":[1],\"inverseBindMatrices\":3}],"
            + "\"meshes\":[{\"primitives\":[{\"attributes\":{\"POSITION\":0,\"JOINTS_0\":1,\"WEIGHTS_0\":2}}]}]");
        if (imageCount > 0)
            json.Append(",\"images\":[").Append(string.Join(",", Enumerable.Repeat("{\"bufferView\":4}", imageCount))).Append(']');
        return json.Append('}').ToString();
    }

    [Fact]
    public void GltfOptionalAttributesAreSynthesized()
    {
        GltfModel model = GltfModel.Parse(BareTriangle(), _ => null!);
        Assert.Equal(3, model.VertexCount);
        Assert.Equal(new uint[] { 0, 1, 2 }, model.Indices);
        Assert.Equal(new float[6], model.Uvs);
        Assert.Equal(new float[] { 0, 0, 1, 0, 0, 1, 0, 0, 1 }, model.Normals);
    }

    [Fact]
    public void GltfMissingRequiredAttributeIsInvalidData()
    {
        string json = BareTriangle().Replace("\"POSITION\":0,", "");
        Assert.Throws<InvalidDataException>(() => GltfModel.Parse(json, _ => null!));
    }

    [Fact]
    public void GltfRepeatedImageViewsCountAgainstBudget()
    {
        const int imageBytes = 4 * 1024 * 1024;
        int tooMany = GltfModel.MaxTotalAssetBytes / imageBytes + 1;
        Assert.Throws<InvalidDataException>(() => GltfModel.Parse(BareTriangle(tooMany, imageBytes), _ => null!));
    }

    [Theory]
    [InlineData("\"mode\":5,")]
    [InlineData("\"mode\":1,")]
    [InlineData("\"mode\":\"4\",")]
    [InlineData("\"indices\":99,")]
    public void GltfUnsupportedOrBrokenPrimitiveIsInvalidData(string extra)
    {
        string json = BareTriangle().Replace("\"attributes\":", extra + "\"attributes\":");
        Assert.Throws<InvalidDataException>(() => GltfModel.Parse(json, _ => null!));
    }

    [Fact]
    public void GltfMalformedInputIsInvalidDataButExternalErrorsPassThrough()
    {
        Assert.Throws<InvalidDataException>(() => GltfModel.Parse("{", _ => null!));
        Assert.Throws<InvalidDataException>(() => GltfModel.Parse("{}", _ => null!));
        Assert.Throws<InvalidDataException>(() => GltfModel.Parse(BareTriangle().Replace("\"POSITION\":0", "\"POSITION\":99"), _ => null!));
        Assert.Throws<InvalidOperationException>(() => GltfModel.Parse("{\"buffers\":[{\"uri\":\"a.bin\"}]}", _ => throw new InvalidOperationException()));
        Assert.Equal(3, GltfModel.Parse(BareTriangle().Replace("\"attributes\":", "\"mode\":4,\"attributes\":"), _ => null!).VertexCount);
    }

    [Fact]
    public void LongWindowsPathsGetExtendedPrefix()
    {
        var method = typeof(SnowflakeIdGenerator).Assembly.GetType("Core.Util.DurableFile")!
            .GetMethod("ToExtendedLength", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        string Convert(string path) => (string)method.Invoke(null, new object[] { path })!;
        string tail = new string('a', 300);
        Assert.Equal(@"C:\short", Convert(@"C:\short"));
        Assert.Equal(@"\\?\C:\" + tail, Convert(@"C:\" + tail));
        Assert.Equal(@"\\?\UNC\server\share\" + tail, Convert(@"\\server\share\" + tail));
        Assert.Equal(@"\\?\C:\" + tail, Convert(@"\\?\C:\" + tail));
    }
}
