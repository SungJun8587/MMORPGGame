// MySqlPlayerStore 통합 시험(실제 MySQL 필요).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Data;
using Game.Persistence.MySql;
using Game.Persistence;
using Game.ZoneCommon;
using MySqlConnector;

namespace Game.Persistence.MySql.Tests;

public static class Program
{
    private static int s_pass, s_fail;

    private static void Check(bool ok, string what)
    {
        if (ok) { ++s_pass; return; }
        ++s_fail;
        Console.WriteLine("  FAIL: " + what);
    }

    public static async Task<int> Main()
    {
        string? cs = Environment.GetEnvironmentVariable("CORE_DATA_TEST_DB");
        if (string.IsNullOrEmpty(cs))
        {
            Console.WriteLine("CORE_DATA_TEST_DB 가 없어 시험을 건너뜁니다.");
            return 2;
        }
        try { await Run(cs); }
        catch (Exception e) { ++s_fail; Console.WriteLine("  FAIL (exception): " + e); }
        Console.WriteLine("passed " + s_pass + ", failed " + s_fail);
        return s_fail == 0 ? 0 : 1;
    }

    private static async Task<long> Scalar(MySqlConnection c, string sql)
    {
        await using MySqlCommand cmd = new MySqlCommand(sql, c);
        object? r = await cmd.ExecuteScalarAsync();
        return r == null || r is DBNull ? -1 : Convert.ToInt64(r);
    }

