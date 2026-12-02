using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Tools;

namespace PersonalPcAgent.Execution;

public sealed class ToolRegistry : IToolRegistry
{
    private readonly Dictionary<string, IToolHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    public void Register(IToolHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentException.ThrowIfNullOrWhiteSpace(handler.Definition.Name);

        lock (_sync)
        {
            _handlers[handler.Definition.Name] = handler;
        }
    }

    public bool TryGetHandler(string toolName, out IToolHandler? handler)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            handler = null;
            return false;
        }

        lock (_sync)
        {
            return _handlers.TryGetValue(toolName, out handler);
        }
    }

    public IReadOnlyList<ToolDefinition> ListDefinitions()
    {
        lock (_sync)
        {
            return _handlers.Values.Select(h => h.Definition).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
