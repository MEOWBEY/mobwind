using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Passes;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // These are native representation facts, never numbers guessed from the
    // reference-sharing ABI. If consumed as ordinary data they remain a gap.
    private enum RuntimeExtent { Value, PlusFifteen, StackAligned }
    private sealed class SRuntimeExtent(TypeSig type, RuntimeExtent form) : Sem
    {
        public TypeSig Type = type;
        public RuntimeExtent Form = form;
    }
    private readonly Dictionary<Node, HVar> _runtimeValueTemps = [];

    private static bool HasRuntimeValueParameter(TypeSig type) => type switch
    {
        GenericParamSig parameter => RuntimeSizedParameters?.Contains(parameter.Parameter) == true,
        GenericInstSig instance => instance.Arguments.Any(HasRuntimeValueParameter),
        PointerSig pointer => HasRuntimeValueParameter(pointer.ElementType),
        ByRefSig reference => HasRuntimeValueParameter(reference.ElementType),
        SzArraySig array => HasRuntimeValueParameter(array.ElementType),
        ArraySig array => HasRuntimeValueParameter(array.ElementType),
        _ => false,
    };

    private Sem? RuntimeSizedSem(Node node)
    {
        if (RuntimeSizedParameters is not { Count: > 0 }) return null;
        if (RuntimeRepresentationSem(node) is { } representation) return representation;
        if (node.Op == Op.Load && node.Type == VT.I32 && node.In.Length == 1)
        {
            AddressParts address = Decompose(node.In[0]);
            if (address.Index == null && _p.Klass.StackSlotSize >= 0 && address.Offset == _p.Klass.StackSlotSize && address.Base != null &&
                MetadataInput(address.Base, new HashSet<Node>()) is SKlass klass &&
                HasRuntimeValueParameter(klass.Type) &&
                (klass.Type is GenericParamSig || klass.Type.IsValueType))
                return new SRuntimeExtent(klass.Type, RuntimeExtent.Value);
            return null;
        }
        if (node.Op == Op.ZExt && node.Type == VT.I64 && node.In[0].Type == VT.I32 &&
            Eval(node.In[0]) is SRuntimeExtent size) return size;
        if (node.Type is not (VT.I64 or VT.I32) || node.In.Length != 2) return null;
        if (node.Op == Op.Add && node.In[1].IsConstValue(15) &&
            Eval(node.In[0]) is SRuntimeExtent { Form: RuntimeExtent.Value } bytes)
            return new SRuntimeExtent(bytes.Type, RuntimeExtent.PlusFifteen);
        if (node.Op == Op.And && node.In[1].IsConst &&
            (node.Type == VT.I64 && node.In[1].UImm is 0x1FFFFFFF0UL or 0xFFFFFFFFFFFFFFF0UL ||
             node.Type == VT.I32 && (uint)node.In[1].UImm == 0xFFFFFFF0u) &&
            Eval(node.In[0]) is SRuntimeExtent { Form: RuntimeExtent.PlusFifteen } rounded)
            return new SRuntimeExtent(rounded.Type, RuntimeExtent.StackAligned);
        if (node.Type != VT.I64) return null;
        if (node.Op == Op.Sub &&
            (StackOffsetOf(node.In[0], 0) != null || _runtimeValueTemps.ContainsKey(node.In[0])) &&
            Eval(node.In[1]) is SRuntimeExtent { Form: RuntimeExtent.StackAligned } extent)
        {
            if (!_runtimeValueTemps.TryGetValue(node, out HVar? variable))
            {
                variable = _h.NewLocal(extent.Type, "genericValue");
                variable.AddressTaken = true;
                _runtimeValueTemps.Add(node, variable);
            }
            // No initializing assignment here. Original memset/copy/invoker
            // writes must establish the value at their original program points.
            return new SRef(new HLocal(variable) { Type = extent.Type }, extent.Type);
        }
        return null;
    }

    private bool TryEmitRuntimeSizedBlock(Node call, BlockOp operation)
    {
        if (Eval(operation.Size) is not SRuntimeExtent { Form: RuntimeExtent.Value } size ||
            !operation.IsCopy && !operation.Operand.IsConstValue(0)) return false;
        HExpr? target = LocationOf(operation.Destination, size.Type);
        if (target?.Type?.Key != size.Type.Key) return false;
        HExpr? value = operation.IsCopy ? LocationOf(operation.Operand, size.Type) : DefaultOf(size.Type);
        if (value?.Type?.Key != size.Type.Key) return false;
        Emit(new HAssign(target, value), call.Addr);
        _provenRuntimeBlocks[call] = new(operation, call.In.ToArray(), size.Type);
        _h.Notes.Add($"Original whole runtime-sized {size.Type.DisplayName} {(operation.IsCopy ? "copy" : "initialization")} retained at 0x{call.Addr:X}");
        return true;
    }

    private void CheckRuntimeValueInitialization()
    {
        if (_runtimeValueTemps.Count == 0) return;
        var variables = _runtimeValueTemps.Values.ToHashSet();
        var predecessors = _h.Blocks.ToDictionary(b => b, _ => new List<HBlock>());
        IEnumerable<HBlock> Successors(HBlock block) => block.Statements.LastOrDefault() switch
        {
            HJump jump => [jump.Target],
            HBranch branch => [branch.WhenTrue, branch.WhenFalse],
            HSwitch table => table.Targets.Append(table.Default),
            _ => [],
        };
        foreach (HBlock block in _h.Blocks)
            foreach (HBlock target in Successors(block)) predecessors[target].Add(block);
        var roots = _h.TryRegions.Values.Select(r => r.HandlerEntry).ToHashSet();
        if (_h.Blocks.Count != 0) roots.Add(_h.Blocks[0]);
        var input = _h.Blocks.ToDictionary(b => b, _ => new HashSet<HVar>(variables));
        var output = _h.Blocks.ToDictionary(b => b, _ => new HashSet<HVar>(variables));
        bool changed;
        do
        {
            changed = false;
            foreach (HBlock block in _h.Blocks)
            {
                var assigned = roots.Contains(block) || predecessors[block].Count == 0 ? new HashSet<HVar>() : new HashSet<HVar>(variables);
                foreach (HBlock before in predecessors[block]) assigned.IntersectWith(output[before]);
                if (!input[block].SetEquals(assigned)) { input[block] = new(assigned); changed = true; }
                foreach (HStmt statement in block.Statements)
                    if (statement is HAssign { Target: HLocal local } && variables.Contains(local.Variable)) assigned.Add(local.Variable);
                if (!output[block].SetEquals(assigned)) { output[block] = assigned; changed = true; }
            }
        } while (changed);
        foreach (HBlock block in _h.Blocks)
        {
            var assigned = new HashSet<HVar>(input[block]);
            foreach (HStmt statement in block.Statements)
            {
                void Read(HExpr expression)
                {
                    if (expression is HLocal local && variables.Contains(local.Variable) && !assigned.Contains(local.Variable))
                        Problem($"runtime-sized native temporary {local.Variable.Name} is read or escapes before an original whole-value write in L{block.Id}");
                }
                if (statement is HAssign { Target: HLocal local } assignment && variables.Contains(local.Variable))
                {
                    FinallyFolding.Visit(assignment.Value, Read);
                    assigned.Add(local.Variable);
                }
                else FinallyFolding.Visit(statement, Read);
            }
        }
    }
}
