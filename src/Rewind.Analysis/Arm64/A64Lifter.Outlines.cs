using Rewind.Analysis.Ir;
using Rewind.Analysis.X64;
using Rewind.Binary;

namespace Rewind.Analysis.Arm64;

public sealed partial class A64Lifter
{
    private readonly Dictionary<Block, ulong> _outlineCalls = [];
    private readonly HashSet<Block> _outlineReturns = [];

    /// <summary>
    /// Expand one complete native outline in a caller with no exception table. There is no managed-method
    /// substitution: every original instruction, branch, store, hidden argument and result lane survives.
    /// One outline per caller avoids merging the separate lifetimes of different reused native frames.
    /// </summary>
    private void ExpandOutline(A64Cfg caller, Dictionary<Block, A64Block> rawOf)
    {
        if (_image.Arch != CpuArch.Arm64 || Environment.GetEnvironmentVariable("REWIND_NO_INLINE") == "1" ||
            _ctx.ExceptionInfo(caller.Start) != null ||
            _image is ElfImage elf && elf.ExceptionTableOf(caller.Start) != null)
            return;

        foreach (var (site, original) in rawOf.ToArray())
        {
            // SwitchIndex searches its entire raw block for the table load. Splitting that block at a
            // BL could strand a callee-saved table/index producer before the new switch suffix.
            if (original.End == BlockEnd.Switch) continue;
            for (int k = 0; k < original.Instructions.Count; k++)
            {
                A64Instruction call = original.Instructions[k];
                bool last = k == original.Instructions.Count - 1;
                if (call.Op != A64Op.Bl || call.Target == caller.Start ||
                    call.Target >= caller.Start && call.Target < caller.Limit ||
                    last && original.End != BlockEnd.FallThrough ||
                    !_ctx.ShouldInline(call.Target) ||
                    Arm64OutlinedBody.Read(_ctx, call.Target) is not { } body)
                    continue;

                // A direct BL enters with its real LR. The wrapper's original frame stores and restores
                // it, along with the callee-saved registers and SP, just as in the native execution.
                var prefix = new A64Block
                {
                    Start = original.Start,
                    Instructions = original.Instructions.GetRange(0, k + 1),
                    End = BlockEnd.InlinedCall,
                };
                var oldSuccessors = site.Succs.ToArray();
                Block continuation;
                if (last)
                {
                    if (oldSuccessors.Length != 1) continue;
                    continuation = oldSuccessors[0];
                }
                else
                {
                    var remainder = new A64Block
                    {
                        Start = call.NextAddress,
                        Instructions = original.Instructions.GetRange(k + 1, original.Instructions.Count - k - 1),
                        End = original.End,
                        Successors = original.Successors,
                    };
                    continuation = Add(remainder);
                    foreach (Block successor in oldSuccessors) Link(continuation, successor);
                }
                foreach (Block successor in oldSuccessors) successor.Preds.Remove(site);
                site.Succs.Clear();
                site.End = call.NextAddress;
                rawOf[site] = prefix;

                var copies = new Dictionary<ulong, Block>();
                foreach (A64Block raw in body.Blocks)
                {
                    if (raw.EndAddress > raw.Start) _fn.InlinedRanges.Add((raw.Start, raw.EndAddress));
                    copies.Add(raw.Start, Add(raw));
                }
                foreach (A64Block raw in body.Blocks)
                {
                    Block pasted = copies[raw.Start];
                    foreach (ulong successor in raw.Successors) Link(pasted, copies[successor]);
                    if (raw.End == BlockEnd.Return)
                    {
                        Link(pasted, continuation);
                        _outlineReturns.Add(pasted);
                    }
                }
                Link(site, copies[body.Start]);
                _outlineCalls.Add(site, call.NextAddress);
                return;
            }
        }

        Block Add(A64Block raw)
        {
            var block = new Block { Id = _fn.Blocks.Count, Start = raw.Start, End = raw.EndAddress };
            _fn.Blocks.Add(block);
            rawOf.Add(block, raw);
            return block;
        }

        static void Link(Block from, Block to)
        {
            from.Succs.Add(to);
            to.Preds.Add(from);
        }
    }
}
