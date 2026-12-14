// HostResolver.cs : implementation of the HostResolver class.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Net;

/// <summary>
/// 호스트명 → IP 주소 해석. IP 문자열이면 DNS 없이 즉시 풀고, 이름이면 제한 시간을 두고 푼다.
/// 같은 이름을 동시에 물으면 조회 하나를 함께 기다린다(커넥션 풀처럼 한 호스트로 한꺼번에 접속하는 경우).
/// DNS 조회는 취소할 수 없어 시간이 지나도 백그라운드에서 계속될 수 있으므로, 프로세스 전체에서 동시에 살아 있는
/// 조회 수에 상한(MaxActiveResolvers)을 둔다. 넘으면 새 이름의 조회는 바로 실패하여 느린 DNS 가 스레드/소켓을 소진하지 못하게 한다.
/// </summary>
public static class HostResolver
{
    /// <summary>동시에 진행할 수 있는 DNS 조회 수(프로세스 전체). 같은 이름을 기다리는 호출들은 조회 하나로 센다.</summary>
    public const int MaxActiveResolvers = 4;

    private static readonly object s_gate = new object();
    private static readonly Dictionary<string, Task<IPAddress[]>> s_inFlight = new Dictionary<string, Task<IPAddress[]>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>진행 중인 DNS 조회 수(진단용).</summary>
    public static int ActiveResolvers
    {
        get { lock (s_gate) return s_inFlight.Count; }
    }

    /// <summary>
    /// host 를 해석해 주소 목록을 돌려준다. host 가 비었거나, 해석에 실패/초과하거나, 동시 해석 상한에 걸리면 null.
    /// 목록은 IPv4 가 앞에 오도록 정렬한다(같은 계열 안에서는 DNS 응답 순서 유지).
    /// </summary>
    public static async Task<IPAddress[]?> ResolveAsync(string host, int timeoutMs)
    {
        // 빈 문자열을 DNS 에 넘기면 로컬 호스트 주소로 해석돼 성공해 버린다. 설정이 비어 있는 경우를 성공으로 오인하지 않게 막는다.
        if (string.IsNullOrWhiteSpace(host))
            return null;

        if (IPAddress.TryParse(host, out IPAddress? ip))
            return new[] { ip };

        Task<IPAddress[]>? task = StartOrJoin(host);
        if (task == null)
            return null;

        try
        {
            IPAddress[] list = await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
            return OrderIPv4First(list);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // 같은 이름의 조회가 진행 중이면 그 작업을, 아니면 새로 시작한 작업을 돌려준다. 상한에 걸렸거나 시작하지 못하면 null.
    private static Task<IPAddress[]>? StartOrJoin(string host)
    {
        lock (s_gate)
        {
            if (s_inFlight.TryGetValue(host, out Task<IPAddress[]>? running))
                return running;

            if (s_inFlight.Count >= MaxActiveResolvers)
                return null;

            Task<IPAddress[]> task;
            try
            {
                task = Dns.GetHostAddressesAsync(host);
            }
            catch (Exception)
            {
                return null;    // 255자를 넘는 이름 등 형식이 잘못된 호스트명은 동기적으로 예외를 던진다.
            }

            s_inFlight.Add(host, task);

            // 이미 끝난 작업이어도 제거는 스레드 풀에서 실행되므로 위의 Add 뒤에 이루어진다.
            _ = task.ContinueWith(static (t, state) =>
            {
                _ = t.Exception;    // 시간 초과로 버려진 작업의 예외를 관찰해 둔다
                lock (s_gate)
                    s_inFlight.Remove((string)state!);
            }, host, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

            return task;
        }
    }

    /// <summary>주소 목록에서 IPv4 를 우선해 하나를 고른다. 비었으면 null.</summary>
    public static IPAddress? PickPreferred(IPAddress[]? list)
        => list?.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? list?.FirstOrDefault();

    private static IPAddress[] OrderIPv4First(IPAddress[] list)
    {
        // 같은 조회 결과를 여러 호출자가 받으므로 항상 새 배열을 돌려준다.
        if (list.Length < 2)
            return (IPAddress[])list.Clone();

        return list.Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Concat(list.Where(a => a.AddressFamily != AddressFamily.InterNetwork)).ToArray();
    }
}
