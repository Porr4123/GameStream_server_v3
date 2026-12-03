namespace GameStream.Server.Input;

/// <summary>Quem recebe o mouse do celular: a janela do Windows (<see cref="MouseInjector"/>) ou o Chrome sem janela (modo web).</summary>
public interface IMouseHandler
{
    MouseOutcome Handle(string? action, string? button, double x, double y);
    /// <summary>Gira a roda do mouse um "clique" (direction "up"/"down"). x,y (0..1 do quadro) opcionais: sem eles usa o último ponto.</summary>
    MouseOutcome Scroll(string? direction, double? x, double? y);
    void ReleaseAll();
    (long Sent, long Rejected, long Outside) TakeStats();
}
