using Core.Data;
using System;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace Game.Persistence.MySql;

// CFG19-23 managed database startup tripwire. Legacy databases with no marker
// retain their established behavior; a partially provisioned managed DB fails closed.
public static class MySqlProvisioningFence
{
    public static async Task<bool> VerifyAsync(string connectionString,string role,CancellationToken ct,bool requireExactManagedHistory=false)
    {
        var b=new MySqlConnectionStringBuilder(connectionString){Pooling=false,ConnectionTimeout=5,DefaultCommandTimeout=5};
        if (requireExactManagedHistory) b.SslMode=MySqlSslMode.Required;
        await using var c=new MySqlConnection(b.ConnectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT DATABASE()";
        if (requireExactManagedHistory && !MySqlSchemaCase.Matches(Convert.ToString(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)),b.Database,await MySqlSchemaCase.ModeAsync(c,ct).ConfigureAwait(false)))
            throw new InvalidOperationException("Managed database target mismatch.");
        cmd.CommandText="SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='cfg_db_provision_state'";
        if(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))==0)return false;
        cmd.CommandText="SELECT COUNT(*) FROM cfg_db_provision_state";
        if(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!=1)throw new InvalidOperationException("Managed database marker invalid.");
        cmd.CommandText=@"SELECT COUNT(*) FROM cfg_db_provision_state p WHERE p.id=1 AND p.db_role=@role
            AND p.ready=1 AND p.pending_version IS NULL AND p.target_version>0
            AND p.target_version=(SELECT COUNT(*) FROM schema_version)
            AND p.target_version=(SELECT MAX(version) FROM schema_version)
            AND 1=(SELECT MIN(version) FROM schema_version)";
        cmd.Parameters.AddWithValue("@role",role);
        if(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!=1)throw new InvalidOperationException("Managed database not ready.");
        if (requireExactManagedHistory)
        {
            var expected = role switch
            {
                "account" => ManagedAccount,
                "game" => ManagedGame,
                _ => throw new InvalidOperationException("Unknown managed database role.")
            };
            cmd.Parameters.Clear();
            cmd.CommandText="SELECT version,name,checksum FROM schema_version ORDER BY version";
            await using var reader=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            int index=0;
            while(await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if(index>=expected.Length || reader.GetInt32(0)!=index+1 ||
                   reader.GetString(1)!=expected[index].Name || reader.GetString(2)!=expected[index].Hash)
                    throw new InvalidOperationException("Managed database migration history mismatch.");
                index++;
            }
            if(index!=expected.Length)throw new InvalidOperationException("Managed database migration history incomplete.");
            await reader.DisposeAsync().ConfigureAwait(false);
            if(role=="game")
            {
                cmd.CommandText="SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME IN ('accounts','game_tickets','game_ticket_gate')";
                if(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!=0)
                    throw new InvalidOperationException("Managed game DB contains legacy auth tables.");
            }
        }
        return true;
    }

    // Pinned to CFG23 DatabaseMigrationPlan.json; update together with future schema releases.
    private static readonly (string Name,string Hash)[] ManagedAccount =
    {
        ("account_identity","6d5a3a71f566f0e29fca38e05eaba20041ca798e63bdca726bbaa04ca9bfcc2b"),
    };

    // Pinned to CFG23 DatabaseMigrationPlan.json; update together with future schema releases.
    private static readonly (string Name,string Hash)[] ManagedGame =
    {
        ("players","067bf569100089c920c6679c9bd5c8523c27153c4cae1fd0bdeb2ad6c4349162"),
        ("player_level","b0ee7b135c40dd31dcf180a4deb63ceb76d8eb744d91b08ccf723631594ff816"),
        ("player_currency","f87d26b86e7f00a293cff16b0611da07b41ca5c2b687d7009fb24357c4864f7c"),
        ("player_skill","248fffed0119055923665466baedfc503f1ea0f944d756a7bc2da0af761cc1c3"),
        ("accounts","c9cb54d01d061727cdd0a47c039a2f7d2936ea10b9765e26314c54cf1f26f6c8"),
        ("player_pet","4741988aa8abe6ddf942eee581c26123ab2f8d04c6bbc0f9beb71b7edcd2ec54"),
        ("player_shop_buy","5d230d8b7ed3c190747c05b244ec2d43db88b21e2f1fe423fc2823d73db66f83"),
        ("player_package","38ea49583968b47995816ac4321bcce6e12708f29eaaafc7ba47b85721ceec37"),
        ("player_mail","d1d8ee218c604619c411e3da0729a973912b79ace05644f582c83ce9fa66842f"),
        ("player_rank","43d12b4c9c0a585291e5a6979f01bd35df23bd2181b8aed831e345df3b93343b"),
        ("rank_junwi","f67283129c720187fb7736cd3373cff71e5721d44db1c419b8b90da3a12b7d91"),
        ("player_equip","e36dcf2e029cd26c05061dd4b436bfa1cd6fe812bd63397b06aed2f4f667cb51"),
        ("player_accessory","cf252f15f168a34dcc69b07847608eca6399f56df11f377713f77f9792a352fe"),
        ("player_quest","c6010850cda8b727e684b3e0f3f835e56e81a3f6638d094660a4d4d069470b67"),
        ("player_bag","d44cb858d72eb28aac19f2c66fb26557310528eb964f6e934e48ad0a1b0219ee"),
        ("player_attendance","d537e6c29d2f953c6d8dc3eaa01b2fb188017f480d14ef0aff911b371980c39a"),
        ("player_growth","771a8efcbb11a20a0fcc5c6a9fa4d6b269baa59643b3891635830dde0845ca48"),
        ("player_equip_rows","b46bc455e57eda9190d78a62e0958e34be2fe2f2a27df4b24a3a3ce816d513ea"),
        ("player_save_version","86b36120fdb0863cf2df7bc588f0faed9a7aa8a2e97f4e8556ae1151fe88f4c2"),
        ("player_ownership","d4b00e239ff201821d240e3ccc4eb8010a2d03ebf5bc9ee50b5733f9f2cfd6d5"),
        ("game_tickets","060b188bd9a9d2b0ae704b4db59a81827ff90e3e219e9502fb9c1e5518464ab2"),
        ("gateway_startup_guard","1df6575c3d56ff065c8b9ad2023d3b8f1b54cca64868254ba6c69894122e0883"),
        ("world_account_session","faee92d9c7841154ae28715f87f27da91b31bb132edc6c9018e37a55cb1fb4fc"),
        ("gateway_namespace_history","597f449bddba200259ad82fa2c5400214795461b265ba52f39e9c2f8ae9add14"),
        ("player_final_save_receipt","e1e0304aad23e3abaab7debb7a50d15b5bb42b67871baa022ddf9fc30a5b3231"),
        ("producer_identity","984e5769355a3fc0413ce88ea769debf7e37682589c328821a3231343b6ace93"),
        ("producer_ownership","abf4ce6577a8f346a7eaa7f3228c187da31e2894a4b4f7dc6bb849d37badd846"),
        ("gateway_recovery","a8ad308196b7e5dc36fca35e89cce18579c8df05778420265774630d8f5808f1"),
        ("gateway_recovery_phase","dc6389258a571899317d228924764e461be0060458828c5c154f9cf5da784381"),
        ("gateway_recovery_lease","5bf071a21de62b91d888e13c23fabee77e76ba83f5cc618b1df19253a6db7e0e"),
        ("gateway_recovery_exposure","543a28d0f1eb32c254f4caef66d24dd5681d0b703cd62979bb5d09b732019c53"),
        ("gateway_zone_removal","bbeda97061cbbc9048d43efd7f16955094e63565fb37ee6cae81db1d1db30fea"),
        ("gateway_recovery_correlation","e91df45318dd0fabd037b61c1ce43c779cb269a550c04b06d10db62edbe5c220"),
        ("gateway_zone_cancellation","b6f7f543da00bccc3cba4ced747aab81823ef3f44c076681842deb0c75e75af2"),
        ("gateway_zone_account_owner","c384b0d390a35dc00ec29b116fe712ed042772a580f0b9836df73fccfcb855b8"),
        ("gateway_entry_attempt","703aecf2827fa7995febcb1e8a47ac1a6a94c8eb89009b9bbfd0f04b3828d20a"),
        ("gateway_entry_attempt_dispatch","c63638a3fff4a804662bc09c74342ee83128f0ecd701c48bee94ba8e0aba5992"),
        ("gateway_recovery_writer_coverage","325ca69c778643765785cb5238d2dbfec53b2cc3f62defd7278a415f8d4a98d9"),
        ("gateway_recovery_session","eccfcad27efe374c168c48f9fa0de63e162b78f6378ef97f85b151a0c7f082d2"),
        ("player_save_payload","93eb8d9cbc77bb8a81d93e2b0544c99ce160e8b0dd203bda81ed8fd614621c4e"),
        ("player_journal_receipt","5b7c76a6a475b0449d51efbf3526e788f3544cab97956ad7238243dd779c04ef"),
        ("character_account_gate","be489159be2688e3c6c930db901a96c870c8a9fb80520c6aa38f5da6f416485e"),
        ("channel_recovery_scope","866837437ac9499c061acedfbe7e72fc7d884fbd28e3f95544f84348e7a827f9"),
        ("gateway_diagnostic_run","3ccb6a2eedfc81a0bebacdc2c8301fc1fc5aafe3fdd7e4c57a3336d5aebdfbe8"),
        ("remove_legacy_auth_tables","115dbda51f8ae93b7a2cbf5765cda310222bd6c5b31f64741c9e177479ead305"),
    };
}
