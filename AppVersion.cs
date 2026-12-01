using System.Reflection;

namespace GameStream.Server;

/// <summary>Versão do servidor (vem do &lt;Version&gt; do .csproj; o SDK acrescenta o commit do git, se houver).</summary>
public static class AppVersion
{
    public static string Current { get; } =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(AppVersion).Assembly.GetName().Version?.ToString() ?? "?";
}
