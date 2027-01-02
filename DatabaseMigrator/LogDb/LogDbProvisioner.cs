using Game.SchemaCompatibility;
using Core.Data;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace Game.LogServer;

// Additive bootstrap for dedicated, pre-created LogDB only. GameDB and account DB
// provisioning remain separate. The --offline flag is the operator's assertion.
internal static class LogDbProvisioner
{
    private static readonly string[] CommonTables = ["log_scope", "log_events", "log_file_checkpoints"];
    private static readonly string[] GroupTables =
    [
        "log_schema_features", "gold_logs", "red_diamond_logs", "blue_diamond_logs",
        "equipment_logs", "equipment_enhance_logs", "equipment_upgrade_logs",
        "equipment_option_logs", "equipment_socket_logs", "equipment_state_logs", "item_logs", "log_save_reason_evidence"
    ];

    public static async Task RunAsync(CollectorOptions options, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.ExpectedDatabase))
            throw new InvalidDataException("Provisioning requires ExpectedDatabase.");
        string env = $"MMORPG_LOGDB_{options.ScopeFolder.ToUpperInvariant()}_DBA_CONNECTION";
        string connection = Environment.GetEnvironmentVariable(env)
            ?? throw new InvalidDataException("Dedicated DBA connection environment missing.");
        var builder = new MySqlConnectionStringBuilder(connection)
        {
            Pooling = false, PersistSecurityInfo=false, AllowLoadLocalInfile=false, ConnectionTimeout = 10, DefaultCommandTimeout = 60
        };
        if (builder.Database != options.ExpectedDatabase)
            throw new InvalidDataException("Provisioning database name mismatch.");
        await using var db = new MySqlConnection(builder.ConnectionString);
        await db.OpenAsync(ct);
        using (var cmd = new MySqlCommand("SELECT DATABASE()", db))
            if (!MySqlSchemaCase.Matches(Convert.ToString(await cmd.ExecuteScalarAsync(ct)), options.ExpectedDatabase, await MySqlSchemaCase.ModeAsync(db,ct)))
                throw new InvalidDataException("Selected database mismatch.");
        // Connection-local advisory lock. Unpooled connection disposal releases it.
        string lockName = "MMOLog:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.Database.ToUpperInvariant())))[..48];
        using (var cmd = new MySqlCommand("SELECT GET_LOCK(@name,0)", db))
        {
            cmd.Parameters.AddWithValue("@name", lockName);
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) != 1)
                throw new InvalidDataException("Another LogDB initializer is active.");
        }
        var tables = new HashSet<string>(StringComparer.Ordinal);
        var allowed = new HashSet<string>(CommonTables, StringComparer.Ordinal);
        allowed.UnionWith(NumericLogProjection.Tables(options.GroupId));
        if (options.GroupId > 0)
        {
            allowed.UnionWith(GroupTables);
            allowed.UnionWith(LogDbPartitionPlan.AuxiliaryTables);
        }
        using (var cmd = new MySqlCommand("SELECT TABLE_NAME,TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA=DATABASE()", db))
        using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                string table = reader.GetString(0);
                if (reader.GetString(1) != "BASE TABLE" || !allowed.Contains(table))
                    throw new InvalidDataException("Target contains unrelated objects; refusing initialization.");
                tables.Add(table);
            }
        }

        var common = Statements("001_LogDb.sql");
        string[] economy = options.GroupId > 0 ? Statements("002_EconomyLogs.sql") : [];
        if (!common[0].StartsWith("CREATE TABLE IF NOT EXISTS log_scope (", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected embedded migration order.");
        // No implicit adoption: only an empty database, or the sole empty identity
        // table left by an interrupted bootstrap, may be bound automatically.
        if (!tables.Contains("log_scope"))
        {
            if (tables.Count != 0) throw new InvalidDataException("Unbound nonempty database.");
            await ExecuteAsync(db, common[0], ct);
        }
        bool bound = await VerifyIdentityAsync(db, options, ct);
        if (!bound)
        {
            if (tables.Any(name => name != "log_scope"))
                throw new InvalidDataException("Unbound nonempty database.");
            using var cmd = new MySqlCommand("INSERT INTO log_scope(singleton,scope_kind,group_id,schema_version) VALUES(1,@scope,@group,1)", db);
            cmd.Parameters.AddWithValue("@scope", options.Scope);
            cmd.Parameters.AddWithValue("@group", options.GroupId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (!await VerifyIdentityAsync(db, options, ct))
            throw new InvalidDataException("LogDB identity missing.");
        if (tables.Contains("log_schema_features"))
        {
            using var cmd = new MySqlCommand("SELECT feature_version FROM log_schema_features WHERE feature_name='economy'", db);
            object? marker = await cmd.ExecuteScalarAsync(ct);
            if (marker is not null && Convert.ToInt32(marker) != 2)
                throw new InvalidDataException("Unexpected economy feature version.");
        }
        foreach (string sql in common.Skip(1))
            await ExecuteAsync(db, sql, ct);
        foreach (string sql in economy)
            await ExecuteAsync(db, sql, ct);
        if (options.GroupId > 0)
            foreach (string sql in Statements("003_SaveReasonEvidence.sql"))
                await ExecuteAsync(db, sql, ct);
        // Verify the identity, migration marker and read access to projection tables.
        await new MySqlLogStore(options, builder.ConnectionString).VerifyTablesAsync(ct);
        Console.WriteLine($"LogDB initialized: {options.ScopeFolder}. Verify runtime credentials separately with --check.");
    }

    private static async Task<bool> VerifyIdentityAsync(MySqlConnection db, CollectorOptions options, CancellationToken ct)
    {
        using var cmd = new MySqlCommand("SELECT singleton,scope_kind,group_id,schema_version FROM log_scope", db);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return false;
        if (reader.GetInt32(0) != 1 || reader.GetString(1) != options.Scope ||
            reader.GetInt32(2) != options.GroupId || reader.GetInt32(3) != 1 ||
            await reader.ReadAsync(ct))
            throw new InvalidDataException("Existing LogDB identity mismatch; no migration applied.");
        return true;
    }

    private static async Task ExecuteAsync(MySqlConnection db, string sql, CancellationToken ct)
    {
        using var cmd = new MySqlCommand(sql, db);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Only bundled, reviewed SQL files are accepted. They contain simple
    // DDL/DML statements, no delimiters/procedures/semicolons in quoted values.
    internal static string[] Statements(string file)
    {
        var assembly = typeof(LogDbProvisioner).Assembly;
        string resource = assembly.GetManifestResourceNames().Single(x => x.EndsWith(".Schema.Log." + file, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource) ?? throw new InvalidDataException("Missing SQL resource.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string content = string.Join("\n", reader.ReadToEnd().Split('\n')
            .Where(line => !line.TrimStart().StartsWith("--", StringComparison.Ordinal)));
        return content.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(sql => sql.Length > 0).ToArray();
    }
}
