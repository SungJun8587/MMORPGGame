using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using GameViewer.Core.Protocol;

namespace GameViewer.Core
{
    public sealed partial class ViewerSession
    {
        private static readonly HttpClient CentralHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 16384 };
        private bool CentralAccountEnabled => !string.IsNullOrEmpty(Config.AccountOrigin);
        private CancellationTokenSource _centralCancellation;
        private Task<CentralReply> _centralTask;
        private sealed class CentralReply
        {
            public CentralReply() { }
            public AccountResult Result { get; set; } = AccountResult.ServerError;
            public ulong AccountId { get; set; }
            public string Token { get; set; }
            public uint ExpiresInSec { get; set; }
            public string Ticket { get; set; }
        }
        private void CancelCentralAuth()
        {
            _centralCancellation?.Cancel(); _centralCancellation?.Dispose();
            _centralCancellation = null; _centralTask = null;
        }
        private void StartCentralAuth(string operation, string name, string password, string token)
        {
            CancelCentralAuth();
            AccountBusy = true; SetAccountMessage("중앙 계정 인증 중...", false);
            _centralCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            _centralTask = RequestCentralAsync(Config.AccountOrigin, Config.AccountGroupId, Config.AccountChannelId, operation, name, password, token, _centralCancellation.Token);
        }
        private static async Task<CentralReply> RequestCentralAsync(string origin, int group, int channel, string operation, string name, string password, string token, CancellationToken ct)
        {
            try
            {
                async Task<CentralReply> Send(string op)
                {
                    using var response = await CentralHttp.PostAsJsonAsync(origin.TrimEnd('/') + "/auth/" + op, new { Name = name, Password = password, Token = token, RemoteKey = "", GroupId = group, ChannelId = channel }, ct).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadFromJsonAsync<CentralReply>(cancellationToken: ct).ConfigureAwait(false) ?? new CentralReply();
                }
                var result = await Send(operation).ConfigureAwait(false);
                if (operation == "register" && result.Result == AccountResult.Ok) result = await Send("login").ConfigureAwait(false);
                return result;
            }
            catch (Exception) { return new CentralReply { Result = AccountResult.ServerError }; }
        }
        private void PollCentralAuth()
        {
            if (_centralTask == null || !_centralTask.IsCompleted) return;
            var result = _centralTask.GetAwaiter().GetResult();
            CancelCentralAuth();
            if (State != SessionState.Authenticating || !Net.Connected) return;
            if (result.Result != AccountResult.Ok)
            {
                AccountBusy = false;
                if (result.Result == AccountResult.InvalidToken || result.Result == AccountResult.TokenExpired) { _token = ""; _selectedChar = 0; LoginForgotten?.Invoke(); }
                SetAccountMessage(AccountText.Describe(result.Result), true); return;
            }
            if (result.AccountId == 0 || result.Ticket == null || result.Ticket.Length != 71 || !result.Ticket.StartsWith("ticket:", StringComparison.Ordinal) || !Net.Send(AccountBuild.TokenLogin(result.Ticket)))
            { AccountBusy = false; SetAccountMessage("Gateway 티켓 인증 요청 실패", true); return; }
            if (!string.IsNullOrEmpty(result.Token)) { _token = result.Token; TokenIssued?.Invoke(_token, result.ExpiresInSec); }
        }
    }
}
