using System.Diagnostics;
using System.Net.Http;
using System.Text.Json.Nodes;
using GameStream.Server.Config;
using GameStream.Server.Sandbox;
using Microsoft.Extensions.Logging;

namespace GameStream.Server.Web;

/// <summary>
/// Abre um site/jogo HTML num Chrome/Edge SEM JANELA (headless) e o controla pelo DevTools Protocol:
/// imagem por Page.startScreencast, teclas e mouse por Input.dispatch*. Nada aparece no PC, não depende de foco nem de
/// janela, e o que o celular manda só chega à página.
/// </summary>
internal sealed class WebGameHost : IDisposable
{
    private readonly Process _process;
    private readonly JobObject? _job;
    private readonly CdpClient _cdp;
    private readonly string _profileDir;
    private bool _disposed;

    public Process Process => _process;
    public WebFrameFeed Feed { get; }
    public int ViewportWidth { get; }
    public int ViewportHeight { get; }
    public string BrowserPath { get; }
    public bool Alive => !_disposed && _cdp.IsOpen; // a conexão CDP cai quando o navegador morre

    /// <summary>Envia um comando de entrada ao navegador (sem esperar resposta).</summary>
    public void Post(string method, JsonObject p) => _cdp.Post(method, p);

    /// <summary>Avalia uma expressão JavaScript na página e devolve o resultado como texto (usado nos testes e no diagnóstico).</summary>
    public async Task<string?> EvaluateAsync(string expression)
    {
        var r = await _cdp.CallAsync("Runtime.evaluate", new JsonObject { ["expression"] = expression, ["returnByValue"] = true });
        return r?["result"]?["value"]?.ToString();
    }

    private WebGameHost(Process p, JobObject? job, CdpClient cdp, WebFrameFeed feed, int w, int h, string browser, string profileDir)
    {
        _process = p; _job = job; _cdp = cdp; Feed = feed; ViewportWidth = w; ViewportHeight = h; BrowserPath = browser; _profileDir = profileDir;
    }

