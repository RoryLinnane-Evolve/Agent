using Ragent.Agent.Messages;

namespace Ragent.Tooling;

public interface ITool {
    ToolInfo Info { get; }
    Task<Message> InvokeAsync(IReadOnlyList<ParamPair> args, CancellationToken ct = default);
}