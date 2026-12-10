using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;

namespace GameViewer.Core.Net
{
    internal sealed class GatewayDiscoveryException : Exception
    {
        internal GatewayDiscoveryException(string message) : base(message) { }
    }

    internal static class GatewayDiscovery
    {
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
        { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None });

        internal static void Verify(string origin, string world, string version, string host, int port)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                string.IsNullOrEmpty(world) || world.Length > 64 || world == "." || world == ".." ||
                !global::Core.Util.ClientDataHandshake.IsVersion(version))
                throw new GatewayDiscoveryException("Gateway 탐색 설정 또는 데이터 버전 오류");
            foreach (char c in world)
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-' || c == '_'))
                    throw new GatewayDiscoveryException("World ID 형식 오류");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, "worlds/" + world + "/gateway?clientVersion=" + version));
            using var response = Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).GetAwaiter().GetResult();
            if (response.StatusCode != HttpStatusCode.OK)
                throw new GatewayDiscoveryException("Gateway 탐색 실패 (HTTP " + (int)response.StatusCode + ")");
            using var stream = response.Content.ReadAsStreamAsync(deadline.Token).GetAwaiter().GetResult();
            byte[] bytes = new byte[4097]; int length = 0;
            while (length < bytes.Length)
            {
                int n = stream.ReadAsync(bytes.AsMemory(length), deadline.Token).AsTask().GetAwaiter().GetResult();
                if (n == 0) break;
                length += n;
            }
            if (length > 4096) throw new GatewayDiscoveryException("Gateway 탐색 응답 크기 초과");
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length));
            var obj = json.RootElement;
            // Never redirect credentials to a newly advertised endpoint until game transport is authenticated.
            if (obj.GetProperty("id").GetString() != world ||
                obj.GetProperty("clientDataVersion").GetString() != version ||
                !string.Equals(obj.GetProperty("host").GetString(), host, StringComparison.OrdinalIgnoreCase) ||
                obj.GetProperty("port").GetInt32() != port)
                throw new GatewayDiscoveryException("Gateway 탐색 응답이 기존 World 접속 정보와 일치하지 않습니다");
        }
    }
}