    public static string? FindBrowser(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var env = Environment.GetEnvironmentVariable("GAMESTREAM_CHROME");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var pf = Environment.GetEnvironmentVariable("ProgramFiles") ?? @"C:\Program Files";
        var pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)";
        var local = Environment.GetEnvironmentVariable("LocalAppData") ?? "";
        var candidates = new[]
        {
            Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private sealed class BrowserExitedEarly(string msg) : InvalidOperationException(msg) { }

    public static async Task<WebGameHost> StartAsync(GameProfile profile, ResourceLimits limits, string ffmpegPath, ILogger log, CancellationToken ct)
    {
        try
        {
            return await StartOnceAsync(profile, limits, ffmpegPath, log, ct, "navegador");
        }
        catch (BrowserExitedEarly ex)
        {
            // Código 0 logo ao abrir = o navegador entregou a janela a OUTRO Chrome que já usa a mesma pasta de perfil (ex.: sobra de uma sessão
            // anterior) e saiu. Tenta de novo com uma pasta própria desta sessão.
            log.LogWarning("{Msg} Tentando de novo com uma pasta de perfil nova.", ex.Message);
            string alt = "navegador-" + Environment.ProcessId;
            return await StartOnceAsync(profile, limits, ffmpegPath, log, ct, alt);
        }
    }

    private static async Task<WebGameHost> StartOnceAsync(GameProfile profile, ResourceLimits limits, string ffmpegPath, ILogger log, CancellationToken ct, string dirName)
    {
        if (string.IsNullOrWhiteSpace(profile.Url)) throw new InvalidOperationException("O perfil web precisa de \"url\" no game.json.");
        string? browser = FindBrowser(string.IsNullOrWhiteSpace(profile.Exe) ? null : ResolveExe(profile));
        if (browser is null) throw new InvalidOperationException("Não achei o Chrome nem o Edge. Instale um deles ou aponte \"exe\" no game.json.");

        int w = Math.Max(320, profile.ViewportWidth) & ~1, h = Math.Max(240, profile.ViewportHeight) & ~1;
        string dir = Path.Combine(profile.Folder, "dados", dirName);
        Directory.CreateDirectory(dir);
        try { File.Delete(Path.Combine(dir, "DevToolsActivePort")); } catch { /* ignora */ }

        var psi = new ProcessStartInfo(browser) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[]
                 {
                     "--headless=new", "--remote-debugging-port=0", "--remote-allow-origins=*", $"--user-data-dir={dir}",
                     $"--window-size={w},{h}", "--hide-scrollbars", "--mute-audio=false",
                     "--autoplay-policy=no-user-gesture-required", "--disable-background-timer-throttling",
                     "--disable-renderer-backgrounding", "--disable-backgrounding-occluded-windows",
                     "--no-first-run", "--no-default-browser-check", "--disable-features=Translate", "about:blank"
                 })
            psi.ArgumentList.Add(a);
        if (profile.WebGpu && OperatingSystem.IsWindows())
            foreach (var a in new[] { "--ignore-gpu-blocklist", "--enable-gpu-rasterization", "--use-angle=d3d11" }) psi.ArgumentList.Add(a);
        if (!string.IsNullOrWhiteSpace(profile.Args))
            foreach (var a in profile.Args.Split(' ', StringSplitOptions.RemoveEmptyEntries)) psi.ArgumentList.Add(a);

        JobObject? job = null;
        Process? proc = null;
        CdpClient? cdp = null;
        WebFrameFeed? feed = null;
        try
        {
            if (OperatingSystem.IsWindows()) job = new JobObject(limits with { MemoryMb = 0 }, uiRestrictions: false);
            log.LogInformation("Abrindo o navegador sem janela: \"{Browser}\" {Args}", browser, string.Join(' ', psi.ArgumentList));
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Não consegui iniciar o navegador.");
            var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
            DataReceivedEventHandler grab = (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data) && output.Count < 15) output.Enqueue(e.Data); };
            proc.OutputDataReceived += grab; proc.ErrorDataReceived += grab;
            proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
            try { job?.Assign(proc); } catch (Exception ex) { log.LogWarning("Navegador fora do job de isolamento: {Msg}", ex.Message); }

