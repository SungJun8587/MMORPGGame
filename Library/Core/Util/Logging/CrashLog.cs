// CrashLog.cs : 처리되지 않은 예외를 로그 파일에 남긴다.
using System;
using System.Threading.Tasks;

namespace Core.Util;

/// <summary>
/// 프로세스 시작 때 <see cref="Install"/>을 한 번 부르면, 처리되지 않은 예외를 Error 로그에 쓰고 큐를 비운 뒤 종료되게 한다.
/// 관찰되지 않은 Task 예외는 Warning 으로 남긴다. 프로세스의 종료/계속 여부는 바꾸지 않는다.
/// 스택 오버플로, Environment.FailFast, 외부에서의 강제 종료는 이 경로를 거치지 않는다.
/// 메모리 덤프는 런타임 환경 변수(DOTNET_DbgEnableMiniDump=1)로 남긴다.
/// </summary>
public static class CrashLog
{
    private static readonly object s_lock = new object();
    private static bool s_installed;

    public static void Install()
    {
        lock (s_lock)
        {
            if (s_installed)
                return;
            s_installed = true;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
            TaskScheduler.UnobservedTaskException += OnUnobserved;
        }
    }

    public static void Uninstall()
    {
        lock (s_lock)
        {
            if (!s_installed)
                return;
            s_installed = false;
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    private static void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            // 먼저 비운다: 큐가 가득 차 있으면 예외 줄이 버려진다.
            LogManager.Instance.Flush();
            LogManager.Error("[CrashLog] unhandled exception (terminating={0}): {1}", e.IsTerminating, e.ExceptionObject);
            LogManager.Instance.Flush();
        }
        catch { /* 종료 중의 로그 실패가 원래 예외를 가리지 않게 한다 */ }
    }

    private static void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try { LogManager.Warning("[CrashLog] unobserved task exception: {0}", e.Exception); }
        catch { /* 파이널라이저 스레드에서 불린다: 예외를 밖으로 내보내지 않는다 */ }
    }
}
