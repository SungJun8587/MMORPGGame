using System.Text.Json;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace GameViewer.Launcher;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            var settings = LauncherSettings.Load(args);
            Application.Run(new LauncherForm(settings.Url, settings.Key));
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}

internal sealed class LauncherForm : Form
{
    readonly string root = AppContext.BaseDirectory;
    readonly string url, key;
    readonly Button start = new() { Text = "업데이트 및 게임 시작", Dock = DockStyle.Bottom, Height = 48 };
    readonly Label status = new() { Text = "업데이트 준비", Dock = DockStyle.Top, Height = 36 };
    readonly ProgressBar progress = new() { Dock = DockStyle.Top, Height = 18, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 0 };
    readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    readonly Label metrics = new() { Dock = DockStyle.Top, Height = 64 };
    readonly Button cancel = new() { Text = "업데이트 취소", Dock = DockStyle.Bottom, Height = 36, Enabled = false };
    Process? activeUpdater;
    bool busy, cancellationRequested;
    double smoothedSpeed;
    long lastNetwork; double lastSeconds;
    static string MiB(long n) => $"{n/1048576.0:F2} MiB";
    void HandleLine(string line)
    {
        if (!line.StartsWith("PATCH_PROGRESS ", StringComparison.Ordinal)) { Append(line); return; }
        try
        {
            using var doc = JsonDocument.Parse(line[15..]); var p = doc.RootElement;
            string phase = p.GetProperty("phase").GetString() ?? "";
            long verified=p.GetProperty("verified").GetInt64(), total=p.GetProperty("total").GetInt64(), network=p.GetProperty("network").GetInt64(), reused=p.GetProperty("reused").GetInt64();
            int done=p.GetProperty("done").GetInt32(), count=p.GetProperty("count").GetInt32();
            double seconds=p.GetProperty("seconds").GetDouble();
            double speed=seconds>lastSeconds && network>=lastNetwork ? (network-lastNetwork)/(seconds-lastSeconds) : 0;
            if(seconds-lastSeconds>=0.4) { smoothedSpeed=smoothedSpeed==0?speed:0.25*speed+0.75*smoothedSpeed; lastNetwork=network; lastSeconds=seconds; }
            status.Text=phase switch { "check"=>"현재 설치 파일 검사 중", "metadata"=>"릴리스 확인 중", "transfer"=>"다운로드 및 파일 검증 중", "verify"=>"매니페스트 검증 중", "install"=>"설치 중", "complete"=>"업데이트 완료", _=>phase };
            if (phase is "install" or "complete") cancel.Enabled=false;
            progress.Style=phase is "transfer" or "complete" ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
            progress.Value=phase=="complete"?100:total>0?(int)Math.Clamp(100.0*verified/total,0,100):0;
            metrics.Text=$"검증 {done:N0}/{count:N0} 파일 | {MiB(verified)} / {MiB(total)}\r\n수신 {MiB(network)} | 재사용 {MiB(reused)} | {smoothedSpeed/1048576:F2} MiB/s\r\n남은 시간: 계산 불가 (재사용 및 설치 시간 미확정)";
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException) { Append("Invalid progress: "+line); }
    }
    public LauncherForm(string url, string key)
    {
        this.url = url; this.key = key;
        Text = "GameViewer Launcher"; ClientSize = new Size(640, 380);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(log); Controls.Add(metrics); Controls.Add(progress); Controls.Add(status); Controls.Add(start); Controls.Add(cancel);
        cancel.Click += async (_, _) => {
            var p=activeUpdater; if(p==null || !cancel.Enabled) return;
            cancellationRequested=true; cancel.Enabled=false;
            try { await p.StandardInput.WriteLineAsync("CANCEL"); await p.StandardInput.FlushAsync(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { Append(ex.Message); }
        };
        start.Click += async (_, _) => await UpdateAndLaunch();
        FormClosing += (_, e) => { if (busy) { e.Cancel = true; status.Text = "업데이트 완료까지 기다려 주세요."; } };
    }
    void Append(string line)
    {
        if (log.TextLength > 60000) log.Clear();
        log.AppendText(line + Environment.NewLine);
    }
    async Task<int> RunUpdater(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(root, "Updater", "GameViewer.Updater.exe"))
        { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Updater 실행 실패");
        async Task Pump(StreamReader reader, bool structured)
        {
            while (await reader.ReadLineAsync() is string line) { if(structured) HandleLine(line); else Append(line); }
        }
        activeUpdater=process; cancel.Enabled=args.Length==5;
        try { await Task.WhenAll(Pump(process.StandardOutput,true), Pump(process.StandardError,false), process.WaitForExitAsync()); return process.ExitCode; }
        finally { activeUpdater=null; cancel.Enabled=false; }
    }
    async Task UpdateAndLaunch()
    {
        if (busy) return;
        busy = true; cancellationRequested=false; smoothedSpeed=0; lastNetwork=0; lastSeconds=0; metrics.Text=""; progress.Style=ProgressBarStyle.Marquee; progress.Value=0; start.Enabled = false; progress.MarqueeAnimationSpeed = 30;
        string? stage = null;
        try
        {
            string game = Path.Combine(root, "GameViewer.App.exe");
            if (!File.Exists(game) || !File.Exists(key)) throw new IOException("게임 실행 파일 또는 신뢰 공개키가 없습니다.");
            // Keep launcher instances separate from the updater's own installation lock.
            using var gate = new FileStream(Path.Combine(root, ".launcher.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (Directory.Exists(Path.Combine(root, ".patch-transaction")))
            {
                status.Text = "미완료 업데이트 복구 중";
                if (await RunUpdater("recover", root) != 0) throw new IOException("복구 실패: 게임 실행 차단");
            }
            string parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(root))?.FullName ?? throw new IOException("설치 경로 오류");
            stage = Path.Combine(parent, ".gameviewer-stage-" + Guid.NewGuid().ToString("N"));
            status.Text = "업데이트 확인 및 설치 중";
            int result=await RunUpdater(url, key, root, stage, "--apply");
            if (result==3 || cancellationRequested) { status.Text="업데이트 취소 — 게임 실행 안 함"; return; }
            if (result!=0) throw new IOException("업데이트 실패: 게임 실행 차단");
            if (Directory.Exists(Path.Combine(root, ".patch-transaction"))) throw new IOException("미완료 트랜잭션: 게임 실행 차단");
            using var gameProcess = Process.Start(new ProcessStartInfo(game) { WorkingDirectory = root, UseShellExecute = false }) ?? throw new IOException("게임 실행 실패");
            status.Text = "게임 실행 요청 완료";
        }
        catch (Exception ex) { status.Text = "실패 — 다시 시도할 수 있습니다."; Append(ex.Message); }
        finally
        {
            // Do not recursively delete unknown paths; retain stage for operator inspection.
            if (stage != null && Directory.Exists(stage)) Append("스테이징 보존: " + stage);
            busy = false; start.Enabled = true; progress.MarqueeAnimationSpeed = 0;
        }
    }
}
