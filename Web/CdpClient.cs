using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace GameStream.Server.Web;

/// <summary>
/// Cliente mínimo do Chrome DevTools Protocol (CDP) por WebSocket: chamadas com resposta, chamadas "dispare e esqueça" e eventos.
/// Só fala com o navegador que o próprio servidor abriu (127.0.0.1).
/// </summary>
internal sealed class CdpClient : IDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private int _nextId;
    private Task _receive = Task.CompletedTask;

    /// <summary>Evento do navegador: método e parâmetros. Roda na thread de leitura: precisa ser rápido.</summary>
    public event Action<string, JsonNode?>? Event;

    public bool IsOpen => _ws.State == WebSocketState.Open;

    public static async Task<CdpClient> ConnectAsync(string wsUrl, CancellationToken ct)
    {
        var client = new CdpClient();
        await client._ws.ConnectAsync(new Uri(wsUrl), ct);
        client._receive = Task.Run(client.ReceiveLoopAsync);
        return client;
    }

    /// <summary>Chama um comando e espera a resposta (o "result"). Erro do navegador vira exceção.</summary>
    public async Task<JsonNode?> CallAsync(string method, JsonObject? parameters = null, int timeoutMs = 15000)
    {
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await SendAsync(id, method, parameters);
            using var timeout = new CancellationTokenSource(timeoutMs);
            using var reg = timeout.Token.Register(() => tcs.TrySetException(new TimeoutException($"CDP {method}: sem resposta em {timeoutMs} ms")));
            return await tcs.Task;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Manda o comando sem esperar resposta (teclas, mouse, confirmação de quadro).</summary>
    public void Post(string method, JsonObject? parameters = null)
    {
        int id = Interlocked.Increment(ref _nextId);
        _ = SendAsync(id, method, parameters).ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task SendAsync(int id, string method, JsonObject? parameters)
    {
        var msg = new JsonObject { ["id"] = id, ["method"] = method };
        if (parameters is not null) msg["params"] = parameters;
        byte[] bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());

        await _sendLock.WaitAsync(_cts.Token);
        try
        {
            if (_ws.State != WebSocketState.Open) throw new InvalidOperationException("conexão CDP fechada");
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new ArrayBufferWriter<byte>(256 * 1024);
        var chunk = new byte[64 * 1024];
        try
        {
            while (!_cts.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                buffer.Clear();
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(new ArraySegment<byte>(chunk), _cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    buffer.Write(chunk.AsSpan(0, r.Count));
                } while (!r.EndOfMessage);

                JsonNode? msg;
                try { msg = JsonNode.Parse(buffer.WrittenSpan); }
                catch (Exception) { continue; }
                if (msg is null) continue;

                if (msg["id"] is JsonNode idNode && _pending.TryGetValue((int)idNode, out var tcs))
                {
                    if (msg["error"] is JsonNode err) tcs.TrySetException(new InvalidOperationException($"CDP: {err["message"]}"));
                    else tcs.TrySetResult(msg["result"]);
                }
                else if (msg["method"] is JsonNode m)
                {
                    try { Event?.Invoke((string)m!, msg["params"]); }
                    catch (Exception) { /* um tratador com erro não derruba a leitura */ }
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // fechou
        }
        finally
        {
            foreach (var p in _pending.Values) p.TrySetException(new InvalidOperationException("conexão CDP fechada"));
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { /* ignora */ }
        try { _ws.Abort(); _ws.Dispose(); } catch { /* ignora */ }
    }
}
