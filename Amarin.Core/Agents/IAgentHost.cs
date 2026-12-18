using Amarin.Tools;

namespace Amarin.Core;

internal interface IAgentHost
{
    /// <param name="notes">
    /// Пометки модели чата для маршрутизатора уровня. Null или пусто — обычное дело: сказать
    /// сверх задания бывает нечего. При наследовании модели чата (1.38.0) не используются.
    /// </param>
    Task<ToolResult> RunAsync(string prompt, string? notes, CancellationToken cancellationToken);

    Task<ToolResult> ContinueAsync(string agentId, string message, CancellationToken cancellationToken);

    Task<ToolResult> EscalateAsync(string agentId, CancellationToken cancellationToken);
}
