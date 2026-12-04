namespace Pulse.Core.Query;

/// <summary>A span in waterfall order with its depth below the root (0 for roots).</summary>
public readonly record struct Placed<T>(T Span, int Depth);

/// <summary>
/// Orders the spans of a trace for a waterfall: depth-first, siblings by start
/// time then id. Parent ids come from clients, so the input may be anything: a
/// span whose parent is missing (not sent, not yet arrived, cut off by a limit)
/// becomes a root, and spans that only reach each other through a cycle are
/// still listed once, starting from the earliest of them.
/// </summary>
public static class SpanTree
{
    public static IReadOnlyList<Placed<T>> Order<T>(
        IReadOnlyList<T> spans, Func<T, long> id, Func<T, long?> parent, Func<T, DateTimeOffset> startedAt)
    {
        ArgumentNullException.ThrowIfNull(spans);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(startedAt);

        var byStart = spans.OrderBy(startedAt).ThenBy(id).ToList();
        var known = new HashSet<long>();
        foreach (var span in byStart)
        {
            known.Add(id(span));
        }

        var children = new Dictionary<long, List<T>>();
        var roots = new List<T>();
        foreach (var span in byStart)
        {
            if (parent(span) is { } parentId && parentId != id(span) && known.Contains(parentId))
            {
                if (!children.TryGetValue(parentId, out var list))
                {
                    children[parentId] = list = [];
                }

                list.Add(span); // already in start order
            }
            else
            {
                roots.Add(span);
            }
        }

        var ordered = new List<Placed<T>>(byStart.Count);
        var visited = new HashSet<long>();
        var stack = new Stack<Placed<T>>();

        void Walk(T root)
        {
            stack.Push(new Placed<T>(root, 0));
            while (stack.TryPop(out var current))
            {
                if (!visited.Add(id(current.Span)))
                {
                    continue; // a duplicate id, or the way back round a cycle
                }

                ordered.Add(current);
                if (children.TryGetValue(id(current.Span), out var below))
                {
                    for (var i = below.Count - 1; i >= 0; i--)
                    {
                        stack.Push(new Placed<T>(below[i], current.Depth + 1));
                    }
                }
            }
        }

        foreach (var root in roots)
        {
            Walk(root);
        }

        foreach (var span in byStart)
        {
            if (!visited.Contains(id(span)))
            {
                Walk(span); // only reachable through a cycle
            }
        }

        return ordered;
    }
}
