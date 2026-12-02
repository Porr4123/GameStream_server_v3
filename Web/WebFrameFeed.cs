using System.Diagnostics;

namespace GameStream.Server.Web;

/// <summary>
/// Converte os quadros JPEG que o Chrome entrega em quadros BGRA do tamanho do viewport. Guarda só o ÚLTIMO quadro (o codificador lê no
/// ritmo dele; o que ficou velho é descartado).
///  - Caminho rápido: decodificação dentro do servidor (GDI+ do Windows, poucos ms, sem atraso de quadros).
///  - Reserva (Linux/testes ou se o GDI+ falhar): um ffmpeg. Ele segura 2-3 quadros antes de entregar, então o último JPEG é
///    reenviado a ~60 Hz para empurrá-los (atraso máximo ~50 ms em vez de ficar preso até a página mudar).
/// </summary>
internal sealed class WebFrameFeed : IDisposable
{
    private const int RepeatMs = 16;

    private readonly int _w, _h;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly GdiPlusJpeg? _gdi;
    private readonly Process? _ffmpeg;
    private byte[]? _pendingJpeg;
    private byte[] _latest;
    private byte[] _spare;
    private bool _hasFrame;
    private long _received, _decoded, _dropped, _lastDecodeTicks, _decodeTicksSum, _decodeCount, _badSize;

    /// <summary>"GDI+ (no servidor)" ou "ffmpeg" (para o log).</summary>
    public string Mode { get; }
    public string? FallbackReason { get; }
    public int Width => _w;
    public int Height => _h;
    public bool HasFrame { get { lock (_lock) return _hasFrame; } }

