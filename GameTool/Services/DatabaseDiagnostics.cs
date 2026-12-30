using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
#if GAMETOOL_MYSQL
using MySqlConnector;
#endif

namespace Game.Tool;

/// <summary>Fixed read-only SQL and TCP diagnostics. No persistent credentials or arbitrary query execution.</summary>
internal static class DatabaseDiagnostics
{
    internal sealed record Row(string Group,string Metric,string State,string Value);
    internal sealed record MySqlOptions(string Host,int Port,string User,string Password,string Database,string TlsMode)
    {
        public override string ToString() => "MySQL connection options (credentials omitted)";
    }
    internal static bool IsLoopback(string host) => host.Equals("localhost",StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(host,out var address) && IPAddress.IsLoopback(address);
    internal static bool MySqlAvailable =>
#if GAMETOOL_MYSQL
        true;
#else
        false;
#endif
    internal static async Task<Row> TcpAsync(string engine,string host,int port,CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(host)||port is <1 or >65535)throw new InvalidDataException("호스트/포트를 확인하세요.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var client=new TcpClient();var sw=Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(host,port,timeout.Token);
            return new(engine,"TCP","통과",$"{sw.Elapsed.TotalMilliseconds:F1} ms (DB 인증 미검증)");
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested){return new(engine,"TCP","조회 불가","연결 시간 초과");}
        catch(SocketException ex){return new(engine,"TCP","조회 불가",ex.SocketErrorCode.ToString());}
    }
    internal static async Task<Row[]> QueryMySqlAsync(MySqlOptions options,CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(options.Host)||options.Port is <1 or >65535||string.IsNullOrWhiteSpace(options.User))throw new InvalidDataException("호스트/포트/사용자 계정을 입력하세요.");
        if(!IsLoopback(options.Host)&&options.TlsMode!="VerifyFull")throw new InvalidDataException("원격 MySQL은 VerifyFull TLS만 허용합니다.");
#if GAMETOOL_MYSQL
        var result=new List<Row>();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));var ct=timeout.Token;
        var ssl=options.TlsMode switch {"VerifyFull"=>MySqlSslMode.VerifyFull,"Required"=>MySqlSslMode.Required,"None"=>MySqlSslMode.None,_=>throw new InvalidDataException("TLS 모드 오류")};
        var settings=new MySqlConnectionStringBuilder
        {
            Server=options.Host.Equals("localhost",StringComparison.OrdinalIgnoreCase)&&ssl!=MySqlSslMode.VerifyFull?"127.0.0.1":options.Host,
            Port=(uint)options.Port,UserID=options.User,Password=options.Password,Database=options.Database,
            SslMode=ssl,Pooling=false,ConnectionTimeout=4,DefaultCommandTimeout=4,AllowPublicKeyRetrieval=false,PersistSecurityInfo=false
        };
        await using var conn=new MySqlConnection(settings.ConnectionString);
        try
        {
            var sw=Stopwatch.StartNew();await conn.OpenAsync(ct);
            result.Add(new("MySQL","인증/연결","통과",$"{sw.Elapsed.TotalMilliseconds:F1} ms"));
        }
        catch(MySqlException ex){ct.ThrowIfCancellationRequested();return new[]{new Row("MySQL","인증/연결","조회 불가","MySQL 오류 번호 "+ex.Number+" (계정/권한/TLS/연결 확인)")};}
        async Task Query(string group,string sql,string[] metrics,bool schema=false)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var cmd=conn.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=4;
                if(schema)cmd.Parameters.AddWithValue("@schema",options.Database);
                await using var reader=await cmd.ExecuteReaderAsync(ct);
                if(metrics.Length>0)
                {
                    if(await reader.ReadAsync(ct))
                        for(int i=0;i<metrics.Length;i++)result.Add(new(group,metrics[i],"관측",reader.IsDBNull(i)?"—":Convert.ToString(reader.GetValue(i),CultureInfo.InvariantCulture)??"—"));
                    else result.Add(new(group,"결과","미확인","—"));
                }
                else
                {
                    while(await reader.ReadAsync(ct))
                        result.Add(new(group,reader.GetString(0),"관측",Convert.ToString(reader.GetValue(1),CultureInfo.InvariantCulture)??"—"));
                }
            }
            catch(MySqlException ex){ct.ThrowIfCancellationRequested();result.Add(new(group,"조회","조회 불가","MySQL 오류 번호 "+ex.Number));}
        }
        await Query("MySQL","SELECT VERSION(), DATABASE()",new[]{"버전","선택 DB"});
        await Query("MySQL TLS","SHOW SESSION STATUS WHERE Variable_name IN ('Ssl_cipher','Ssl_version')",Array.Empty<string>());
        await Query("MySQL 상태","SHOW GLOBAL STATUS WHERE Variable_name IN ('Uptime','Threads_connected','Threads_running','Connections','Aborted_connects','Questions','Slow_queries','Innodb_buffer_pool_reads','Innodb_buffer_pool_read_requests')",Array.Empty<string>());
        await Query("MySQL 설정","SHOW GLOBAL VARIABLES WHERE Variable_name IN ('max_connections','innodb_buffer_pool_size','read_only','super_read_only')",Array.Empty<string>());
        if(!string.IsNullOrWhiteSpace(options.Database))
            await Query("MySQL 스키마","SELECT COUNT(*), COALESCE(SUM(DATA_LENGTH+INDEX_LENGTH),0) FROM information_schema.TABLES WHERE TABLE_SCHEMA=@schema AND TABLE_TYPE='BASE TABLE'",new[]{"접근 가능한 테이블 수","추정 데이터+인덱스 bytes"},true);
        return result.ToArray();
#else
        await Task.CompletedTask;
        return new[]{new Row("MySQL","SQL 진단","미지원","SharedPackages.props의 CoreMySqlConnectorVersion이 없거나 SkipMySql=true로 빌드되었습니다. TCP 점검은 사용 가능합니다.")};
#endif
    }
}