            // Porta de depuração: o Chrome a grava em DevToolsActivePort (linha 1).
            string portFile = Path.Combine(dir, "DevToolsActivePort");
            int port = 0;
            var wait = Stopwatch.StartNew();
            while (port == 0)
            {
                ct.ThrowIfCancellationRequested();
                // Código 0: o programa pode ser só um "lançador" que passou a página para outro processo; dá até 10 s para a porta aparecer.
                if (proc.HasExited && (proc.ExitCode != 0 || (DateTime.UtcNow - proc.ExitTime.ToUniversalTime()).TotalSeconds > 10))
                {
                    await Task.Delay(200, ct); // deixa a saída de erro chegar
                    string said = output.IsEmpty ? "(o navegador não escreveu nada)" : string.Join(" | ", output);
                    throw new BrowserExitedEarly($"O navegador fechou ao abrir (código {proc.ExitCode}; {browser}). Saída: {said}.");
                }
                if (wait.Elapsed.TotalSeconds > 30) throw new TimeoutException("O navegador não abriu a porta de controle a tempo.");
                try
                {
                    if (File.Exists(portFile))
                    {
                        var first = File.ReadAllLines(portFile).FirstOrDefault();
                        if (int.TryParse(first, out var p)) port = p;
                    }
                }
                catch (IOException) { /* ainda gravando */ }
                if (port == 0) await Task.Delay(100, ct);
            }

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            string? wsUrl = null;
            while (wsUrl is null)
            {
                ct.ThrowIfCancellationRequested();
                if (wait.Elapsed.TotalSeconds > 30) throw new TimeoutException("O navegador não criou a aba a tempo.");
                try
                {
                    var list = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct))?.AsArray();
                    wsUrl = list?.FirstOrDefault(t => (string?)t?["type"] == "page")?["webSocketDebuggerUrl"]?.GetValue<string>();
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { }
                if (wsUrl is null) await Task.Delay(100, ct);
            }

            cdp = await CdpClient.ConnectAsync(wsUrl, ct);
            long mask = (long)limits.ServerMask;
            feed = new WebFrameFeed(ffmpegPath, w, h, mask);
            log.LogInformation("Imagem do navegador: decodificação por {Mode}{Why}.", feed.Mode, feed.FallbackReason is { } r && feed.Mode == "ffmpeg" ? $" (GDI+ indisponível: {r})" : "");
            var f = feed;
            var c = cdp;
            cdp.Event += (method, p) =>
            {
                if (method != "Page.screencastFrame" || p is null) return;
                try
                {
                    f.Feed(Convert.FromBase64String((string)p["data"]!));
                    c.Post("Page.screencastFrameAck", new JsonObject { ["sessionId"] = (int)p["sessionId"]! });
                }
                catch (Exception) { /* quadro ruim: o próximo substitui */ }
            };

            await cdp.CallAsync("Page.enable");
            // Segurar o botão e andar não pode iniciar arrastar-e-soltar nem seleção de texto da página (isso cancelaria o botão apertado).
            try
            {
                await cdp.CallAsync("Page.addScriptToEvaluateOnNewDocument", new JsonObject
                {
                    ["source"] = "addEventListener('dragstart',function(e){e.preventDefault()},true);addEventListener('selectstart',function(e){e.preventDefault()},true);"
                });
                await cdp.CallAsync("Page.addScriptToEvaluateOnNewDocument", new JsonObject { ["source"] = SelectPolyfill.Script });
                await cdp.CallAsync("Input.setInterceptDrags", new JsonObject { ["enabled"] = true });
            }
            catch (Exception ex) { log.LogWarning("Não consegui bloquear o arrastar-e-soltar da página: {Msg}", ex.Message); }
            await cdp.CallAsync("Emulation.setDeviceMetricsOverride", new JsonObject
            {
                ["width"] = w, ["height"] = h, ["deviceScaleFactor"] = 1, ["mobile"] = false
            });
            try { await cdp.CallAsync("Emulation.setFocusEmulationEnabled", new JsonObject { ["enabled"] = true }); } catch { /* opcional */ }
            await cdp.CallAsync("Page.startScreencast", new JsonObject
            {
                ["format"] = "jpeg", ["quality"] = Math.Clamp(profile.WebJpegQuality, 10, 100),
                ["maxWidth"] = w, ["maxHeight"] = h, ["everyNthFrame"] = 1
            });
            await cdp.CallAsync("Page.navigate", new JsonObject { ["url"] = profile.Url });

            return new WebGameHost(proc, job, cdp, feed, w, h, browser, dir);
        }
        catch
        {
            feed?.Dispose();
            cdp?.Dispose();
            try { if (proc is { HasExited: false }) proc.Kill(true); } catch { /* ignora */ }
            job?.Dispose();
            throw;
        }
    }

    private static string ResolveExe(GameProfile p) =>
        Path.IsPathRooted(p.Exe) ? p.Exe : Path.GetFullPath(Path.Combine(p.Folder, p.Exe));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Feed.Dispose(); } catch { /* ignora */ }
        try { if (_cdp.IsOpen) _cdp.Post("Browser.close"); } catch { /* ignora */ }
        try { _cdp.Dispose(); } catch { /* ignora */ }
        try { if (!_process.HasExited) _process.Kill(true); } catch { /* ignora */ }
        try { _job?.Dispose(); } catch { /* ignora */ }
        try { _process.Dispose(); } catch { /* ignora */ }
    }
}