    /// <summary>Idade (ms) do último quadro decodificado; long.MaxValue se ainda não houve nenhum.</summary>
    public long AgeMs => Interlocked.Read(ref _lastDecodeTicks) == 0 ? long.MaxValue
        : (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastDecodeTicks)) * 1000 / Stopwatch.Frequency;

    public WebFrameFeed(string ffmpegPath, int width, int height, long affinityMask = 0, bool allowInProcess = true)
    {
        _w = width;
        _h = height;
        _latest = new byte[width * height * 4];
        _spare = new byte[width * height * 4];

        if (allowInProcess)
        {
            _gdi = GdiPlusJpeg.TryCreate(out var why);
            if (_gdi is null) FallbackReason = why;
        }
        else FallbackReason = "desativado";

        if (_gdi is not null)
        {
            Mode = "GDI+ (no servidor)";
            _ = Task.Run(DecodeLoop);
            return;
        }

        Mode = "ffmpeg";
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in new[]
                 {
                     "-hide_banner", "-loglevel", "warning",
                     "-fflags", "nobuffer", "-flags", "low_delay", "-probesize", "32768", "-analyzeduration", "0", "-threads", "1",
                     "-f", "image2pipe", "-c:v", "mjpeg", "-i", "pipe:0",
                     "-vf", $"scale={width}:{height}",
                     "-fps_mode", "passthrough",
                     "-f", "rawvideo", "-pix_fmt", "bgr0", "pipe:1"
                 })
            psi.ArgumentList.Add(a);

        _ffmpeg = Process.Start(psi) ?? throw new InvalidOperationException("Não consegui iniciar o ffmpeg do modo web.");
        if (affinityMask != 0) { try { _ffmpeg.ProcessorAffinity = (IntPtr)affinityMask; } catch { /* ignora */ } }
        _ffmpeg.ErrorDataReceived += (_, _) => { };
        _ffmpeg.BeginErrorReadLine();

        _ = Task.Run(FfmpegWriteLoopAsync);
        _ = Task.Run(FfmpegReadLoop);
    }

    /// <summary>Entrega um JPEG (chamado pela thread do CDP; nunca bloqueia). Só o mais novo vale.</summary>
    public void Feed(byte[] jpeg)
    {
        Interlocked.Increment(ref _received);
        var old = Interlocked.Exchange(ref _pendingJpeg, jpeg);
        if (old is not null) Interlocked.Increment(ref _dropped);
        if (_signal.CurrentCount == 0) { try { _signal.Release(); } catch (SemaphoreFullException) { } }
    }

    /// <summary>Copia o último quadro para <paramref name="dest"/>. false se ainda não chegou nenhum.</summary>
    public bool CopyLatest(byte[] dest)
    {
        lock (_lock)
        {
            if (!_hasFrame) return false;
            Buffer.BlockCopy(_latest, 0, dest, 0, Math.Min(dest.Length, _latest.Length));
            return true;
        }
    }

    /// <summary>Quadros recebidos / decodificados / descartados (trocados por um mais novo) desde a última leitura; e a média de decodificação em ms.</summary>
    public (long Received, long Decoded, long Dropped, double AvgDecodeMs) TakeCounters()
    {
        long sum = Interlocked.Exchange(ref _decodeTicksSum, 0), n = Interlocked.Exchange(ref _decodeCount, 0);
        double avg = n == 0 ? 0 : sum * 1000.0 / Stopwatch.Frequency / n;
        return (Interlocked.Exchange(ref _received, 0), Interlocked.Exchange(ref _decoded, 0), Interlocked.Exchange(ref _dropped, 0), avg);
    }

    public long BadSizeFrames => Interlocked.Read(ref _badSize);

    // ---------------- caminho rápido ----------------

    private void DecodeLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                _signal.Wait(_cts.Token);
                var jpeg = Interlocked.Exchange(ref _pendingJpeg, null);
                if (jpeg is null) continue;

                long t0 = Stopwatch.GetTimestamp();
                if (!_gdi!.TryDecode(jpeg, _spare, out int w, out int h)) { continue; }
                if (w != _w || h != _h) { Interlocked.Increment(ref _badSize); continue; } // tamanho diferente do viewport: não serve
                Interlocked.Add(ref _decodeTicksSum, Stopwatch.GetTimestamp() - t0);
                Interlocked.Increment(ref _decodeCount);

                lock (_lock)
                {
                    (_latest, _spare) = (_spare, _latest);
                    _hasFrame = true;
                }
                Interlocked.Increment(ref _decoded);
                Interlocked.Exchange(ref _lastDecodeTicks, Stopwatch.GetTimestamp());
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    // ---------------- reserva: ffmpeg ----------------

    private async Task FfmpegWriteLoopAsync()
    {
        try
        {
            var stdin = _ffmpeg!.StandardInput.BaseStream;
            byte[]? last = null;
            while (!_cts.IsCancellationRequested)
            {
                await _signal.WaitAsync(RepeatMs, _cts.Token); // novo quadro, ou o tempo passou: reenvia o último
                var fresh = Interlocked.Exchange(ref _pendingJpeg, null);
                if (fresh is not null) last = fresh;
                if (last is null) continue;
                await stdin.WriteAsync(last, _cts.Token);
                await stdin.FlushAsync(_cts.Token);
            }
        }
        catch (Exception) { /* terminou */ }
    }

    private void FfmpegReadLoop()
    {
        try
        {
            var stdout = _ffmpeg!.StandardOutput.BaseStream;
            int size = _w * _h * 4;
            while (!_cts.IsCancellationRequested)
            {
                int got = 0;
                while (got < size)
                {
                    int n = stdout.Read(_spare, got, size - got);
                    if (n <= 0) return;
                    got += n;
                }
                lock (_lock)
                {
                    (_latest, _spare) = (_spare, _latest);
                    _hasFrame = true;
                }
                Interlocked.Increment(ref _decoded);
                Interlocked.Exchange(ref _lastDecodeTicks, Stopwatch.GetTimestamp());
            }
        }
        catch (Exception) { /* terminou */ }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { /* ignora */ }
        try { if (_ffmpeg is { HasExited: false }) _ffmpeg.Kill(); } catch { /* ignora */ }
        try { _ffmpeg?.Dispose(); } catch { /* ignora */ }
        // O GDI+ só é desligado depois que a thread de decodificação parar (ela vê o cancelamento).
        Task.Run(async () => { await Task.Delay(500); try { _gdi?.Dispose(); } catch { } });
    }
}
