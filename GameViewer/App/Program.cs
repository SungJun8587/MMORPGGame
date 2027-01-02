//***************************************************************************
// Program.cs : 진입점. 옵션은 BotClient 와 같은 방식(--config JSON + 명령행 덮어쓰기).
//   GameViewer.App.exe                      -> Config/GameViewer.json 이 있으면 읽고, 없으면 기본값
//   GameViewer.App.exe --demo               -> 서버 없이 로컬 시뮬레이션으로 화면 확인
//   GameViewer.App.exe --host 127.0.0.1 --hero 2 --auto
//***************************************************************************
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using GameViewer.App.Render;
using GameViewer.Core;

namespace GameViewer.App
{
    public static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        public static int Main(string[] args)
        {
            // Shared lifetime lock: multiple viewers may read, updater needs exclusive access.
            FileStream patchGate;
            try
            {
                string root = AppContext.BaseDirectory;
                patchGate = new FileStream(Path.Combine(root, ".patch.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                if (Directory.Exists(Path.Combine(root, ".patch-transaction")))
                {
                    patchGate.Dispose();
                    throw new IOException("Pending patch transaction. Run Updater recover before launching.");
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "GameViewer update lock", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            using var patchLifetime = patchGate;

            // 고해상도(배율 125% 이상) 화면에서 흐려지지 않도록 DPI 인식 (Windows 가 아니면 무시)
            try { SetProcessDPIAware(); } catch (Exception) { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool demo = false;
            System.Collections.Generic.List<string> rest = new System.Collections.Generic.List<string>();
            foreach (string a in args) { if (a == "--demo") demo = true; else if (a == "--no-3d") { GameViewer.App.Forest.ForestBackdrop.Enabled = false; GameViewer.App.Forest.MonsterGl.Enabled = false; GameViewer.App.Forest.ZoneGl.Enabled = false; } else rest.Add(a); }

            // 기본 프로필 선택은 ViewerConfig.FromArgs 에서 명령행 파싱 후 처리한다.

            string error; bool exitNow;
            ViewerConfig cfg = ViewerConfig.FromArgs(rest.ToArray(), out error, out exitNow);
            if (cfg == null)
            {
                MessageBox.Show(error + "\r\n\r\n" + ViewerConfig.Usage + "\r\n  --demo                서버 없이 로컬 시뮬레이션으로 실행\r\n  --no-3d               3D 화면(숲 배경, 영웅/몬스터 모델, 존 화면; OpenGL)을 쓰지 않음", "GameViewer 옵션 오류", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            if (exitNow)
            {
                MessageBox.Show(ViewerConfig.Usage + "\r\n  --demo                서버 없이 로컬 시뮬레이션으로 실행\r\n  --no-3d               3D 화면(숲 배경, 영웅/몬스터 모델, 존 화면; OpenGL)을 쓰지 않음", "GameViewer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }

            try { GameViewer.Core.Config.ViewerLoggingSettings.Configure(cfg.Logging); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Logging configuration"); return 1; }
            using var logging = ViewerLogLifetime.Start();
            cfg.DataDir = global::Core.Util.GameDataPath.Resolve(cfg.DataDir, preferExecutable: true);

            try
            {
                string manifest = Path.Combine(cfg.DataDir, "Manifest.json");
                if (File.Exists(manifest))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(manifest));
                    string scope = doc.RootElement.GetProperty("scope").GetString();
                    string verified = global::Core.Util.GameDataManifest.Verify(cfg.DataDir, scope);
                    if (scope == "client") cfg.PublicDataVersion = verified;
                }
                else if (string.Equals(Path.GetFullPath(cfg.DataDir), Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "GameData")), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Missing client Manifest.json");
            }
            catch (Exception ex)
            {
                global::Core.Util.LogManager.Error("GameData validation failed: {0}", ex);
                MessageBox.Show(ex.Message, "GameData 검증 오류", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            // 같은 PC에서 여러 개를 띄울 수 있게, 이미 실행 중인 뷰어와 겹치지 않는 슬롯을 잡아 CharId 에 더한다(서버는 같은 캐릭터 ID 의 중복 입장을 거부한다).
            // 데모는 서버에 접속하지 않으므로 필요 없다.
            if (!demo && cfg.MultiInstance)
            {
                int slot = InstanceSlot.Acquire(cfg.Host, cfg.Port);
                if (slot < 0)
                {
                    MessageBox.Show("실행 중인 뷰어가 너무 많습니다 (최대 " + InstanceSlot.MaxSlots + "개).", "GameViewer", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                cfg.Slot = slot;
                cfg.CharId += (ulong)slot;
            }

            // 뒷배경은 작아서 바로 읽고(로딩 화면에서도 쓴다), GameData 와 이미지 에셋은 창이 뜬 뒤 백그라운드에서 읽으며 로딩바로 보여준다.
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            System.Collections.Generic.List<string> backWarn = new System.Collections.Generic.List<string>();
            Backdrop.Load(Path.Combine(baseDir, "Assets"), backWarn);
            StartupLoader loader = new StartupLoader(cfg, baseDir);
            loader.AddAssetWarnings(backWarn);
            loader.Start();

            try { MainForm mainForm = new MainForm(cfg, loader, demo); Application.Run(mainForm); }
            catch (Exception ex) { if (GameViewer.Core.Config.ViewerLoggingSettings.Current.CrashEnabled) global::Core.Util.LogManager.Error("[Crash] {0}", ex); throw; }
            finally { try { GameViewer.App.Forest.MonsterGl.Shutdown(); GameViewer.App.Forest.ForestBackdrop.Shutdown(); } finally { GameCanvas.ClosePerformanceLog(); } }          // GL 자원과 숨은 창 정리
            return 0;
        }
    }
}