    private static async Task Exec(MySqlConnection c, string sql)
    {
        await using MySqlCommand cmd = new MySqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string FindSchemaDir()
    {
        for (string? d = AppContext.BaseDirectory; d != null; d = Path.GetDirectoryName(d))
        {
            string p = Path.Combine(d, "DatabaseMigrator", "Schema", "Game");
            if (Directory.Exists(p)) return p;
        }
        throw new DirectoryNotFoundException("DatabaseMigrator/Schema/Game not found above " + AppContext.BaseDirectory);
    }

    private static PlayerState Make(ulong id, int hp)
    {
        PlayerState s = new PlayerState { CharId = id, HeroId = 3, HasVitals = true, Hp = hp, Mp = 7, ArrivalZone = 2, ArrivalX = 12.5f, ArrivalY = 33.25f, Level = 9, Exp = 120, Rank = 4, Merit = 987654 };
        s.Equip[0] = 3; s.Equip[3] = 6; s.EquipOwned[0] = (1 << 1) | (1 << 3); s.EquipOwned[3] = 1 << 6;
        s.Wallet.Add(new KeyValuePair<uint, uint>(1, 5000));
        s.Wallet.Add(new KeyValuePair<uint, uint>(2, 30));
        s.Skills.Add(new KeyValuePair<uint, byte>(11, 1));
        s.Skills.Add(new KeyValuePair<uint, byte>(12, 2));
        s.Items.Add(new KeyValuePair<uint, uint>(1001, 3));
        s.Items.Add(new KeyValuePair<uint, uint>(1002, 1));
        s.Pets.Add(new PetRecord(1, 3, 40));
        s.Pets.Add(new PetRecord(2, 1, 0));
        s.ShopBuys.Add(new ShopBuyRecord(1, 20000, 3));
        s.Packages.Add(new PackageRecord(2, 0b101));
        MailRecord mail = new MailRecord { MailId = 4, Kind = MailKind.Item, Read = true, Title = "점검 보상", Body = "받으세요", ReceivedAt = 1_800_000_000, ExpireAt = 1_800_000_000 + 7 * 86400, ClaimedAt = 1_800_000_100 };
        mail.Rewards.Add(new KeyValuePair<uint, uint>(1001, 5)); mail.Rewards.Add(new KeyValuePair<uint, uint>(1002, 30));
        s.Mails.Add(mail);
        MailRecord pm = new MailRecord { MailId = 5, Kind = MailKind.Package, Title = "패키지", ReceivedAt = 1_800_000_000 };
        pm.Rewards.Add(new KeyValuePair<uint, uint>(1, 1)); pm.Rewards.Add(new KeyValuePair<uint, uint>(3, 1));
        s.Mails.Add(pm);
        s.EquippedPet = 2;
        return s;
    }

    // A real SQL character and two independent channel writers sharing the same GameDB.
    // Test-only administrative generation changes; no network or production authorization.
    private static async Task VerifyFencedChannelJournalAsync(string cs, MySqlDb admin,
        MySqlPlayerStore store, MySqlPlayerStore other, CancellationToken ct)
    {
        const ulong account = 987654321;
        var characters = new MySqlCharacterStore(admin,initializeOwnership:true);
        var created = await characters.CreateCharacterAsync(account,"Cfg33Hero",3,5,ct);
        Check(created.Result == AccountResult.Ok && created.Character != null,"CFG33 group character created with ownership");
        ulong id = (created.Character ?? throw new InvalidOperationException("Fixture character missing.")).CharId;
        Check((await characters.ListCharactersAsync(account,ct)).Any(x => x.CharId == id),"CFG33 same group character visible");
        Check(await characters.GetCharacterAsync(account+1,id,ct) == null,"CFG33 foreign account cannot load character");
        var ch1 = (await store.AdvanceProducerAsync(Guid.NewGuid(),0,Guid.NewGuid(),ct))!;
        var ch2 = (await other.AdvanceProducerAsync(Guid.NewGuid(),0,Guid.NewGuid(),ct))!;
        var released = await store.LoadOwnershipAsync(id,ct) ?? throw new InvalidOperationException("Fixture ownership missing.");
        Check(released.Phase == PlayerOwnershipPhase.Released && released.OwnershipEpoch == 0,"CFG33 created character is released");
        Guid t1 = Guid.NewGuid(), t2 = Guid.NewGuid();
        string directory = Path.Combine(Path.GetTempPath(),"cfg33-journal-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path1=Path.Combine(directory,"channel1.journal"), path2=Path.Combine(directory,"channel2.journal");
        string crashPath=Path.Combine(directory,"before-ack.journal"), rejectPath=Path.Combine(directory,"wrong-writer.journal");
        try
        {
            // Separate channel adapters, separate physical journals; same SQL character.
            using var writer1 = new WriteBehindPlayerStore(new MySqlPlayerStore(cs),journalPath:path1,journalProducer:ch1);
            using var writer2 = new WriteBehindPlayerStore(new MySqlPlayerStore(cs),journalPath:path2,journalProducer:ch2);
            var raceChar=await characters.CreateCharacterAsync(account,"Cfg33Race",3,5,ct);
            ulong raceId=(raceChar.Character ?? throw new InvalidOperationException("Race character missing.")).CharId;
            var raceReleased=await store.LoadOwnershipAsync(raceId,ct) ?? throw new InvalidOperationException("Race ownership missing.");
            var race=await Task.WhenAll(
                writer1.ReserveDurableOwnershipAsync(raceReleased,Guid.NewGuid(),3000,ct),
                writer2.ReserveDurableOwnershipAsync(raceReleased,Guid.NewGuid(),3000,ct));
            Check(race.Count(x=>x!=null)==1,"CFG33 parallel channel reservations allow only one writer");
            if (race.Count(x=>x!=null)!=1) throw new InvalidOperationException("Reservation race invariant failed.");
            Check(await (race[0]!=null ? writer1 : writer2).ReleaseUndispatchedOwnershipAsync((race[0] ?? race[1])!,ct),
                "CFG33 winning reservation cancelled before dispatch");
            var reservation = await writer1.ReserveDurableOwnershipAsync(released,t1,3000,ct);
            Check(reservation != null && reservation.OwnershipEpoch == 1,"CFG33 channel1 reserves character");
            if (reservation == null) throw new InvalidOperationException("Fixture reservation missing.");
            Check(await writer2.ReserveDurableOwnershipAsync(released,t2,3000,ct) == null,"CFG33 channel2 cannot reserve active transfer");
            var restoring = await writer1.TransitionDurableOwnershipAsync(reservation,PlayerOwnershipPhase.Restoring,3000,ct);
            if (restoring == null) throw new InvalidOperationException("Fixture restore failed.");
            var active = await writer1.TransitionDurableOwnershipAsync(restoring,PlayerOwnershipPhase.Active,3000,ct);
            Check(active != null,"CFG33 channel1 activates ownership");

            var state = new PlayerState { CharId=id, HeroId=3, HasVitals=true, Hp=601, Mp=7,
                ArrivalZone=1, ArrivalX=12.5f, ArrivalY=33.25f, Level=2, OwnershipEpoch=1, SaveRevision=1, Interim=true };
            state.Wallet.Add(new KeyValuePair<uint,uint>(1,5000));
            state.Items.Add(new KeyValuePair<uint,uint>(1001,3));
            var encoded=PlayerJournalRecord.EncodeFenced(state,t1,false,ch1);
            var decoded=PlayerJournalRecord.Decode(encoded);
            Check(decoded.Producer==ch1 && decoded.TransferId==t1 && decoded.RequiresReceipt && !decoded.Release,
                "CFG33 fenced envelope preserves exact producer and transfer");
            Check(PlayerSavePayloadHash.Matches(PlayerSavePayloadHash.Compute(state),PlayerSavePayloadHash.Compute(decoded.State)),
                "CFG33 fenced envelope preserves full payload");
            Check(!PlayerSavePayloadHash.Matches(PlayerJournalRecord.ComputeFencedReceiptHash(state,t1,false,ch1),
                PlayerJournalRecord.ComputeFencedReceiptHash(state,t1,false,ch2)),"CFG33 receipt binds producer");
            Check(!writer1.Enqueue(state) && !await writer1.EnqueueJournalAsync(state,ct),"CFG33 no ordinary save fallback");
            Check(await other.SaveJournaledAsync(Guid.NewGuid(),state,t1,false,true,ch2,ct)==PlayerSaveResult.InvalidOwnership,
                "CFG33 foreign producer journal denied");
            Check(await other.SaveJournaledAsync(Guid.NewGuid(),state,t1,false,true,ct)==PlayerSaveResult.InvalidOwnership,
                "CFG33 unbound legacy journal denied");
            Check(await writer1.EnqueueOwnedAsync(state,t1,false,ct),"CFG33 channel1 journal save committed");
            Check((await other.LoadAsync(id,ct))?.Hp==601,"CFG33 channel1 SQL payload verified");

            // A pending but uncommitted fenced record must not be replayed at startup
            // without an external writer fence, even for a current producer.
            string unconfirmedPath=Path.Combine(directory,"unconfirmed.journal");
            var unconfirmed=PlayerStateCopy.Clone(state); unconfirmed.SaveRevision=2; unconfirmed.Hp=999;
            using (var j=new Core.Util.DurableOperationJournal(unconfirmedPath))
                j.Enqueue(Guid.NewGuid(),PlayerJournalRecord.EncodeFenced(unconfirmed,t1,false,ch1));
            using (var backend=new MySqlPlayerStore(cs))
            {
                bool denied=false;
                try { using var blocked=new WriteBehindPlayerStore(backend,journalPath:unconfirmedPath,journalProducer:ch1); }
                catch (InvalidOperationException) { denied=true; }
                Check(denied,"CFG33 absent receipt blocks startup replay");
            }
            using (var j=new Core.Util.DurableOperationJournal(unconfirmedPath))
                Check(j.PendingCount==1,"CFG33 unconfirmed startup record retained");
            Check((await other.LoadAsync(id,ct))?.Hp==601,"CFG33 startup proof-only did not change SQL");
            var assessment=JournalRecoveryAnalysis.Assess(decoded,new JournalDatabaseEvidence(null,null,null,null,true,null));
            Check(assessment.Status==JournalRecoveryStatus.ProducerProofRequired && !assessment.NoBlockerObserved,
                "CFG33 JournalDoctor requires producer review without exact receipt");
            var evidence=new JournalOperationEvidence(id,PlayerJournalRecord.FencedHashVersion,
                PlayerJournalRecord.ComputeFencedReceiptHash(state,t1,false,ch1));
            Check(JournalRecoveryAnalysis.Assess(decoded,new JournalDatabaseEvidence(evidence,null,null,null,true,null)).HistoricalCommitProven,
                "CFG33 JournalDoctor recognizes exact v2 receipt");
            Check(!JournalRecoveryAnalysis.Assess(decoded,new JournalDatabaseEvidence(evidence with
                { Hash=PlayerJournalRecord.ComputeFencedReceiptHash(state,t1,false,ch2) },null,null,null,true,null)).HistoricalCommitProven,
                "CFG33 JournalDoctor rejects wrong producer receipt");

            // Simulate a committed DB operation whose disk ACK has not yet happened.
            var pending=PlayerStateCopy.Clone(state); pending.SaveRevision=2; pending.Hp=602;
            Guid operation=Guid.NewGuid();
            using (var journal=new Core.Util.DurableOperationJournal(crashPath))
                journal.Enqueue(operation,PlayerJournalRecord.EncodeFenced(pending,t1,false,ch1));
            Check(await store.SaveJournaledAsync(operation,pending,t1,false,true,ch1,ct)==PlayerSaveResult.Applied,
                "CFG33 DB commit before local journal ACK");
            Check(await other.SaveJournaledAsync(operation,pending,t1,false,false,ch2,ct)==PlayerSaveResult.ConflictingVersion,
                "CFG33 same operation different producer proof denied");
            using (var recovery=new WriteBehindPlayerStore(new MySqlPlayerStore(cs),journalPath:crashPath,journalProducer:ch1))
                Check(recovery.JournalDurablePending==0 && !recovery.IsFaulted,"CFG33 same producer recovery resolves exact commit and ACK");
            Check((await other.LoadAsync(id,ct))?.Hp==602,"CFG33 recovery restores exact committed payload");
            // The old operation receipt is cleaned only after ACK; leave a separate historical proof for epoch test.
            Guid historical=Guid.NewGuid();
            Check(await store.SaveJournaledAsync(historical,pending,t1,false,true,ch1,ct)==PlayerSaveResult.DuplicateVersion,
                "CFG33 exact duplicate version has operation evidence");

            var final=PlayerStateCopy.Clone(pending); final.SaveRevision=3; final.Hp=603; final.Interim=false;
            Check(await writer1.FinalizeOwnedAsync(final,t1,3000,ct),"CFG33 channel1 final commit releases ownership");
            Check(await store.HasCommittedFinalAsync(final,t1,ch1,ct) && !await other.HasCommittedFinalAsync(final,t1,ch2,ct),
                "CFG33 final receipt exact producer only");
            var left=await other.LoadOwnershipAsync(id,ct) ?? throw new InvalidOperationException("Fixture final ownership missing.");
            Check(left.Phase==PlayerOwnershipPhase.Released && left.SaveRevision==3,"CFG33 released only after final revision");
            var next=await writer2.ReserveDurableOwnershipAsync(left,t2,3000,ct);
            if (next==null) throw new InvalidOperationException("Fixture channel2 reserve failed.");
            Check(next.OwnershipEpoch==2,"CFG33 channel2 reserves next ownership epoch");
            var restored=await writer2.LoadReservedRestoreAsync(next,ct);
            Check(restored!=null && restored.Hp==603 && restored.SaveRevision==0,"CFG33 channel2 restores committed final payload");
            var restoring2=await writer2.TransitionDurableOwnershipAsync(next,PlayerOwnershipPhase.Restoring,3000,ct);
            if (restoring2==null) throw new InvalidOperationException("Fixture channel2 restore failed.");
            Check(await writer2.TransitionDurableOwnershipAsync(restoring2,PlayerOwnershipPhase.Active,3000,ct)!=null,"CFG33 channel2 activates ownership");
            var newer=PlayerStateCopy.Clone(final); newer.OwnershipEpoch=2; newer.SaveRevision=1; newer.Hp=701; newer.Interim=true;
            Check(await writer2.EnqueueOwnedAsync(newer,t2,false,ct),"CFG33 channel2 journal save committed");
            Check(await other.SaveJournaledAsync(Guid.NewGuid(),final,t1,true,true,ch1,ct)==PlayerSaveResult.InvalidOwnership,
                "CFG33 previous channel cannot overwrite new owner");
            var ch1New=(await store.AdvanceProducerAsync(ch1.ServerId,ch1.InstanceEpoch,Guid.NewGuid(),ct))!;
            Check(ch1New.InstanceEpoch==2 && !await writer1.EnqueueOwnedAsync(final,t1,true,ct),"CFG33 retired writer rejects live enqueue");
            Check(await other.SaveJournaledAsync(historical,pending,t1,false,false,ch1,ct)==PlayerSaveResult.DuplicateOperation,
                "CFG33 retired producer historical commit proof only");
            Check(await other.SaveJournaledAsync(Guid.NewGuid(),pending,t1,false,true,ch1,ct)==PlayerSaveResult.InvalidOwnership,
                "CFG33 stale producer cannot make a new operation");
            Check(await other.SaveJournaledAsync(Guid.NewGuid(),newer,t2,false,true,ch1New,ct)==PlayerSaveResult.InvalidOwnership,
                "CFG33 new generation cannot inherit another channel ownership");

            // Reject foreign and unbound readers without dropping pending evidence.
            using (var journal=new Core.Util.DurableOperationJournal(rejectPath))
                journal.Enqueue(Guid.NewGuid(),encoded);
            foreach (ProducerIdentity? writer in new ProducerIdentity?[] {ch2,null})
            {
                bool denied=false;
                using var backend=new MySqlPlayerStore(cs);
                try { using var unexpected=new WriteBehindPlayerStore(backend,journalPath:rejectPath,journalProducer:writer); }
                catch (InvalidDataException) { denied=true; }
                Check(denied,"CFG33 mismatched journal opener denied");
                using var retained=new Core.Util.DurableOperationJournal(rejectPath);
                Check(retained.PendingCount==1,"CFG33 rejected journal evidence retained");
            }
            Check((await other.LoadAsync(id,ct))?.Hp==701,"CFG33 rejected writes leave latest HP intact");
            var final2=PlayerStateCopy.Clone(newer); final2.Interim=false; final2.SaveRevision=2; final2.Hp=702;
            Check(await writer2.FinalizeOwnedAsync(final2,t2,3000,ct),"CFG33 second channel final commit");
            Check((await other.LoadAsync(id,ct))?.Hp==702,"CFG33 final SQL payload persists");
            Check(await characters.GetCharacterAsync(account,id,ct)!=null,"CFG33 same account can query final character");
            Console.WriteLine("[CFG33] Fenced journal and shared-GameDB character transfer checks executed; storage-level only.");
        }
        finally
        {
            // Preserve fixture evidence on errors, never touch configured runtime journals.
            Console.WriteLine("[CFG33] Journal fixture evidence: "+directory);
            // Retained deliberately, including the negative test journal.
        }
    }

    private static async Task Run(string cs)
    {
        using MySqlDb admin = new MySqlDb(cs, null, new DbMetrics(new Core.Util.MetricRegistry(), 0, null, "t_admin"));
        await using (MySqlConnection c = await admin.OpenAsync(CancellationToken.None))
        {
            string name = (await new MySqlCommand("SELECT DATABASE()", c).ExecuteScalarAsync())?.ToString() ?? "";
            if (name.IndexOf("test", StringComparison.OrdinalIgnoreCase) < 0)
            {
                ++s_fail;
                Console.WriteLine("  FAIL: refusing to run, database '" + name + "' does not look like a test database (name must contain 'test')");
                return;
            }
            if (await Scalar(c, "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE()") != 0)
                throw new InvalidOperationException("Use a new, empty, dedicated test database. Existing objects will not be deleted.");
        }

        // Explicit retry contract: the injected transient error happens after a read.
        using (MySqlDb retryDb = new MySqlDb(cs, new Core.Util.RetryPolicy(maxAttempts: 2, baseDelayMs: 0, maxDelayMs: 0), new DbMetrics(new Core.Util.MetricRegistry(), 0, null, "t_retry")))
        {
            int attempts = 0;
            long value = await retryDb.QueryWithRetryAsync("test.read.retry", async (conn, ct) =>
            {
                long result = await Scalar(conn, "SELECT 1");
                if (++attempts == 1) throw new IOException("Injected transient read failure");
                return result;
            }, CancellationToken.None);
            Check(value == 1 && attempts == 2, "read retries explicitly");
            attempts = 0;
            bool failed = false;
            try
            {
                await retryDb.ExecuteOnceAsync<long>("test.once", async (conn, ct) =>
                {
                    ++attempts;
                    await Scalar(conn, "SELECT 1");
                    throw new IOException("Injected transient failure");
                }, CancellationToken.None);
            }
            catch (IOException) { failed = true; }
            Check(failed && attempts == 1, "execute once does not retry");
        }

        // 실제 스키마 스크립트(001~)를 새 데이터베이스에 적용한다. 002 의 조건부 ALTER(사용자 변수)도 여기서 확인된다.
        string schemaDir = FindSchemaDir();
        int files = Directory.GetFiles(schemaDir, "*.sql").Length;
        Check(await MigrationRunner.MigrateAsync(admin, schemaDir, CancellationToken.None) == files, "real schema scripts apply on a fresh database");
        Check(await MigrationRunner.MigrateAsync(admin, schemaDir, CancellationToken.None) == 0, "real schema scripts are idempotent");

        using MySqlPlayerStore store = new MySqlPlayerStore(cs);
        Guid producer = Guid.NewGuid(), instance = Guid.NewGuid();
        var firstProducer = await store.AdvanceProducerAsync(producer, 0, instance, CancellationToken.None);
        Check(firstProducer != null && firstProducer.InstanceEpoch == 1, "producer provision");
        Check(firstProducer != null && await store.AdvanceProducerAsync(producer, 0, instance, CancellationToken.None) == firstProducer, "producer provision replay");
        using (var registry = new MySqlPlayerStore(cs))
        {
            var rotations = await Task.WhenAll(
                store.AdvanceProducerAsync(producer, 1, Guid.NewGuid(), CancellationToken.None),
                registry.AdvanceProducerAsync(producer, 1, Guid.NewGuid(), CancellationToken.None));
            Check(rotations.Count(x => x != null) == 1, "producer CAS race single winner");
            var current = rotations.First(x => x != null)!;
            Check(await registry.IsCurrentProducerAsync(current, CancellationToken.None), "producer survives store restart");
            Check(firstProducer != null && !await registry.IsCurrentProducerAsync(firstProducer, CancellationToken.None), "old producer no longer current");
            Check(await registry.AdvanceProducerAsync(producer, 1, current.InstanceId, CancellationToken.None) == current, "rotation replay");
            Check(!await registry.IsCurrentProducerAsync(current with { InstanceId = Guid.NewGuid() }, CancellationToken.None), "wrong instance rejected");
        }

        Check(await store.LoadAsync(424242, CancellationToken.None) == null, "unknown character loads as null");

        // 저장 -> 읽기
        PlayerState a = Make(1, 500);
        await store.SaveAsync(a, CancellationToken.None);
        PlayerState? back = await store.LoadAsync(1, CancellationToken.None);
        Check(back != null && back.HeroId == 3 && back.HasVitals && back.Hp == 500 && back.Mp == 7 && back.ArrivalZone == 2 && back.ArrivalX == 12.5f && back.ArrivalY == 33.25f && back.Level == 9 && back.Exp == 120 && back.Rank == 4 && back.Merit == 987654 && back.Equip[0] == 3 && back.Equip[3] == 6 && back.Equip[1] == 0 && back.EquipOwned[0] == ((1 << 1) | (1 << 3)) && back.EquipOwned[3] == 1 << 6, "player row round trip (rank, merit, equipment)");
        Check(back != null && back.Wallet.SequenceEqual(a.Wallet) && back.Skills.SequenceEqual(a.Skills) && back.Items.SequenceEqual(a.Items), "wallet / skills / items round trip");
        Check(back != null && back.Pets.SequenceEqual(a.Pets) && back.EquippedPet == 2, "pets round trip (levels, exp, equipped tier)");
        Check(back != null && back.ShopBuys.SequenceEqual(a.ShopBuys), "shop buys round trip");
        Check(back != null && back.Packages.SequenceEqual(a.Packages), "packages round trip (claimed mask)");
        Check(back != null && back.Mails.Count == 2 && back.Mails[0].MailId == 4 && back.Mails[0].Kind == MailKind.Item && back.Mails[0].Read && back.Mails[0].Title == "점검 보상" && back.Mails[0].Body == "받으세요" && back.Mails[0].ReceivedAt == 1_800_000_000u
            && back.Mails[0].ExpireAt == 1_800_000_000u + 7 * 86400 && back.Mails[0].ClaimedAt == 1_800_000_100u && back.Mails[0].RewardText() == "1001,5;1002,30" && back.Mails[1].Kind == MailKind.Package && back.Mails[1].ClaimedAt == 0 && back.Mails[1].RewardText() == "1;3", "mails round trip (kind, times, claimed time, reward text)");
        const int PlayerStateTableCount = 13; // All state tables, excluding version/receipt metadata.
        Check(store.TablesWritten == PlayerStateTableCount && store.SkippedSaves == 0, "first save writes every table");

        // 그대로 다시 저장 -> DB 에 가지 않는다
        await store.SaveAsync(Make(1, 500), CancellationToken.None);
        Check(store.SkippedSaves == 1 && store.TablesWritten == PlayerStateTableCount, "unchanged save is skipped");

        // hp 만 바뀜 -> players 한 표만 쓴다. 자식 표는 건드리지 않는다는 것을 DB 를 직접 고쳐 둔 값이 남는 것으로 확인한다.
        await using (MySqlConnection c = await admin.OpenAsync(CancellationToken.None))
            await Exec(c, "UPDATE player_currency SET amount = 1 WHERE char_id = 1 AND currency_id = 1");
        await store.SaveAsync(Make(1, 400), CancellationToken.None);
        await using (MySqlConnection c = await admin.OpenAsync(CancellationToken.None))
        {
            Check(store.TablesWritten == PlayerStateTableCount + 1, "hp change writes only the players row (tables written " + store.TablesWritten + ")");
            Check(await Scalar(c, "SELECT hp FROM players WHERE char_id = 1") == 400, "hp was saved");
            Check(await Scalar(c, "SELECT amount FROM player_currency WHERE char_id = 1 AND currency_id = 1") == 1, "unchanged child table was not rewritten");
        }

        // 캐시를 비우면 모두 다시 쓴다(밖에서 고친 값이 덮어써진다)
        store.InvalidateSavedCache();
        await store.SaveAsync(Make(1, 400), CancellationToken.None);
        await using (MySqlConnection c = await admin.OpenAsync(CancellationToken.None))
            Check(await Scalar(c, "SELECT amount FROM player_currency WHERE char_id = 1 AND currency_id = 1") == 5000, "after invalidation everything is rewritten");

        // 가방에서 아이템 제거 -> 가방 표만 갈아 끼운다
        PlayerState b = Make(1, 400);
        b.Items.RemoveAt(1);
        await store.SaveAsync(b, CancellationToken.None);
        await using (MySqlConnection c = await admin.OpenAsync(CancellationToken.None))
            Check(await Scalar(c, "SELECT COUNT(*) FROM player_items WHERE char_id = 1") == 1, "removed item row is gone");

        // 재화를 모두 비움 -> 행이 모두 지워진다
        PlayerState e = Make(1, 400);
        e.Items.RemoveAt(1);
        e.Wallet.Clear();
        await store.SaveAsync(e, CancellationToken.None);
        await using (MySqlConnection c = await admin.OpenAsync(CancellationToken.None))
            Check(await Scalar(c, "SELECT COUNT(*) FROM player_currency WHERE char_id = 1") == 0, "emptied wallet deletes its rows");

        // 배치: 같은 캐릭터가 여럿이면 마지막 것, 여러 명을 한꺼번에
        List<PlayerState> batch = new List<PlayerState>();
        for (ulong id = 100; id < 220; ++id) batch.Add(Make(id, 10));
        batch.Add(Make(100, 77));
        await store.SaveBatchAsync(batch, CancellationToken.None);
        await using (MySqlConnection c = await admin.OpenAsync(CancellationToken.None))
        {
            Check(await Scalar(c, "SELECT COUNT(*) FROM players WHERE char_id >= 100") == 120, "batch of 120 players saved");
            Check(await Scalar(c, "SELECT hp FROM players WHERE char_id = 100") == 77, "duplicate in a batch: the last state wins");
            Check(await Scalar(c, "SELECT COUNT(*) FROM player_items WHERE char_id >= 100") == 240 && await Scalar(c, "SELECT COUNT(*) FROM player_skill WHERE char_id >= 100") == 240, "child rows of the batch saved");
        }

        // 서로 다른 캐릭터를 저장하는 배치 여럿이 동시에 돌아도(키 범위가 이웃) 교착 없이 끝난다(같은 캐릭터를 동시에 저장하는 것은 지원하지 않는다)
        Task[] many = new Task[8];
        for (int i = 0; i < many.Length; ++i)
        {
            int k = i;
            many[i] = Task.Run(async () =>
            {
                List<PlayerState> l = new List<PlayerState>();
                for (ulong id = 1000; id < 1050; ++id) l.Add(Make(id + (ulong)k * 50, 20 + k));
                await store.SaveBatchAsync(l, CancellationToken.None);
            });
        }
        await Task.WhenAll(many);
        await using (MySqlConnection c = await admin.OpenAsync(CancellationToken.None))
            Check(await Scalar(c, "SELECT COUNT(*) FROM players WHERE char_id >= 1000") == 400, "concurrent batches with neighbouring key ranges all complete (players " + await Scalar(c, "SELECT COUNT(*) FROM players WHERE char_id >= 1000") + ")");

        PlayerState newest = Make(42, 900);
        await store.SaveAsync(Make(42, 800), CancellationToken.None);
        for (ulong epoch = 0; epoch < 11; ++epoch)
            Check(await store.TryAcquireOwnershipAsync(42, epoch, 0, CancellationToken.None) == epoch + 1, "ownership issued before versioned save");
        newest.OwnershipEpoch = 11;
        newest.SaveRevision = 3;
        Check(await store.SaveWithResultAsync(newest, CancellationToken.None) == PlayerSaveResult.Applied, "committed save reports applied");
        using MySqlPlayerStore other = new MySqlPlayerStore(cs);
        PlayerState stale = Make(42, 100);
        stale.OwnershipEpoch = 10;
        stale.SaveRevision = 999;
        stale.Wallet.Clear();
        stale.Items.Clear();
        Check(await other.SaveWithResultAsync(stale, CancellationToken.None) == PlayerSaveResult.StaleVersion, "old epoch rejected");
        stale.OwnershipEpoch = 11;
        stale.SaveRevision = 2;
        Check(await other.SaveWithResultAsync(stale, CancellationToken.None) == PlayerSaveResult.StaleVersion, "old revision rejected");
        stale.SaveRevision = 3;
        Check(await other.SaveWithResultAsync(stale, CancellationToken.None) == PlayerSaveResult.ConflictingVersion, "equal version with different payload rejected");
        Check(await other.SaveWithResultAsync(PlayerStateCopy.Clone(newest), CancellationToken.None) == PlayerSaveResult.DuplicateVersion, "equal version with identical payload acknowledged");
        stale.OwnershipEpoch = 99;
        Check(await other.SaveWithResultAsync(stale, CancellationToken.None) == PlayerSaveResult.InvalidOwnership, "unissued epoch rejected");
        bool legacyRejected = false;
        try { await other.SaveAsync(Make(42, 50), CancellationToken.None); }
        catch (InvalidOperationException) { legacyRejected = true; }
        Check(legacyRejected, "void save reports legacy fencing rejection");
        PlayerState? versioned = await other.LoadAsync(42, CancellationToken.None);
        Check(versioned != null && versioned.OwnershipEpoch == 11 && versioned.SaveRevision == 3 && versioned.Hp == 900 && versioned.Wallet.SequenceEqual(newest.Wallet) && versioned.Items.SequenceEqual(newest.Items), "stale, duplicate and legacy saves cannot overwrite versioned state or child rows");
        newest.SaveRevision = 4;
        newest.Hp = 901;
        await other.SaveAsync(newest, CancellationToken.None);
        versioned = await store.LoadAsync(42, CancellationToken.None);
        Check(versioned != null && versioned.SaveRevision == 4 && versioned.Hp == 901, "newer revision persists across store instances");

        ulong?[] claims = await Task.WhenAll(store.TryAcquireOwnershipAsync(42, 11, 4, CancellationToken.None), other.TryAcquireOwnershipAsync(42, 11, 4, CancellationToken.None));
        Check(claims.Count(x => x == 12UL) == 1 && claims.Count(x => x == null) == 1, "only one concurrent ownership claim succeeds");
        newest.SaveRevision = 999;
        newest.Hp = 1;
        bool oldOwnerRejected = false;
        try { await other.SaveAsync(newest, CancellationToken.None); }
        catch (InvalidOperationException) { oldOwnerRejected = true; }
        Check(oldOwnerRejected, "void save reports old owner rejection");
        bool batchRejected = false;
        try { await other.SaveBatchAsync(new[] { newest, Make(9003, 777) }, CancellationToken.None); }
        catch (InvalidOperationException) { batchRejected = true; }
        Check(batchRejected, "mixed batch reports stale owner rejection");
        Check((await store.LoadAsync(9003, CancellationToken.None))?.Hp == 777, "valid row in mixed batch may commit");
        versioned = await store.LoadAsync(42, CancellationToken.None);
        Check(versioned != null && versioned.OwnershipEpoch == 12 && versioned.SaveRevision == 0 && versioned.Hp == 901, "claim fences previous owner without changing payload");
        Check(await store.TryAcquireOwnershipAsync(42, 12, 1, CancellationToken.None) == null, "claim rejects mismatched revision");
        newest.OwnershipEpoch = 12;
        newest.SaveRevision = 1;
        newest.Hp = 902;
        await store.SaveAsync(newest, CancellationToken.None);
        versioned = await other.LoadAsync(42, CancellationToken.None);
        Check(versioned != null && versioned.OwnershipEpoch == 12 && versioned.SaveRevision == 1 && versioned.Hp == 902, "new owner can save");

        await store.SaveAsync(Make(9001, 500), CancellationToken.None);
        Check(await store.BootstrapReleasedAsync(9001, CancellationToken.None), "offline bootstrap");
        Check(!await other.BootstrapReleasedAsync(9001, CancellationToken.None), "duplicate bootstrap rejected");
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        ulong?[] reservations = await Task.WhenAll(store.ReserveAsync(9001, 0, 0, first, CancellationToken.None), other.ReserveAsync(9001, 0, 0, second, CancellationToken.None));
        Check(reservations.Count(x => x == 1UL) == 1, "single durable reservation");
        Guid winner = reservations[0] == 1UL ? first : second;
        Guid loser = reservations[0] == 1UL ? second : first;
        PlayerOwnershipSnapshot? reservation = await other.LoadOwnershipAsync(9001, CancellationToken.None);
        Check(reservation != null && reservation.TransferId == winner && reservation.OwnershipEpoch == 1 && reservation.SaveRevision == 0 && reservation.Phase == PlayerOwnershipPhase.Reserved, "durable reservation lookup");
        Check(await other.ReserveAsync(9001, 0, 0, winner, CancellationToken.None) == 1UL, "same reservation retry");
        Check(await other.ReserveAsync(9001, 0, 0, loser, CancellationToken.None) == null, "different reservation retry rejected");
        Check(!await store.TransitionAsync(9001, 1, 0, loser, PlayerOwnershipPhase.Reserved, PlayerOwnershipPhase.Restoring, CancellationToken.None), "wrong transfer rejected");
        Check(await store.TransitionAsync(9001, 1, 0, winner, PlayerOwnershipPhase.Reserved, PlayerOwnershipPhase.Restoring, CancellationToken.None), "reserved to restoring");
        Check(await other.TransitionAsync(9001, 1, 0, winner, PlayerOwnershipPhase.Reserved, PlayerOwnershipPhase.Restoring, CancellationToken.None), "exact restoring retry");
        Check(!await other.TransitionAsync(9001, 1, 0, loser, PlayerOwnershipPhase.Reserved, PlayerOwnershipPhase.Restoring, CancellationToken.None), "foreign restoring retry rejected");
        Check(await other.ReserveAsync(9001, 0, 0, winner, CancellationToken.None) == null, "exposed reservation cannot be retried");
        Check(await other.TryAcquireOwnershipAsync(9001, 1, 0, CancellationToken.None) == null, "legacy claim blocked");
        Check(await other.SaveWithResultAsync(Make(9001, 1), CancellationToken.None) == PlayerSaveResult.InvalidOwnership, "legacy save blocked");
        CancellationToken ct = CancellationToken.None;
        Check(await store.TransitionAsync(9001, 1, 0, winner, PlayerOwnershipPhase.Restoring, PlayerOwnershipPhase.Active, ct), "activate owner");
        PlayerState owned = Make(9001, 600);
        owned.OwnershipEpoch = 1;
        owned.SaveRevision = 1;
        owned.Interim = true;
        Check(await store.SaveOwnedAsync(owned, loser, false, ct) == PlayerSaveResult.InvalidOwnership, "wrong transfer save rejected");
        Check(await store.SaveOwnedAsync(owned, winner, false, ct) == PlayerSaveResult.Applied, "owned interim saved");
        Check(!await other.TransitionAsync(9001, 1, 0, winner, PlayerOwnershipPhase.Restoring, PlayerOwnershipPhase.Active, ct), "activation retry with stale revision rejected");
        Check(await store.TransitionAsync(9001, 1, 1, winner, PlayerOwnershipPhase.Active, PlayerOwnershipPhase.Releasing, ct), "begin release");
        Check(await other.TransitionAsync(9001, 1, 1, winner, PlayerOwnershipPhase.Active, PlayerOwnershipPhase.Releasing, ct), "exact release transition retry");
        owned.Interim = false;
        Check(await store.SaveOwnedAsync(owned, winner, true, ct) == PlayerSaveResult.StaleVersion, "final must advance revision");
        owned.SaveRevision = 2;
        owned.Hp = 700;
        Check(await store.SaveOwnedAsync(owned, winner, true, ct) == PlayerSaveResult.Applied, "atomic final release");
        Check(await other.SaveOwnedAsync(owned, winner, true, ct) == PlayerSaveResult.DuplicateVersion, "final retry");
        using (var restarted = new MySqlPlayerStore(cs))
        {
            Check(await restarted.HasCommittedFinalAsync(owned, winner, ct), "receipt survives store restart");
            Check(await restarted.SaveOwnedAsync(owned, winner, true, ct) == PlayerSaveResult.DuplicateVersion, "restart exact retry");
            PlayerState changed = PlayerStateCopy.Clone(owned);
            changed.Hp++;
            Check(!await restarted.HasCommittedFinalAsync(changed, winner, ct), "changed payload receipt rejected");
            Check(await restarted.SaveOwnedAsync(changed, winner, true, ct) == PlayerSaveResult.InvalidOwnership, "changed payload retry rejected");
            Check(!await restarted.HasCommittedFinalAsync(owned, loser, ct), "wrong transfer receipt rejected");
        }
        PlayerState? finalState = await other.LoadAsync(9001, ct);
        Check(finalState != null && finalState.Hp == 700 && finalState.SaveRevision == 2, "final payload committed");
        Check(await other.ReserveAsync(9001, 1, 2, Guid.NewGuid(), ct) == 2UL, "released owner can reserve next epoch");
        Check(await store.SaveOwnedAsync(owned, winner, true, ct) == PlayerSaveResult.InvalidOwnership, "old final fenced");
        Check(await other.HasCommittedFinalAsync(owned, winner, ct), "historical receipt remains after next epoch");

        await store.SaveAsync(Make(9002, 500), ct);
        Check(await store.BootstrapReleasedAsync(9002, ct), "fenced bootstrap");
        var producerA = (await store.AdvanceProducerAsync(Guid.NewGuid(), 0, Guid.NewGuid(), ct))!;
        Guid fencedTransfer = Guid.NewGuid();
        Check(await store.ReserveAsync(9002, 0, 0, fencedTransfer, producerA, ct) == 1UL, "fenced reserve");
        Check(!await other.TransitionAsync(9002, 1, 0, fencedTransfer, PlayerOwnershipPhase.Reserved, PlayerOwnershipPhase.Restoring, ct), "legacy transition blocked");
        Check(await store.TransitionAsync(9002, 1, 0, fencedTransfer, PlayerOwnershipPhase.Reserved, PlayerOwnershipPhase.Restoring, producerA, ct), "fenced restore");
        Check(await store.TransitionAsync(9002, 1, 0, fencedTransfer, PlayerOwnershipPhase.Restoring, PlayerOwnershipPhase.Active, producerA, ct), "fenced activate");
        var fenced = Make(9002, 600);
        fenced.OwnershipEpoch = 1; fenced.SaveRevision = 1; fenced.Interim = true;
        Check(await store.SaveOwnedAsync(fenced, fencedTransfer, false, ct) == PlayerSaveResult.InvalidOwnership, "legacy owned save blocked");
        Check(await store.SaveOwnedAsync(fenced, fencedTransfer, false, producerA, ct) == PlayerSaveResult.Applied, "current producer save");
        var producerB = (await other.AdvanceProducerAsync(producerA.ServerId, 1, Guid.NewGuid(), ct))!;
        fenced.SaveRevision = 2; fenced.Hp = 999;
        Check(await store.SaveOwnedAsync(fenced, fencedTransfer, false, producerA, ct) == PlayerSaveResult.InvalidOwnership, "stale producer blocked");
        Check(await other.SaveOwnedAsync(fenced, fencedTransfer, false, producerB, ct) == PlayerSaveResult.InvalidOwnership, "new producer cannot inherit active ownership");
        Check((await other.LoadAsync(9002, ct))?.Hp == 600, "fenced payload unchanged");

        // A journal write has no legacy fingerprint entry. Both payload and receipt
        // must survive a separate store instance, including proof-only replay.
        var journalState = Make(9003, 812);
        Guid operation = Guid.NewGuid();
        Check(await store.SaveJournaledAsync(operation, journalState, Guid.Empty, false, true, ct) == PlayerSaveResult.Applied, "journal payload applied");
        using (var journalRestart = new MySqlPlayerStore(cs))
        {
            var persisted = await journalRestart.LoadAsync(9003, ct);
            Check(persisted != null && persisted.Hp == 812 && persisted.Wallet.SequenceEqual(journalState.Wallet), "journal payload and child rows persisted");
            Check(await journalRestart.SaveJournaledAsync(operation, journalState, Guid.Empty, false, false, ct) == PlayerSaveResult.DuplicateOperation, "journal proof survives restart");
            var changedJournal = PlayerStateCopy.Clone(journalState);
            changedJournal.Hp++;
            Check(await journalRestart.SaveJournaledAsync(operation, changedJournal, Guid.Empty, false, true, ct) == PlayerSaveResult.ConflictingVersion, "journal operation collision rejected");
            Check((await journalRestart.LoadAsync(9003, ct))?.Hp == 812, "journal collision cannot change payload");
        }

        // Run the new destructive fixture only in the exact disposable Compose DB.
        var fixtureSettings = new MySqlConnectionStringBuilder(cs);
        if (fixtureSettings.Server == "127.0.0.1" && fixtureSettings.Port == 23306 &&
            fixtureSettings.UserID == "recovery_test" && fixtureSettings.Database == "mmorpg_recovery_test_local")
            await VerifyFencedChannelJournalAsync(cs,admin,store,other,ct);
        else
            Console.WriteLine("[CFG33] Exact disposable Compose fixture not selected; new journal scenario skipped.");

        // Keep the dedicated database for inspection. A subsequent run requires a fresh database.
    }
}
