//***************************************************************************
// ViewerConfig.cs : 뷰어 실행 옵션. BotClient 와 같은 방식 — JSON 파일(--config) + 명령행(명령행이 우선).
//***************************************************************************
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameViewer.Core.Net;
using GameViewer.Core.Config;
using CommandLine = global::Core.Util.CommandLine;
using ConfigLoader = global::Core.Util.ConfigLoader;

namespace GameViewer.Core
{
    // Read/write profile fields only; engine startup fields are not persisted here.
    public class ViewerProfile
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Logging;
        public string Host = "127.0.0.1";
        public int Port = 7000;
        public ulong CharId = 900001;       // 봇(100000+)과 겹치지 않는 값. 몬스터 전용 대역(최상위 비트)은 쓰지 말 것
        public bool MultiInstance = true;   // 같은 PC에서 여러 개를 띄울 수 있게, 실행할 때마다 CharId 에 빈 슬롯 번호를 더한다(첫 창은 CharId 그대로)
        [JsonIgnore] public int Slot = 0;                // 이 실행이 차지한 슬롯 번호(0부터). 실행 중에 정해지며 설정 파일에는 저장하지 않는다
        public bool UseAccount = false;     // true 면 계정 로그인 -> 캐릭터 선택 흐름으로 접속한다(서버의 RequireAccountAuth 와 짝). 꺼 두면 CharId 로 바로 로그인한다
        [JsonIgnore] public string AccountName = "";        // 명령행(--user/--password)으로 준 계정. 있으면 로그인 화면을 건너뛴다. 비밀번호는 설정 파일에 저장하지 않는다
        [JsonIgnore] public string AccountPassword = "";
        public uint ZoneId = 1;
        public uint HeroId = 1;             // 0 = 서버 기본 영웅
        public string AccountOrigin = ""; // HTTPS central authentication; empty preserves legacy mode
        public int AccountGroupId = 1, AccountChannelId = 1;
        public string GatewayDiscoveryOrigin = "";
        public string GatewayDiscoveryWorld = "";
        public string PublicDataVersion = ""; // populated only after local client manifest verification
        public string DataDir = "GameData"; // XlsxConverter 출력(Hero/Monster/Skill/Status/HeroSkill/Block/Spawn .json) 폴더
        public bool AdminTool = false;      // 관리(치트) 창을 독에 보인다. 서버의 AdminCommands 도 켜져 있어야 동작한다(Config/GameViewer.json 의 "AdminTool": true, 또는 --admin)
        public bool Auto = true;            // 입장하면 자동 전투(기본 켬. 끄려면 Config/GameViewer.json 의 "Auto": false)
        public bool SkipHeroSelect = false; // true 면 시작 화면의 영웅 선택을 건너뛰고 HeroId 로 바로 접속한다
        public int ConnectTimeoutMs = 3000;
        public int MoveIntervalMs = 120;    // 이동 요청 최소 간격
        [JsonIgnore] public bool HostPortExplicit = false;   // 명령행으로 --host/--port 를 줬는가(그러면 마지막으로 고른 서버를 쓰지 않는다)
        public List<ServerEntry> Servers = new List<ServerEntry>();     // 시작 화면에서 고를 서버 목록(비어 있으면 Host:Port 하나)

    }

    // Legacy input DTO: accepts old engine fields explicitly without writing them back.
    public sealed class LegacyViewerProfile : ViewerProfile
    {
        public string Renderer;
        public double? PixelsPerUnit;
        public double? EntityScale;
        public int? WindowWidth;
        public int? WindowHeight;
    }

    public sealed class ViewerConfig : ViewerProfile
    {
        // Per-process effective startup values. EngineConfig is the persistent owner.
        [JsonIgnore] public string Renderer = GraphicsSettings.DefaultRenderer;
        [JsonIgnore] public double PixelsPerUnit = CameraSettings.DefaultPixelsPerUnit;
        [JsonIgnore] public double EntityScale = GraphicsSettings.DefaultEntityScale;
        [JsonIgnore] public int WindowWidth = DisplaySettings.DefaultWindowWidth;
        [JsonIgnore] public int WindowHeight = DisplaySettings.DefaultWindowHeight;

        private void ApplyEngineStartup()
        {
            var e = EngineConfig.Current;
            Renderer = e.Graphics.Renderer;
            EntityScale = e.Graphics.EntityScale;
            PixelsPerUnit = e.Camera.PixelsPerUnit;
            WindowWidth = e.Display.WindowWidth;
            WindowHeight = e.Display.WindowHeight;
        }

        /// <summary>시작 화면의 서버 목록. 설정의 목록에 지금 Host:Port 가 없으면(명령행으로 지정) "직접 지정" 으로 끝에 덧붙인다. 목록이 비면 Host:Port 하나.</summary>
        public List<ServerEntry> ServerEntries()
        {
            if (!string.IsNullOrEmpty(AccountOrigin)) return new List<ServerEntry> { new ServerEntry("Group " + AccountGroupId + " / Channel " + AccountChannelId, Host, Port) };
            List<ServerEntry> l = new List<ServerEntry>(Servers);
            bool has = false;
            for (int i = 0; i < l.Count; ++i) if (l[i].Host == Host && l[i].Port == Port) has = true;
            if (!has) l.Add(new ServerEntry(l.Count == 0 ? "기본 서버" : "직접 지정", Host, Port));
            return l;
        }

        public const string Usage =
@"GameViewer.App.exe [옵션...]
  --config <file>       JSON 설정 파일을 읽음 (기본 Config/GameViewer.json, 명령행 옵션이 우선)
  --dump-config <file>  기본값 설정 파일 템플릿을 저장하고 종료
  --host <addr>         Gateway 클라이언트 포트 주소 (기본 127.0.0.1)
  --port <n>            Gateway 클라이언트 포트 (기본 7000)
  --char-id <n>         캐릭터 ID (기본 900001). 지정하면 이 값 그대로 쓴다(다중 실행 번호를 더하지 않음)
  --single              다중 실행 번호를 더하지 않고 설정의 CharId 를 그대로 쓴다
  --zone <id>           입장할 존 ID (기본 1)
  --hero <id>           영웅 ID, 0=서버 기본 영웅 (기본 1)
  --data <dir>          GameData JSON 폴더 (기본 GameData)
  --auto                입장하자마자 자동 전투(기본값)
  --no-auto             자동 전투 없이 시작
  --account             계정 로그인 화면을 거쳐 접속(캐릭터 목록/만들기). 서버가 RequireAccountAuth 면 필요
  --user <name>         계정 이름(--account 포함). 로그인 화면에 미리 채운다
  --password <pw>       계정 비밀번호. --user 와 함께 주면 로그인 화면 없이 바로 로그인한다
  --admin               관리(치트) 창을 독에 보인다(서버 AdminCommands 도 켜져 있어야 함)
  --skip-select         시작 화면의 영웅 선택을 건너뛰고 --hero 영웅으로 바로 시작
  --scale <n>           실행 중 기본 화면 배율 px/unit (EngineSettings.Camera.PixelsPerUnit 덮어쓰기)
  --renderer <gdi|skia> 실행 중 렌더러 (skia 는 UseSkia 빌드에서만)
  --entity-scale <n>    실행 중 영웅/몬스터 스프라이트 배율 (0.5..3)
  --width <n> --height <n>   실행 중 창 크기 (EngineSettings.Display 덮어쓰기)
  --help                도움말";

        /// <summary>args 를 해석한다. 오류면 null 과 메시지, 도움말/덤프면 exitNow=true.</summary>
        public static ViewerConfig FromArgs(string[] args, out string error, out bool exitNow)
        {
            error = null; exitNow = false;
            ViewerConfig c = new ViewerConfig();
            CommandLine cl = new CommandLine(args, new string[] { "auto", "no-auto", "skip-select", "admin", "single", "help", "h" });

            if (cl.Has("help") || cl.Has("h") || System.Linq.Enumerable.Contains(cl.Positional, "/?")) { Console.WriteLine(Usage); exitNow = true; return c; }
            foreach (string p in cl.Positional) { error = "unknown option: " + p; return null; }

            // 1) --config 먼저 적용, 2) 나머지 옵션이 덮어씀
            if (cl.Has("config"))
            {
                string file = cl.GetString("config");
                if (file == null) { error = "--config needs a file"; return null; }
                string e = c.LoadJson(ResolveProfilePath(file));
                if (e != null) { error = e; return null; }
            }

            if (cl.Has("dump-config"))
            {
                string file = cl.GetString("dump-config");
                if (file == null) { error = "--dump-config needs a file"; return null; }
                File.WriteAllText(file, new ViewerConfig().ToJson(), new UTF8Encoding(true));
                Console.WriteLine("saved: " + file); exitNow = true; return c;
            }

            // 기본 설정은 실행 파일의 Config 폴더에만 둔다.
            // --config를 명시한 경우 그 파일을 우선하고, 도움말/덤프는 위에서 종료한다.
            if (!cl.Has("config"))
            {
                string defaultProfile = Path.Combine(AppContext.BaseDirectory, "Config", "GameViewer.json");
                if (File.Exists(defaultProfile))
                {
                    string e = c.LoadJson(defaultProfile);
                    if (e != null) { error = e; return null; }
                }
            }

            // Engine snapshot first; explicit CLI overrides below affect only this process.
            c.ApplyEngineStartup();

            try
            {
                if (cl.GetBool("auto")) c.Auto = true;
                if (cl.GetBool("no-auto")) c.Auto = false;
                if (cl.GetBool("skip-select")) c.SkipHeroSelect = true;
                if (cl.GetBool("single")) c.MultiInstance = false;
                if (cl.GetBool("account")) c.UseAccount = true;
                if (cl.GetBool("admin")) c.AdminTool = true;
            }
            catch (FormatException e) { error = e.Message; return null; }

            long n; double d; string v;
            if (cl.Has("host")) { if (!Text(cl, "host", out v, ref error)) return null; c.Host = v; c.HostPortExplicit = true; }
            if (cl.Has("data")) { if (!Text(cl, "data", out v, ref error)) return null; c.DataDir = v; }
            if (cl.Has("port")) { if (!Num(cl, "port", 1, 65535, out n, ref error)) return null; c.Port = (int)n; c.HostPortExplicit = true; }
            if (cl.Has("zone")) { if (!Num(cl, "zone", 1, int.MaxValue, out n, ref error)) return null; c.ZoneId = (uint)n; }
            if (cl.Has("hero")) { if (!Num(cl, "hero", 0, int.MaxValue, out n, ref error)) return null; c.HeroId = (uint)n; }
            if (cl.Has("char-id")) { if (!Num(cl, "char-id", 1, long.MaxValue, out n, ref error)) return null; c.CharId = (ulong)n; c.MultiInstance = false; }
            if (cl.Has("user")) { if (!Text(cl, "user", out v, ref error)) return null; c.AccountName = v; c.UseAccount = true; }
            if (cl.Has("password")) { if (!Text(cl, "password", out v, ref error)) return null; c.AccountPassword = v; }
            if (cl.Has("width")) { if (!Num(cl, "width", 320, 8192, out n, ref error)) return null; c.WindowWidth = (int)n; }
            if (cl.Has("height")) { if (!Num(cl, "height", 240, 8192, out n, ref error)) return null; c.WindowHeight = (int)n; }
            if (cl.Has("scale"))
            {
                string sv = cl.GetString("scale");
                if (sv == null || !double.TryParse(sv, NumberStyles.Float, CultureInfo.InvariantCulture, out d) || !double.IsFinite(d) || d < 2 || d > 80)
                { error = "--scale must be 2..80"; return null; }
                c.PixelsPerUnit = d;
            }

            if (cl.Has("entity-scale"))
            {
                string sv = cl.GetString("entity-scale");
                if (sv == null || !double.TryParse(sv, NumberStyles.Float, CultureInfo.InvariantCulture, out d) || !double.IsFinite(d) || d < .5 || d > 3)
                { error = "--entity-scale must be 0.5..3"; return null; }
                c.EntityScale = d;
            }

            if (cl.Has("renderer"))
            {
                if (!Text(cl, "renderer", out v, ref error)) return null;
                v = v.ToLowerInvariant();
                if (v != "gdi" && v != "skia") { error = "--renderer must be gdi or skia"; return null; }
                c.Renderer = v;
            }

            if (!string.IsNullOrEmpty(c.AccountOrigin) && (!c.UseAccount || c.AccountGroupId <= 0 || c.AccountChannelId <= 0 || !Uri.TryCreate(c.AccountOrigin, UriKind.Absolute, out Uri authUri) || authUri.Scheme != "https" || authUri.UserInfo.Length != 0 || authUri.AbsolutePath != "/" || authUri.Query.Length != 0 || authUri.Fragment.Length != 0 || !string.IsNullOrEmpty(c.GatewayDiscoveryOrigin)))
            { error = "Central authentication requires HTTPS origin, UseAccount, positive group/channel and a fixed Gateway route."; return null; }
            foreach (string u in cl.Unknown()) { error = "unknown option: " + (u.Length == 1 ? "-" : "--") + u; return null; }
            return c;
        }

        // 기존 바로가기의 --config GameViewer.Direct.json 등도 이동 후 계속 동작한다.
        // 명시한 실제 파일 경로가 존재하면 기존 의미를 유지하고, 없는 경우 두 표준 이름만
        // 실행 폴더 Config에서 찾는다. 임의의 사용자 설정 경로로 대체하지 않는다.
        private static string ResolveProfilePath(string path)
        {
            if (File.Exists(path) || Path.IsPathRooted(path)) return path;
            string normalized = path.Replace('\\', '/');
            foreach (string profile in new[] { "GameViewer.json", "GameViewer.Direct.json" })
            {
                if (string.Equals(normalized, profile, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(normalized, "Config/" + profile, StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(AppContext.BaseDirectory, "Config", profile);
            }
            return path;
        }

        private static bool Text(CommandLine cl, string name, out string value, ref string error)
        {
            value = cl.GetString(name);
            if (value == null) { error = "--" + name + " needs a value"; return false; }
            return true;
        }

        private static bool Num(CommandLine cl, string name, long min, long max, out long n, ref string error)
        {
            n = 0;
            string v = cl.GetString(name);
            if (v == null || !long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n < min || n > max)
            { error = "--" + name + " must be " + min + ".." + max; return false; }
            return true;
        }

        /// <summary>JSON 파일(주석/후행 쉼표 허용, 알 수 없는 키는 오류)을 읽어 필드를 채운다. 오류면 메시지, 정상이면 null. 파일에 없는 키는 기본값이다.</summary>
        public string LoadJson(string path)
        {
            try
            {
                LegacyViewerProfile f = ConfigLoader.Load<LegacyViewerProfile>(path);
                List<ServerEntry> servers = f.Servers ?? new List<ServerEntry>();
                foreach (ServerEntry e in servers)
                    if (e == null || string.IsNullOrEmpty(e.Host) || e.Port < 1 || e.Port > 65535) return path + ": Servers entry needs Host and Port 1..65535";
                foreach (ServerEntry e in servers) if (string.IsNullOrEmpty(e.Name)) e.Name = e.Host + ":" + e.Port;
                if (string.IsNullOrEmpty(f.Host)) return path + ": Host is empty";
                if (f.Port < 1 || f.Port > 65535) return path + ": Port out of range";
                string legacyError = EngineConfig.AdoptLegacyStartup(f.Renderer, f.PixelsPerUnit, f.EntityScale, f.WindowWidth, f.WindowHeight);
                if (legacyError != null) return path + ": " + legacyError;
                ApplyEngineStartup();

                AccountOrigin = f.AccountOrigin ?? ""; AccountGroupId = f.AccountGroupId; AccountChannelId = f.AccountChannelId;
                GatewayDiscoveryOrigin = f.GatewayDiscoveryOrigin ?? ""; GatewayDiscoveryWorld = f.GatewayDiscoveryWorld ?? "";
                Logging = f.Logging;
                if (Logging.ValueKind != JsonValueKind.Undefined) ViewerLoggingSettings.Read(Logging);
                Host = f.Host; Port = f.Port; CharId = f.CharId; MultiInstance = f.MultiInstance; UseAccount = f.UseAccount;
                ZoneId = f.ZoneId == 0 || f.ZoneId == 0x7FFF0000u ? 1u : f.ZoneId; HeroId = f.HeroId; DataDir = f.DataDir ?? DataDir; Auto = f.Auto; AdminTool = f.AdminTool; SkipHeroSelect = f.SkipHeroSelect;
                ConnectTimeoutMs = f.ConnectTimeoutMs; MoveIntervalMs = f.MoveIntervalMs; Servers = servers;
                return null;
            }
            catch (InvalidDataException e) { return e.Message; }       // ConfigLoader 가 파일 이름을 이미 붙였다
            catch (Exception e) { return path + ": " + e.Message; }
        }

        private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            IncludeFields = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // 한글 서버 이름을 그대로 쓴다
        };

        /// <summary>프로필 설정 내용. [JsonIgnore] 실행 엔진 값은 덤프에서 제외된다.</summary>
        public string ToJson() { return JsonSerializer.Serialize(this, WriteOptions) + Environment.NewLine; }
    }
}
