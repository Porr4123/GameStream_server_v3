namespace GameStream.Server.Input;

/// <summary>Quem recebe o mouse do celular: a janela do Windows (<see cref="MouseInjector"/>) ou o Chrome sem janela (modo web).</summary>
public interface IMouseHandler
{
    MouseOutcome Handle(string? action, string? button, double x, double y);
    void ReleaseAll();
    (long Sent, long Rejected, long Outside) TakeStats();
}
