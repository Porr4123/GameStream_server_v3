using System.Diagnostics;
using System.Threading.Channels;

namespace GameStream.Server.Web;

/// <summary>
/// Converte os quadros JPEG que o Chrome entrega em quadros BGRA do tamanho do viewport, usando um ffmpeg (já exigido pelo servidor):
/// JPEG entra por stdin, pixels saem por stdout. Guarda só o ÚLTIMO quadro (o codificador lê no ritmo dele; o que ficou velho é descartado).
/// </summary>
internal sealed class WebFrameFeed : IDisposable
{
    private readonly Process _ffmpeg;
    private readonly int _w, _h;
    private readonly Channel<byte[]> _jpegs = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private byte[] _latest;
    private byte[] _spare;
    private bool _hasFrame;
    private long _received, _decoded, _dropped, _lastDecodeTicks;

    public int Width => _w;
    public int Height => _h;
    public bool HasFrame { get { lock (_lock) return _hasFrame; } }

    /// <summary>Idade (ms) do último quadro decodificado; long.MaxValue se ainda não houve nenhum.</summary>
    public long AgeMs => Interlocked.Read(ref _lastDecodeTicks) == 0 ? long.MaxValue
        : (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastDecodeTicks)) * 1000 / Stopwatch.Frequency;

    public WebFrameFeed(string ffmpegPath, int width, int height, long affinityMask = 0)
    {
        _w = width;
        _h = height;
        _latest = new byte[width * height * 4];
        _spare = new byte[width * height * 4];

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
                     "-fflags", "nobuffer", "-flags", "low_delay", "-probesize", "32768", "-analyzeduration", "0",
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

        _ = Task.Run(WriteLoopAsync);
        _ = Task.Run(ReadLoop);
    }

    /// <summary>Entrega um JPEG (chamado pela thread do CDP; nunca bloqueia).</summary>
    public void Feed(byte[] jpeg)
    {
        Interlocked.Increment(ref _received);
        if (!_jpegs.Writer.TryWrite(jpeg)) Interlocked.Increment(ref _dropped);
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

    public (long Received, long Decoded, long Dropped) TakeCounters() =>
        (Interlocked.Exchange(ref _received, 0), Interlocked.Exchange(ref _decoded, 0), Interlocked.Exchange(ref _dropped, 0));

    private async Task WriteLoopAsync()
    {
        try
        {
            var stdin = _ffmpeg.StandardInput.BaseStream;
            await foreach (var jpeg in _jpegs.Reader.ReadAllAsync(_cts.Token))
            {
                await stdin.WriteAsync(jpeg, _cts.Token);
                await stdin.FlushAsync(_cts.Token);
            }
        }
        catch (Exception) { /* terminou */ }
    }

    private void ReadLoop()
    {
        try
        {
            var stdout = _ffmpeg.StandardOutput.BaseStream;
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
        _jpegs.Writer.TryComplete();
        try { if (!_ffmpeg.HasExited) _ffmpeg.Kill(); } catch { /* ignora */ }
        try { _ffmpeg.Dispose(); } catch { /* ignora */ }
    }
}
