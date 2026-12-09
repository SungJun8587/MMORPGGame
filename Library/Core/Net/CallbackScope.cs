// CallbackScope.cs : implementation of the CallbackScope class.
using System;
using System.Collections.Generic;

namespace Core.Net;

/// <summary>
/// 지금 스레드가 어느 서비스의 세션 콜백 안에 있는지 기록한다.
/// 콜백이 끝나야 세션 정리가 끝나므로, 그 안에서 부른 Close 는 전체 종료를 기다리지 않는다.
/// 서로 다른 서비스의 콜백이 중첩될 수 있어 스택으로 관리한다.
/// </summary>
internal static class CallbackScope
{
    [ThreadStatic] private static List<object?>? t_owners;

    public static Frame Enter(object? owner)
    {
        List<object?> owners = t_owners ??= new List<object?>(4);
        owners.Add(owner);
        return new Frame(owners);
    }

    public static bool IsInside(object owner) => t_owners != null && t_owners.Contains(owner);

    public readonly struct Frame : IDisposable
    {
        private readonly List<object?> _owners;

        public Frame(List<object?> owners) => _owners = owners;

        public void Dispose() => _owners.RemoveAt(_owners.Count - 1);
    }
}
