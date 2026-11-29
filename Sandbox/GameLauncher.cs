using System.Diagnostics;
using GameStream.Server.Config;
using GameStream.Server.Interop;

namespace GameStream.Server.Sandbox;

public sealed class LaunchedGame : IDisposable
{
    private readonly JobObject _job;

    internal LaunchedGame(Process process, JobObject job, IntPtr windowHandle, string windowTitle, ResourceLimits limits)
    {
        Process = process;
        _job = job;
        WindowHandle = windowHandle;
        WindowTitle = windowTitle;
        Limits = limits;
    }

    public Process Process { get; }
    public IntPtr WindowHandle { get; }
    public string WindowTitle { get; }
    public ResourceLimits Limits { get; }

    /// <summary>CPU acumulada e processos vivos de todo o job do jogo. null depois que o jogo é encerrado.</summary>
    internal (TimeSpan Cpu, int ActiveProcesses)? GetAccounting() => _job.GetAccounting();

    public void Dispose()
    {
        try { if (!Process.HasExited) Process.Kill(entireProcessTree: true); } catch { /* ignora */ }
        _job.Dispose();
        Process.Dispose();
    }
}

public static class GameLauncher
{
    public static async Task<LaunchedGame> LaunchAsync(GameProfile profile, ResourceLimits limits, CancellationToken ct)
    {
        var folder = Path.GetFullPath(profile.Folder);

        // Caminho absoluto = escolha explícita do dono (ex.: atalho para outra pasta).
        // Caminho relativo precisa ficar dentro da pasta do jogo (impede "..\..\algo.exe").
        string exe;
        if (Path.IsPathRooted(profile.Exe))
        {
            exe = Path.GetFullPath(profile.Exe);
        }
        else
        {
            exe = Path.GetFullPath(Path.Combine(folder, profile.Exe));
            if (!exe.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("O executável precisa estar dentro da pasta do jogo.");
        }
        if (!File.Exists(exe))
            throw new FileNotFoundException("Executável do jogo não encontrado.", exe);

        var workingDir = !string.IsNullOrWhiteSpace(profile.WorkingDir)
            ? profile.WorkingDir!
            : Path.GetDirectoryName(exe)!;

        var psi = new ProcessStartInfo(exe) { WorkingDirectory = workingDir, UseShellExecute = false };
        string finalArgs = PrepareArgs(exe, profile.Args, folder);
        if (finalArgs.Length > 0) psi.Arguments = finalArgs;

        if (profile.RedirectAppData)
        {
            var roaming = Path.Combine(folder, "dados", "appdata", "Roaming");
            var local = Path.Combine(folder, "dados", "appdata", "Local");
            Directory.CreateDirectory(roaming);
            Directory.CreateDirectory(local);
            psi.Environment["APPDATA"] = roaming;
            psi.Environment["LOCALAPPDATA"] = local;
        }

        // Janelas com esse título que JÁ existiam (ex.: sobra de uma sessão anterior): nunca são a do jogo que estamos abrindo.
        HashSet<IntPtr>? stale = string.IsNullOrWhiteSpace(profile.WindowTitle) ? null : Native.FindAllWindowsContaining(profile.WindowTitle!);

        if (IsChromium(exe) && limits.MemoryMb > 0)
        {
            // Um navegador usa vários processos (GPU, rede, abas) e passa fácil de 1 GB: com o teto do job o Chrome abre e nunca mostra a janela.
            limits = limits with { MemoryMb = 0 };
        }
        bool browser = IsChromium(exe);
        var job = new JobObject(limits, uiRestrictions: !browser);
        // Navegador: só vale janela de processo DENTRO do job. Sem isso o título "Devast" casava com o Edge/Chrome pessoal do usuário
        // (uma aba chamada Devast) e o servidor passava a transmitir, controlar e "isolar" o navegador errado.
        Func<IntPtr, bool>? accept = browser ? (h => job.Contains(Native.GetOwnerPid(h))) : null;
        Process? process = null;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("Falha ao iniciar o jogo.");
            job.Assign(process); // TODO: iniciar suspenso para não haver janela de tempo antes do job.

            var (hwnd, title) = await WaitForWindowAsync(process, profile, TimeSpan.FromSeconds(45), ct, stale, accept);
            return new LaunchedGame(process, job, hwnd, title, limits);
        }
        catch
        {
            try { process?.Kill(entireProcessTree: true); } catch { /* ignora */ }
            job.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Troca {pasta}/{dados} nos argumentos. Para navegadores Chromium (Chrome, Edge, Brave) sem --user-data-dir, cria um perfil PRÓPRIO do jogo:
    /// sem ele o navegador entrega a página ao Chrome que já está aberto do usuário (outro processo, fora do limite de CPU/RAM
    /// e que não fecha junto com o jogo) e a captura/som/teclas perdem o controle.
    /// </summary>
    /// <summary>Chrome, Edge, Brave, Chromium ou Vivaldi (vários processos: o teto de RAM do job não vale para eles).</summary>
    internal static bool IsChromium(string exe)
    {
        string name = Path.GetFileNameWithoutExtension(exe.Substring(exe.LastIndexOfAny(new[] { '\\', '/' }) + 1)).ToLowerInvariant();
        return name is "chrome" or "msedge" or "brave" or "chromium" or "vivaldi";
    }

    internal static string PrepareArgs(string exe, string? args, string folder)
    {
        string dados = Path.Combine(folder, "dados");
        string result = (args ?? "").Replace("{pasta}", folder, StringComparison.OrdinalIgnoreCase)
                                    .Replace("{dados}", dados, StringComparison.OrdinalIgnoreCase).Trim();

        bool chromium = IsChromium(exe);
        if (chromium && !result.Contains("--user-data-dir", StringComparison.OrdinalIgnoreCase))
        {
            string profileDir = Path.Combine(dados, "navegador");
            try { Directory.CreateDirectory(profileDir); } catch { /* o navegador cria */ }
            result = $"{result} --user-data-dir=\"{profileDir}\" --no-first-run --no-default-browser-check".Trim();
        }
        return result;
    }

    private static string CrashHint(int code) => code == unchecked((int)0x80000003) ? ", travou ao abrir" : "";

    /// <summary>Espera até 3 s e devolve a janela que ficou: se a achada sumiu, procura a nova com o mesmo trecho de título.</summary>
    internal static async Task<(IntPtr, string)> SettleWindowAsync(IntPtr hwnd, string title, string fragment, ISet<IntPtr>? stale, CancellationToken ct, Func<IntPtr, bool>? accept = null)
    {
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(250, ct);
            if (!Native.IsWindow(hwnd) || !Native.IsWindowVisible(hwnd))
            {
                var next = Native.FindWindowContaining(fragment, stale, accept);
                if (next != IntPtr.Zero)
                {
                    hwnd = next;
                    title = Native.GetTitle(next);
                    i = 0; // recomeça a contagem com a janela nova
                }
            }
            else
            {
                // mesma janela: acompanha o título (o definitivo substitui o provisório)
                var t = Native.GetTitle(hwnd);
                if (t.Length > 0) title = t;
            }
        }
        return (hwnd, title);
    }

    private static async Task<(IntPtr, string)> WaitForWindowAsync(
        Process process, GameProfile profile, TimeSpan timeout, CancellationToken ct, ISet<IntPtr>? stale = null, Func<IntPtr, bool>? accept = null)
    {
        bool byTitle = !string.IsNullOrWhiteSpace(profile.WindowTitle);
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            IntPtr hwnd;
            if (byTitle)
            {
                hwnd = Native.FindWindowContaining(profile.WindowTitle!, stale, accept);
            }
            else
            {
                if (process.HasExited)
                    throw new InvalidOperationException("O jogo fechou antes de abrir a janela. Se o .exe é um launcher, preencha windowTitle.");
                process.Refresh();
                hwnd = process.MainWindowHandle;
            }

            if (hwnd != IntPtr.Zero)
            {
                var title = Native.GetTitle(hwnd);
                if (title.Length > 0)
                {
                    // Navegadores criam a janela e a recriam logo depois (o título provisório é o endereço, ex. "devast.io_/").
                    // Esperar a janela se firmar evita ligar captura, teclas e mouse numa janela que some 1 s depois.
                    if (byTitle) (hwnd, title) = await SettleWindowAsync(hwnd, title, profile.WindowTitle!, stale, ct, accept);
                    return (hwnd, title);
                }
            }

            await Task.Delay(250, ct);
        }

        string state;
        try
        {
            state = process.HasExited
                ? $"o processo iniciado já saiu (código 0x{process.ExitCode:X8}{CrashHint(process.ExitCode)})"
                : "o processo iniciado ainda está vivo";
        }
        catch { state = "estado do processo desconhecido"; }
        var titles = new List<string>();
        Native.EnumWindows((h, _) =>
        {
            if (Native.IsWindowVisible(h) && titles.Count < 15)
            {
                var t = Native.GetTitle(h);
                if (t.Length > 0) titles.Add(t.Length > 40 ? t[..40] : t);
            }
            return true;
        }, IntPtr.Zero);
        throw new TimeoutException($"A janela do jogo não apareceu a tempo (procurando \"{profile.WindowTitle}\"; {state}). Janelas visíveis agora: " +
                                   string.Join(" | ", titles));
    }
}
