using Core.Redis;
using Core.Util;
using Xunit;

namespace Core.Tests;

public sealed class RedisZoneAdmissionTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task SharedCapacityAndGeneration()
    {
        string host = Environment.GetEnvironmentVariable("CORE_TEST_REDIS_HOST") ?? throw new InvalidOperationException("Set CORE_TEST_REDIS_HOST.");
        ushort port = ushort.Parse(Environment.GetEnvironmentVariable("CORE_TEST_REDIS_PORT") ?? "6379");
        var queue = new JobQueue();
        try
        {
            using var service = new RedisService(queue);
            Assert.True(service.Init(new[] { new RedisNode(1, host, port) }, 2));
            uint world = (uint)Random.Shared.Next(1, int.MaxValue);
            var generation = Guid.NewGuid();
            var a = new RedisZoneAdmissionManager(service, world, 1, generation);
            var b = new RedisZoneAdmissionManager(service, world, 1, generation);
            var stale = new RedisZoneAdmissionManager(service, world, 1, Guid.NewGuid());
            Assert.Equal(ZoneAdmissionResult.Granted, await a.InitializeEmptyAsync(1));
            try
            {
                var x = Guid.NewGuid(); var y = Guid.NewGuid();
                Assert.Equal(ZoneReservationObservation.UnknownReservation, await a.ObserveReservationAsync(x));
                Assert.Equal(ZoneReservationObservation.GenerationMismatch, await stale.ObserveReservationAsync(x));
                var results = await Task.WhenAll(a.ReserveAsync(x), b.ReserveAsync(y));
                Assert.Single(results, r => r == ZoneAdmissionResult.Granted);
                Assert.Single(results, r => r == ZoneAdmissionResult.Rejected);
                var winner = results[0] == ZoneAdmissionResult.Granted ? x : y;
                Assert.Equal(ZoneReservationObservation.Pending, await a.ObserveReservationAsync(winner));
                Assert.Equal(ZoneAdmissionResult.Rejected, await b.VerifyCommittedAsync(winner));
                Assert.Equal(ZoneAdmissionResult.Rejected, await a.ClaimActivationAsync(winner, 1, 2));
                Assert.Equal(ZoneAdmissionResult.Granted, await b.CommitAsync(winner));
                Assert.Equal(ZoneAdmissionResult.Rejected, await stale.ClaimActivationAsync(winner, 1, 2));
                Assert.Equal(ZoneReservationObservation.ActiveUnclaimed, await a.ObserveReservationAsync(winner));
                var claims = await Task.WhenAll(a.ClaimActivationAsync(winner, 1, 2), b.ClaimActivationAsync(winner, 3, 4));
                Assert.Single(claims, r => r == ZoneAdmissionResult.Granted);
                Assert.Single(claims, r => r == ZoneAdmissionResult.Rejected);
                Assert.Equal(ZoneReservationObservation.ActiveClaimed, await a.ObserveReservationAsync(winner));
                Assert.Equal(ZoneAdmissionResult.Rejected, await a.ClaimActivationAsync(winner, 1, 2));
                Assert.Equal(ZoneAdmissionResult.Granted, await a.VerifyCommittedAsync(winner));
                Assert.Equal(ZoneAdmissionResult.Rejected, await stale.VerifyCommittedAsync(winner));
                Assert.Equal(ZoneAdmissionResult.Rejected, await a.VerifyCommittedAsync(Guid.NewGuid()));
                Assert.Equal(ZoneAdmissionResult.Rejected, await stale.ReleaseAsync(winner));
                Assert.Equal(ZoneAdmissionResult.Rejected, await a.CancelAsync(winner));
                Assert.Equal(ZoneAdmissionResult.Rejected, await b.ReserveAsync(Guid.NewGuid()));
                Assert.Equal(ZoneAdmissionResult.Rejected, await a.ReleaseAsync(winner));
                ulong session = claims[0] == ZoneAdmissionResult.Granted ? 1UL : 3UL;
                ulong character = claims[0] == ZoneAdmissionResult.Granted ? 2UL : 4UL;
                Assert.Equal(ZoneAdmissionResult.Granted, await a.VerifyClaimAsync(winner, session, character));
                Assert.Equal(ZoneAdmissionResult.Rejected, await a.VerifyClaimAsync(winner, session, character + 10));
                Assert.Equal(ZoneAdmissionResult.Rejected, await stale.VerifyClaimAsync(winner, session, character));
                Assert.Equal(ZoneAdmissionResult.Rejected, await a.ReleaseRemovedAsync(winner, session, character + 10));
                Assert.Equal(ZoneAdmissionResult.Rejected, await stale.ReleaseRemovedAsync(winner, session, character));
                Assert.Equal(ZoneAdmissionResult.Granted, await a.ReleaseRemovedAsync(winner, session, character));
                Assert.Equal(ZoneReservationObservation.ClaimTombstone, await a.ObserveReservationAsync(winner));
                Assert.Equal(ZoneReservationObservation.ClaimTombstone, await a.ObserveReservationForCharacterAsync(winner, character));
                Assert.Equal(ZoneReservationObservation.ClaimTombstone, await a.ObserveReservationForSessionAsync(winner, session, character));
                Assert.Equal(ZoneReservationObservation.Inconsistent, await a.ObserveReservationForSessionAsync(winner, session + 10, character));
                Assert.Equal(ZoneReservationObservation.Inconsistent, await a.ObserveReservationForSessionAsync(winner, session, character + 10));
                Assert.Equal(ZoneReservationObservation.Inconsistent, await a.ObserveReservationForCharacterAsync(winner, character + 10));
                Assert.Equal(ZoneReservationObservation.GenerationMismatch, await stale.ObserveReservationForCharacterAsync(winner, character));
                Assert.Equal(ZoneAdmissionResult.Granted, await a.ReleaseRemovedAsync(winner, session, character));
                Assert.Equal(ZoneAdmissionResult.Rejected, await a.VerifyClaimAsync(winner, session, character));
                Assert.Equal(ZoneAdmissionResult.Rejected, await b.VerifyCommittedAsync(winner));
                Assert.Equal(ZoneAdmissionResult.Rejected, await b.ClaimActivationAsync(winner, 1, 2));
                Assert.Equal(ZoneAdmissionResult.Rejected, await b.ReserveAsync(winner));
                var unclaimed = Guid.NewGuid();
                Assert.Equal(ZoneAdmissionResult.Granted, await a.ReserveAsync(unclaimed));
                Assert.Equal(ZoneAdmissionResult.Granted, await a.CommitAsync(unclaimed));
                Assert.Equal(ZoneAdmissionResult.Granted, await a.ReleaseAsync(unclaimed));
                Assert.Equal(ZoneReservationObservation.SeenInactive, await a.ObserveReservationAsync(unclaimed));
                Assert.Equal(ZoneReservationObservation.SeenInactive, await a.ObserveReservationForCharacterAsync(unclaimed, character));
                Assert.Equal(ZoneAdmissionResult.Rejected, await a.ReserveAsync(unclaimed));
                var race = Guid.NewGuid();
                Assert.Equal(ZoneAdmissionResult.Granted, await b.ReserveAsync(race));
                Assert.Equal(ZoneAdmissionResult.Granted, await b.CommitAsync(race));
                var raceResults = await Task.WhenAll(a.ClaimActivationAsync(race, 5, 6), b.ReleaseAsync(race));
                Assert.Single(raceResults, r => r == ZoneAdmissionResult.Granted);
                Assert.Single(raceResults, r => r == ZoneAdmissionResult.Rejected);
                if (raceResults[0] == ZoneAdmissionResult.Granted)
                    Assert.Equal(ZoneAdmissionResult.Granted, await a.ReleaseRemovedAsync(race, 5, 6));
                Assert.Equal(ZoneAdmissionResult.Rejected, await b.ClaimActivationAsync(race, 5, 6));
            }
            finally
            {
                string prefix = FormattableString.Invariant($"mmorpg:admission:{{{world}:1}}:");
                await service.SendCommandAsync(new[] { "DEL", prefix + "meta", prefix + "pending", prefix + "active", prefix + "seen" });
            }
        }
        finally { queue.Close(true); }
    }
}
