using System.Text.Json.Nodes;
using GameStream.Server.Input;
using GameStream.Server.Streaming;

namespace GameStream.Server.Web;

/// <summary>Teclado do modo web: as MESMAS teclas e regras do <see cref="InputInjector"/> (letras, números, setas, CTRL, SHIFT, ESC), enviadas só à página do navegador sem janela. Não há como chegar ao Windows.</summary>
public sealed class WebKeys
{
    private readonly Action<string, JsonObject> _send;
    private readonly HashSet<string> _down = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private long _sent;

    internal WebKeys(Action<string, JsonObject> send) => _send = send;

    public long TakeSent() { lock (_lock) { var s = _sent; _sent = 0; return s; } }

    public KeyOutcome Handle(string key, bool down)
    {
        if (string.IsNullOrEmpty(key) || !KeyMap.TryGet(key, out _)) return KeyOutcome.Rejected;
        key = key.ToUpperInvariant();
        lock (_lock)
        {
            bool isDown = _down.Contains(key);
            if (!down)
            {
                if (!isDown) return KeyOutcome.Ignored;
                _down.Remove(key);
                Dispatch(key, false);
                return KeyOutcome.Sent;
            }
            if (isDown) return KeyOutcome.Ignored;
            if (KeyPolicy.IsBlockedCombo(key, _down)) return KeyOutcome.Rejected;
            _down.Add(key);
            Dispatch(key, true);
            return KeyOutcome.Sent;
        }
    }

    public void ReleaseAll()
    {
        lock (_lock)
        {
            foreach (var k in _down.ToArray()) Dispatch(k, false);
            _down.Clear();
        }
    }

    /// <summary>Nome DOM (key, code) e código virtual de uma tecla da lista segura.</summary>
    internal static (string Key, string Code, int Vk) Describe(string key)
    {
        key = key.ToUpperInvariant();
        if (key.Length == 1)
        {
            char c = key[0];
            if (c is >= 'A' and <= 'Z') return (char.ToLowerInvariant(c).ToString(), "Key" + c, c);
            if (c is >= '0' and <= '9') return (key, "Digit" + c, c);
        }
        return key switch
        {
            "UP" => ("ArrowUp", "ArrowUp", 38),
            "DOWN" => ("ArrowDown", "ArrowDown", 40),
            "LEFT" => ("ArrowLeft", "ArrowLeft", 37),
            "RIGHT" => ("ArrowRight", "ArrowRight", 39),
            "SHIFT" => ("Shift", "ShiftLeft", 16),
            "CTRL" => ("Control", "ControlLeft", 17),
            "ESC" => ("Escape", "Escape", 27),
            _ => throw new ArgumentException("tecla fora da lista segura: " + key)
        };
    }

    private void Dispatch(string key, bool down)
    {
        var (k, code, vk) = Describe(key);
        int mods = (_down.Contains("CTRL") ? 2 : 0) | (_down.Contains("SHIFT") ? 8 : 0);
        var p = new JsonObject
        {
            ["type"] = down ? "rawKeyDown" : "keyUp",
            ["key"] = k,
            ["code"] = code,
            ["windowsVirtualKeyCode"] = vk,
            ["nativeVirtualKeyCode"] = vk,
            ["modifiers"] = mods
        };
        _sent++;
        _send("Input.dispatchKeyEvent", p);
    }
}

/// <summary>Mouse do modo web: mesmas regras do <see cref="MouseInjector"/> (só esquerdo/direito/movimento, caixas de exclusão, faixa preta descartada, soltar sempre permitido), enviado só à página.</summary>
public sealed class WebMouse : IMouseHandler
{
    private const int MoveIntervalMs = 8;
    private const int ClickHoldMs = 40;

    private readonly Action<string, JsonObject> _send;
    private readonly int _vw, _vh;
    private readonly Func<(int W, int H, FitMode Fit)> _canvas;
    private readonly IReadOnlyList<(double X, double Y, double W, double H)> _exclude;
    private readonly Func<long> _nowMs;
    private readonly Action<double, double>? _onPress;
    private readonly object _lock = new();
    private bool _leftDown, _rightDown;
    /// <summary>Botões apertados agora (para o log).</summary>
    public string HeldText => _leftDown && _rightDown ? "esquerdo+direito" : _leftDown ? "esquerdo" : _rightDown ? "direito" : "nenhum";
    private double _lastX, _lastY;
    private long _lastMoveAt = long.MinValue / 2;
    private long _sent, _rejected, _outside;

