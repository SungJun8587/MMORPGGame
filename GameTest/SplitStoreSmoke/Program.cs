using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;
using System.Threading;
using System.Threading.Tasks;

var identity = new InMemoryAccountStore();
var group1 = new InMemoryAccountStore();
var group2 = new InMemoryAccountStore();
var signer = new AuthTokenSigner("local-test-only-secret-0123456789abcdefgh");
var account = new AccountService(identity, null, signer);
var g1 = new AccountService(null, group1, signer);
var g2 = new AccountService(null, group2, signer);
int passed = 0;
void Check(bool value, string test)
{
    if (!value) throw new Exception("FAIL: " + test);
    passed++;
    Console.WriteLine("PASS: " + test);
}

var registered = await account.RegisterAsync("testuser", "Test-Password-123", "local");
Check(registered.Result == AccountResult.Ok && registered.AccountId != 0, "identity registers");
var auth = await account.LoginAsync("testuser", "Test-Password-123", "local");
Check(auth.Result == AccountResult.Ok && auth.AccountId == registered.AccountId, "identity verifies credentials");
Check((await account.ListCharactersAsync(auth.AccountId)).Result == AccountResult.Disabled, "identity service cannot list characters");
Check((await account.CreateCharacterAsync(auth.AccountId, "Hero", 1)).Result == AccountResult.Disabled, "identity service cannot create characters");
Check((await g1.RegisterAsync("blocked", "Test-Password-123", "local")).Result == AccountResult.Disabled, "group service cannot register");
Check((await g1.LoginAsync("testuser", "Test-Password-123", "local")).Result == AccountResult.Disabled, "group service cannot login");
Check((await g1.TokenLoginAsync(auth.Token, "local")).Result == AccountResult.Disabled, "group service cannot verify central token");
Check((await g1.ListCharactersAsync(0)).Result == AccountResult.NotAuthenticated, "zero account cannot list");
Check((await g1.CreateCharacterAsync(0, "Hero", 1)).Result == AccountResult.NotAuthenticated, "zero account cannot create");
// In-memory legacy test repository requires its own seeded accounts. The SQL group store uses authenticated IDs and its character gate instead.
var id1 = await group1.CreateAccountAsync("localfixture", "fixture", CancellationToken.None);
var id2 = await group2.CreateAccountAsync("localfixture", "fixture", CancellationToken.None);
Check(id1 == auth.AccountId && id2 == auth.AccountId, "fixture mirrors central ID");
var created = await g1.CreateCharacterAsync(auth.AccountId, "Hero", 1);
Check(created.Result == AccountResult.Ok && created.Character != null, "group1 character creation");
Check((await g2.ListCharactersAsync(auth.AccountId)).Chars.Count == 0, "groups independent");
Check(await g1.GetCharacterAsync(auth.AccountId + 1, created.Character!.CharId) == null, "foreign character cannot load");
Check((await account.LoginAsync("testuser", "Wrong-Password-123", "local")).Result == AccountResult.BadCredentials, "wrong password rejected");
Check((await account.TokenLoginAsync(auth.Token, "local")).Result == AccountResult.Ok, "central token accepted");
var second = await g2.CreateCharacterAsync(auth.AccountId, "Hero", 1);
Check(second.Result == AccountResult.Ok && second.Character != null, "same character name allowed in separate group");
Check((await g1.CreateCharacterAsync(auth.AccountId, "Hero", 1)).Result == AccountResult.CharNameTaken, "duplicate name rejected within group");
var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => g1.CreateCharacterAsync(auth.AccountId, $"Hero{i}", 1)));
Check(attempts.Count(x => x.Result == AccountResult.Ok) == 4, "group1 character limit under parallel requests");
Check((await g1.ListCharactersAsync(auth.AccountId)).Chars.Count == 5, "group1 final count");
Check((await g2.ListCharactersAsync(auth.AccountId)).Chars.Count == 1, "group2 unaffected");
Console.WriteLine($"{passed} in-memory service checks passed. No live database writes performed.");
