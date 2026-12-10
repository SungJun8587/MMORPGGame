using Game.Persistence;
namespace Game.AccountServer;
internal interface IGameTicketStore
{
    Task<string> IssueAsync(ulong id, CancellationToken ct);
    Task<AuthOutcome> ConsumeAsync(string? ticket, CancellationToken ct);
}
