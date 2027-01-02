using Core.EventLog;
namespace Game.LogServer;

public sealed record FileIdentity(byte[] Id, string RelativePath, byte[] Hash, long Length);
public sealed record Checkpoint(long Offset, long Count, bool Complete);
public sealed record LogRow(EventEnvelope Envelope, byte[] Payload, byte[] Hash, long EndOffset);

public interface ILogStore
{
    Task VerifyScopeAsync(CancellationToken ct);
    Task<Checkpoint> ReadAsync(FileIdentity file, CancellationToken ct);
    // Return false on competing checkpoint advancement; never skip a range.
    Task<bool> CommitAsync(FileIdentity file, Checkpoint expected, IReadOnlyList<LogRow> rows, CancellationToken ct);
}
