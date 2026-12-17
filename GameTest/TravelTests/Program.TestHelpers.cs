using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;
using Game.ZoneServer;

namespace Game.TravelTests;

public static partial class Program
{
    static PlayerState PS(ulong id, int hp)
    {
        var state = new PlayerState { CharId = id, HeroId = 1, HasVitals = true, Hp = hp, Level = 1 };
        state.Items.Add(new KeyValuePair<uint, uint>(1001, 1));
        return state;
    }

    static int HeroBaseHp(string data) => GameDataLoader.LoadHeroes(data)?.FindHero(1)?.Stats.MaxHp
        ?? throw new InvalidOperationException("Hero 1 not found in " + data);

    static bool WaitFor(Func<bool> condition, int timeoutMs = 6000)
    {
        long end = Environment.TickCount64 + timeoutMs;
        do { if (condition()) return true; Thread.Sleep(10); } while (Environment.TickCount64 < end);
        return condition();
    }

    sealed class FlakyStore : IPlayerStore
    {
        public readonly InMemoryPlayerStore Inner = new InMemoryPlayerStore();
        public volatile bool FailAll, CircuitOpen;
        public volatile int FailNext;
        public ulong PoisonId;
        private int _saveCalls, _openRejects;
        public int SaveCalls => Volatile.Read(ref _saveCalls);
        public int OpenRejects => Volatile.Read(ref _openRejects);

        public async Task<PlayerState?> LoadAsync(ulong id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (FailAll) throw new InvalidOperationException("Injected read failure");
            if (CircuitOpen) throw new CircuitOpenException();
            return await Inner.LoadAsync(id, ct).ConfigureAwait(false);
        }

        private void BeforeSave(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _saveCalls);
            if (CircuitOpen) { Interlocked.Increment(ref _openRejects); throw new CircuitOpenException(); }
            if (FailAll) throw new InvalidOperationException("Injected save failure");
            int remaining;
            do { remaining = FailNext; if (remaining <= 0) return; }
            while (Interlocked.CompareExchange(ref FailNext, remaining - 1, remaining) != remaining);
            throw new InvalidOperationException("Injected transient save failure");
        }

        public async Task SaveAsync(PlayerState state, CancellationToken ct)
        {
            BeforeSave(ct);
            if (PoisonId != 0 && state.CharId == PoisonId) throw new InvalidOperationException("Injected poison record");
            await Inner.SaveAsync(state, ct).ConfigureAwait(false);
        }

        public async Task SaveBatchAsync(IReadOnlyList<PlayerState> states, CancellationToken ct)
        {
            BeforeSave(ct);
            foreach (var state in states)
                if (PoisonId != 0 && state.CharId == PoisonId) throw new InvalidOperationException("Injected poison record");
            await Inner.SaveBatchAsync(states, ct).ConfigureAwait(false);
        }
    }
}
