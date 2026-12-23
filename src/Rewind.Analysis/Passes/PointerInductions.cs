using Rewind.Analysis.Ir;

namespace Rewind.Analysis.Passes;

/// <summary>
/// A loop that walks an array with a pointer instead of an index: "p = &amp;array[n]; ... x = *p; p -= 8" where
/// the program said "x = array[i]; i--". Merged around the loop, p is the array plus a number of bytes that moves
/// on by a constant each way round, so it reads as an object indexed by a number of bytes.
///
/// Where p starts as "base + i0 * size + c" (made before the loop) and moves on only by multiples of size, it is
/// "base + I * size + c" with I a number that starts at i0 and moves by those multiples divided by size: the same
/// address on every way at every time. p is replaced by that address, made at the top of the loop from a new merged
/// index, and what is read or written through it is an element again.
/// </summary>
public static class PointerInductions
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_POINTER_INDUCTIONS") != null;

    /// <summary>Where an array's elements begin (64-bit: object header, bounds, length).</summary>
    private const long ArrayData = 32;

    public static bool Run(Function fn)
    {
        if (Disabled || !fn.Params.TryGetValue(fn.Regs.StackPointer, out Node? sp0)) return false;
        Cfg? cfg = null;
        Dictionary<Node, List<Node>>? users = null;
        bool changed = false;
        foreach (Block h in fn.Blocks.ToList())
            foreach (Node p in h.Phis.ToList())
            {
                if (p.Dead || p.Type != VT.I64 || p.In.Length != h.Preds.Count || p.In.Length < 2) continue;
                if (Shape(p) is not var (init, steps)) continue;
                if (Parts(init) is not var (holder, index, size, constant)) continue;
                // (Not stack memory: what is read there is told by other means. And past an array's header: a
                // reference into elements - a span's - moved on is no object indexed, and is read as it is.)
                if (Stack(holder, sp0) || constant < ArrayData) continue;
                // (An object: an argument, something read from memory, a call's result or a merge of such - not a
                // number widened or computed, an offset that steps through an array read elsewhere.)
                if (holder.Op is not (Op.Param or Op.Load or Op.Proj or Op.Phi)) continue;
                long unit = index != null ? size : steps.Where(s => s != null).Select(s => Math.Abs(s!.Value)).Aggregate(0L, Gcd);
                if (unit <= 0 || unit > 4096 || steps.Any(s => s != null && s.Value % unit != 0)) continue;
                cfg ??= new Cfg(fn);
                // What the address is made of must be there at the top of the loop.
                if (!Available(cfg, holder, h) || (index != null && !Available(cfg, index, h))) continue;
                users ??= Users(fn);
                Rewrite(fn, h, p, steps, holder, index, unit, constant, users);
                changed = true;
            }
        if (changed) DeadCode.Run(fn);
        return changed;
    }

    private static (Node Init, long?[] Steps)? Shape(Node p)
    {
        Node? init = null;
        var steps = new long?[p.In.Length];
        bool moves = false;
        for (int k = 0; k < p.In.Length; k++)
        {
            Node input = p.In[k];
            if (input.Op == Op.Add && input.Type == VT.I64 && ReferenceEquals(input.In[0], p) && input.In[1].IsConst)
            {
                steps[k] = IrBuilder.SImm(input.In[1]);
                moves = true;
            }
            else if (input.Op == Op.Add && input.Type == VT.I64 && ReferenceEquals(input.In[1], p) && input.In[0].IsConst)
            {
                steps[k] = IrBuilder.SImm(input.In[0]);
                moves = true;
            }
            else if (ReferenceEquals(input, p)) steps[k] = 0;
            else if (init == null || ReferenceEquals(init, input)) init = input;
            else return null;
        }
        return init != null && moves && !init.IsConst ? (init, steps) : null;
    }

    private static (Node Holder, Node? Index, long Size, long Constant)? Parts(Node init)
    {
        var terms = new List<(Node Node, long Scale)>();
        long constant = 0;
        var work = new Stack<(Node Node, long Scale)>();
        work.Push((init, 1));
        int budget = 24;
        while (work.Count > 0)
        {
            if (budget-- <= 0) return null;
            var (n, k) = work.Pop();
            if (n.IsConst) constant += k * IrBuilder.SImm(n);
            else if (n.Op == Op.Add && n.Type == VT.I64)
            {
                work.Push((n.In[0], k));
                work.Push((n.In[1], k));
            }
            else if (n.Op == Op.Mul && n.Type == VT.I64 && n.In[1].IsConst) work.Push((n.In[0], k * IrBuilder.SImm(n.In[1])));
            else if (n.Op == Op.Shl && n.Type == VT.I64 && n.In[1].IsConst && n.In[1].UImm < 32) work.Push((n.In[0], k << (int)n.In[1].UImm));
            else terms.Add((n, k));
        }
        Node? holder = null, index = null;
        long size = 0;
        foreach (var (n, k) in terms)
        {
            if (k == 1 && holder == null) holder = n;
            else if (index == null && k > 0 && n.Type == VT.I64) (index, size) = (n, k);
            else return null;
        }
        return holder == null ? null : (holder, index, size, constant);
    }

    private static bool Stack(Node n, Node sp0)
    {
        for (int guard = 0; guard < 8 && n.Op == Op.Add && n.In[1].IsConst; guard++) n = n.In[0];
        return ReferenceEquals(n, sp0);
    }

    private static bool Available(Cfg cfg, Node n, Block h) =>
        n.IsConst || n.Op == Op.Param || (n.Block != null && !ReferenceEquals(n.Block, h) && cfg.IsReachable(n.Block) && cfg.Dominates(n.Block, h));

    private static long Gcd(long a, long b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return Math.Abs(a);
    }

    private static void Rewrite(Function fn, Block h, Node p, long?[] steps, Node holder, Node? index, long unit, long constant,
        Dictionary<Node, List<Node>> users)
    {
        Node Const(long value)
        {
            Node c = fn.NewNode(Op.Const, VT.I64, null);
            c.Imm = value;
            return c;
        }
        Node counter = fn.NewNode(Op.Phi, VT.I64, h, new Node[p.In.Length]);
        counter.Addr = p.Addr;
        for (int k = 0; k < p.In.Length; k++)
        {
            if (steps[k] is not long step)
            {
                counter.In[k] = index ?? Const(0);
                continue;
            }
            if (step == 0)
            {
                counter.In[k] = counter;
                continue;
            }
            Block pred = h.Preds[k];
            Node moved = fn.NewNode(Op.Add, VT.I64, pred, counter, Const(step / unit));
            moved.Addr = pred.Terminator?.Addr ?? p.Addr;
            int at = pred.Nodes.Count;
            if (at != 0 && pred.Nodes[^1].IsTerminator) at--;
            pred.Nodes.Insert(at, moved);
            counter.In[k] = moved;
        }
        h.Phis.Add(counter);
        Node scaled = fn.NewNode(Op.Mul, VT.I64, h, counter, Const(unit));
        Node sum = fn.NewNode(Op.Add, VT.I64, h, holder, scaled);
        Node address = constant == 0 ? sum : fn.NewNode(Op.Add, VT.I64, h, sum, Const(constant));
        var made = constant == 0 ? new[] { scaled, sum } : new[] { scaled, sum, address };
        foreach (Node m in made) m.Addr = p.Addr;
        h.Nodes.InsertRange(0, made);
        if (users.TryGetValue(p, out List<Node>? list))
            foreach (Node u in list)
                for (int k = 0; k < u.In.Length; k++)
                    if (ReferenceEquals(u.In[k], p)) u.In[k] = address;
        p.Dead = true;
        h.Phis.Remove(p);
    }

    private static Dictionary<Node, List<Node>> Users(Function fn)
    {
        var users = new Dictionary<Node, List<Node>>();
        foreach (Block b in fn.Blocks)
            foreach (Node n in b.Phis.Concat(b.Nodes))
                if (!n.Dead)
                    foreach (Node input in n.In)
                    {
                        if (!users.TryGetValue(input, out List<Node>? list)) users[input] = list = [];
                        list.Add(n);
                    }
        return users;
    }
}