    internal WebMouse(Action<string, JsonObject> send, int viewportW, int viewportH,
        Func<(int W, int H, FitMode Fit)> canvas,
        IReadOnlyList<(double X, double Y, double W, double H)>? exclude = null, Func<long>? nowMs = null, Action<double, double>? onPress = null)
    {
        _onPress = onPress;
        _send = send; _vw = viewportW; _vh = viewportH; _canvas = canvas;
        _exclude = exclude ?? Array.Empty<(double, double, double, double)>();
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    public (long Sent, long Rejected, long Outside) TakeStats()
    {
        lock (_lock) { var r = (_sent, _rejected, _outside); _sent = _rejected = _outside = 0; return r; }
    }

    public MouseOutcome Handle(string? action, string? button, double x, double y)
    {
        bool right;
        switch ((button ?? "left").ToLowerInvariant())
        {
            case "left": right = false; break;
            case "right": right = true; break;
            default: return Count(MouseOutcome.Rejected);
        }
        string act = (action ?? "").ToLowerInvariant();
        if (act is not ("move" or "down" or "up" or "click")) return Count(MouseOutcome.Rejected);

        lock (_lock)
        {
            if (act == "up")
            {
                if (!Held(right)) return MouseOutcome.Ignored;
                Release(right);
                return Count(MouseOutcome.Sent);
            }

            foreach (var b in _exclude)
                if (x >= b.X && x <= b.X + b.W && y >= b.Y && y <= b.Y + b.H) return MouseOutcome.Ignored;

            var (cw, ch, fit) = _canvas();
            var mapped = StreamGeometry.MapToGame(cw, ch, _vw, _vh, fit, x, y);
            if (mapped is null) { _outside++; return MouseOutcome.Ignored; }
            double px = Math.Clamp(mapped.Value.X * _vw, 0, _vw - 1);
            double py = Math.Clamp(mapped.Value.Y * _vh, 0, _vh - 1);

            switch (act)
            {
                case "move":
                {
                    long now = _nowMs();
                    if (now - _lastMoveAt < MoveIntervalMs) return MouseOutcome.Ignored;
                    _lastMoveAt = now;
                    Dispatch("mouseMoved", px, py, null, Buttons());
                    break;
                }
                case "down":
                    if (Held(right)) return MouseOutcome.Ignored;
                    Press(px, py, right);
                    break;
                case "click":
                    Press(px, py, right);
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(ClickHoldMs);
                        lock (_lock) { if (Held(right)) Release(right); }
                    });
                    break;
            }
            return Count(MouseOutcome.Sent);
        }
    }

    public MouseOutcome Scroll(string? direction, double? x, double? y)
    {
        double dy = (direction ?? "").ToLowerInvariant() switch { "up" => -100, "down" => 100, _ => 0 };
        if (dy == 0) return Count(MouseOutcome.Rejected);
        lock (_lock)
        {
            double px = _lastX, py = _lastY;
            if (x is { } nx && y is { } ny)
            {
                var (cw, ch, fit) = _canvas();
                var mapped = StreamGeometry.MapToGame(cw, ch, _vw, _vh, fit, nx, ny);
                if (mapped is null) { _outside++; return MouseOutcome.Ignored; }
                px = Math.Clamp(mapped.Value.X * _vw, 0, _vw - 1);
                py = Math.Clamp(mapped.Value.Y * _vh, 0, _vh - 1);
            }
            else if (!_hasPoint) { px = _vw / 2.0; py = _vh / 2.0; } // nunca moveu: centro da página
            _lastX = px; _lastY = py; _hasPoint = true;
            _send("Input.dispatchMouseEvent", new JsonObject
            {
                ["type"] = "mouseWheel", ["x"] = Math.Round(px, 1), ["y"] = Math.Round(py, 1),
                ["deltaX"] = 0, ["deltaY"] = dy, ["buttons"] = Buttons()
            });
            return Count(MouseOutcome.Sent);
        }
    }

    public void ReleaseAll()
    {
        lock (_lock)
        {
            if (_leftDown) Release(false);
            if (_rightDown) Release(true);
        }
    }

    private bool Held(bool right) => right ? _rightDown : _leftDown;
    private int Buttons() => (_leftDown ? 1 : 0) | (_rightDown ? 2 : 0);

    private void Press(double x, double y, bool right)
    {
        _onPress?.Invoke(x, y);
        Dispatch("mouseMoved", x, y, null, Buttons());
        if (right) _rightDown = true; else _leftDown = true;
        Dispatch("mousePressed", x, y, right ? "right" : "left", Buttons());
    }

    private void Release(bool right)
    {
        if (right) _rightDown = false; else _leftDown = false;
        Dispatch("mouseReleased", _lastX, _lastY, right ? "right" : "left", Buttons());
    }

    private bool _hasPoint;

    private void Dispatch(string type, double x, double y, string? button, int buttons)
    {
        _lastX = x; _lastY = y; _hasPoint = true;
        var p = new JsonObject { ["type"] = type, ["x"] = Math.Round(x, 1), ["y"] = Math.Round(y, 1), ["buttons"] = buttons };
        if (button is not null) { p["button"] = button; p["clickCount"] = 1; }
        else p["button"] = _leftDown ? "left" : _rightDown ? "right" : "none"; // como o Puppeteer: movimento com botão apertado diz qual
        _send("Input.dispatchMouseEvent", p);
    }

    private MouseOutcome Count(MouseOutcome o)
    {
        if (o == MouseOutcome.Sent) _sent++; else if (o == MouseOutcome.Rejected) _rejected++;
        return o;
    }
}
