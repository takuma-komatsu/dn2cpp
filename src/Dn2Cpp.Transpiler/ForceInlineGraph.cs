using System.Text;

namespace Dn2Cpp;

// GCC can turn a known method address into a direct call and rejects recursive
// always_inline calls. Track only named references between forced native bodies.
internal sealed class ForceInlineGraph
{
    private sealed class Node(string symbol)
    {
        public readonly string Symbol = symbol;
        public readonly HashSet<Node> Targets = new();
        public readonly List<Node> Sources = new();
    }

    private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);

    public void Record(MethodInfo caller, MethodInfo callee)
    {
        if (MethodCompiler.InliningOf(caller) != MethodInlining.ForceInline
            || MethodCompiler.InliningOf(callee) != MethodInlining.ForceInline)
            return;
        var from = NodeFor(caller.CppName);
        var to = NodeFor(callee.CppName);
        if (from.Targets.Add(to))
            to.Sources.Add(from);
    }

    private Node NodeFor(string symbol)
    {
        if (!_nodes.TryGetValue(symbol, out var node))
            _nodes.Add(symbol, node = new Node(symbol));
        return node;
    }

    public HashSet<string> CyclicSymbols()
    {
        // Finishing order followed backwards on the transposed graph gives each
        // strongly connected component. Both walks use a bounded managed worklist.
        var visited = new HashSet<Node>();
        var finished = new List<Node>();
        var pending = new Stack<(Node Node, bool Finish)>();
        foreach (var start in _nodes.Values)
        {
            if (visited.Contains(start))
                continue;
            pending.Push((start, false));
            while (pending.Count != 0)
            {
                var (node, finish) = pending.Pop();
                if (finish)
                    finished.Add(node);
                else if (visited.Add(node))
                {
                    pending.Push((node, true));
                    foreach (var target in node.Targets)
                        if (!visited.Contains(target))
                            pending.Push((target, false));
                }
            }
        }

        visited.Clear();
        var component = new List<Node>();
        var cyclic = new HashSet<string>(StringComparer.Ordinal);
        for (int i = finished.Count - 1; i >= 0; i--)
        {
            var start = finished[i];
            if (!visited.Add(start))
                continue;
            component.Clear();
            component.Add(start);
            for (int j = 0; j < component.Count; j++)
                foreach (var caller in component[j].Sources)
                    if (visited.Add(caller))
                        component.Add(caller);
            if (component.Count > 1 || start.Targets.Contains(start))
                foreach (var member in component)
                    cyclic.Add(member.Symbol);
        }
        return cyclic;
    }

    public static void AppendDefinition(StringBuilder header, string body, bool inForceInlineCycle)
    {
        if (inForceInlineCycle)
        {
            // Only the declaration line is rewritten. Comments and string literals
            // may contain user text, including the spelling of the qualifier.
            const string qualifier = MethodCompiler.ForceInlineQualifier;
            int offset = body.IndexOf("\n" + qualifier, StringComparison.Ordinal) + 1;
            if (offset == 0 && !body.StartsWith(qualifier, StringComparison.Ordinal))
                throw new InvalidOperationException("Missing force-inline method definition.");
            header.Append(body, 0, offset);
            header.Append("inline ");
            int rest = offset + qualifier.Length;
            header.Append(body, rest, body.Length - rest);
            header.AppendLine();
        }
        else
            header.AppendLine(body);
    }
}
