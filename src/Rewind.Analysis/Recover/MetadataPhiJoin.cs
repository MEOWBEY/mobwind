using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

/// <summary>
/// Joins metadata identities without turning them into managed integers. Every reachable input must have
/// the same identity; unknown inputs, ungrounded cycles, malformed merges and oversized proofs are rejected.
/// The supplied projection describes only immutable metadata and does not evaluate arbitrary machine IR.
/// </summary>
internal static class MetadataPhiJoin
{
    internal static bool Known(Sem? value) => value is SKlass or SType ||
        value is SConstrained { Target: { } target } && Known(target) ||
        value is SFieldInfo field && (field.DeclaringType == null ||
            ReferenceEquals(field.DeclaringType.Definition, field.Field.DeclaringType)) ||
        value is SMethodCode code && (code.Inst == null || ReferenceEquals(code.Method, code.Inst.Method)) ||
        value is SMethod method && (method.Inst == null || ReferenceEquals(method.Method, method.Inst.Method)) ||
        value is SRgctx { Items.Count: > 0 };

    internal static bool Same(Sem left, Sem right) => (left, right) switch
    {
        (SKlass a, SKlass b) => a.Type.Key == b.Type.Key,
        (SType a, SType b) => a.Type.Key == b.Type.Key,
        (SConstrained { Target: { } a } leftConstraint, SConstrained { Target: { } b } rightConstraint) =>
            leftConstraint.On.Key == rightConstraint.On.Key && Same(a, b),
        (SFieldInfo a, SFieldInfo b) => ReferenceEquals(a.Field, b.Field) &&
            a.DeclaringType?.Key == b.DeclaringType?.Key,
        (SMethodCode a, SMethodCode b) => ReferenceEquals(a.Method, b.Method) &&
            (a.Inst == null && b.Inst == null || a.Inst != null && b.Inst != null &&
             ReferenceEquals(a.Inst.Method, b.Inst.Method) && Arguments(a.Inst.ClassArguments, b.Inst.ClassArguments) &&
             Arguments(a.Inst.MethodArguments, b.Inst.MethodArguments)),
        (SMethod a, SMethod b) => ReferenceEquals(a.Method, b.Method) &&
            (a.Inst == null && b.Inst == null || a.Inst != null && b.Inst != null &&
             ReferenceEquals(a.Inst.Method, b.Inst.Method) && Arguments(a.Inst.ClassArguments, b.Inst.ClassArguments) &&
             Arguments(a.Inst.MethodArguments, b.Inst.MethodArguments)),
        (SRgctx a, SRgctx b) => a.Items.Count != 0 && ReferenceEquals(a.Items, b.Items) &&
            Arguments(a.ClassArguments, b.ClassArguments) && Arguments(a.MethodArguments, b.MethodArguments),
        _ => false,
    };

    private static bool Arguments(TypeSig[] a, TypeSig[] b) => a.Length == b.Length && a.Zip(b).All(pair => pair.First.Key == pair.Second.Key);

    internal static Sem? Resolve(Node phi, int pointerBytes, Func<Node, Func<Node, Sem?>, Sem?> describe, bool allowNonPhi = false)
    {
        if (pointerBytes is not (4 or 8) || phi.Type.Bytes() != pointerBytes) return null;
        if (phi.Op == Op.Phi ? phi.In.Length == 0 : !allowNonPhi) return null;
        var known = new Dictionary<Node, Sem?>();
        var active = new HashSet<Node>();
        int visited = 0;
        Sem? Visit(Node node)
        {
            if (known.TryGetValue(node, out Sem? cached)) return cached;
            if (++visited > 256 || active.Count >= 64 || node.Dead || node.Type.Bytes() != pointerBytes || !active.Add(node)) return null;
            Sem? result = null;
            if (node.Op == Op.Phi)
            {
                result = JoinPhis(node);
            }
            else result = describe(node, Visit);
            active.Remove(node);
            if (!Known(result)) result = null;
            known[node] = result;
            return result;
        }
        Sem? JoinPhis(Node first)
        {
            var pending = new Stack<Node>();
            var phis = new HashSet<Node>();
            var reverse = new Dictionary<Node, List<Node>>();
            var grounded = new HashSet<Node>();
            Sem? same = null;
            pending.Push(first);
            while (pending.TryPop(out Node? current))
            {
                if (!phis.Add(current)) continue;
                if ((!ReferenceEquals(current, first) && ++visited > 256) || current.Dead ||
                    current.Type != first.Type || current.Block == null || current.In.Length == 0 ||
                    current.In.Length != current.Block.Preds.Count || !current.Block.Phis.Contains(current)) return null;
                foreach (Node input in current.In)
                {
                    if (input.Op == Op.Phi)
                    {
                        pending.Push(input);
                        if (!reverse.TryGetValue(input, out List<Node>? users)) reverse[input] = users = [];
                        users.Add(current);
                        continue;
                    }
                    Sem? meaning = Visit(input);
                    if (!Known(meaning) || same != null && !Same(same, meaning!)) return null;
                    same ??= meaning;
                    grounded.Add(current);
                }
            }
            if (same == null) return null;
            // Propagate evidence backwards through the phi inputs. Every component
            // must reach a proved non-phi source; a seed in one arm cannot justify
            // a separate self-sustaining cycle in another arm.
            var ready = new Queue<Node>(grounded);
            while (ready.TryDequeue(out Node? current))
                if (reverse.TryGetValue(current, out List<Node>? users))
                    foreach (Node user in users)
                        if (grounded.Add(user)) ready.Enqueue(user);
            if (grounded.Count != phis.Count) return null;
            foreach (Node current in phis) known[current] = same;
            return same;
        }
        return Visit(phi);
    }
}
