using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // A peek may have kept the old expression inside an address before its native value was saved.
    // Bind that expression to its own SSA capture, never to an unrelated later read of the same field.
    private readonly Dictionary<Node, (HExpr Before, HExpr Saved)> _capturedValues = [];
    private readonly HashSet<Node> _capturedReferences = [];

    // A pointer computation saved at its native definition also needs its original value
    // ingredients saved. A single-use load would otherwise remain folded into an SRef even
    // though that address survives later writes/calls. Capture the real producer, not &field
    // or &array[index], so this introduces no early null/bounds observation.
    private void PlanMaterializedAddressInputs(HashSet<Node> speculative)
    {
        var pending = new Stack<Node>(_materialize.Where(node =>
            node.Type == VT.I64 && node.Op is Op.Add or Op.Sub));
        var seen = new HashSet<Node>();
        while (pending.TryPop(out Node? node))
        {
            if (!seen.Add(node) || node.Dead || speculative.Contains(node)) continue;
            if (node.Op == Op.Load || node.Op == Op.Proj && node.In is [{ Op: Op.Call }])
            {
                _materialize.Add(node);
                continue;
            }
            // A phi owns the value arriving on this path; its predecessor producers must
            // not be evaluated here. A call's arguments do not supply its result identity.
            if (node.Op is Op.Phi or Op.Param or Op.SlotValue or Op.Call or Op.TailCall) continue;
            foreach (Node input in node.In) pending.Push(input);
        }
    }

    /// <summary>
    /// A selected address keeps its ingredients at the native definition. Taking &array[index] or &obj.field
    /// here would add an early bounds/null check, so keep the existing values of array/index/obj instead.
    /// No memory read or call is introduced by this operation.
    /// </summary>
    private bool SnapshotReferenceAddress(Node node, SRef reference, bool looked, out SRef snapshot)
    {
        snapshot = reference;
        bool Reject(string reason)
        {
            if (ProblemTrace != null && "reference address inputs were not captured at their native definition".Contains(ProblemTrace, StringComparison.Ordinal))
                Console.Error.WriteLine($"reference snapshot proof: method={_h.Method.FullName}; node=%{node.Id}; native=0x{node.Addr:X}; op={node.Op}; reason={reason}; location={HirPrinter.Print(reference.Location, _h)}");
            return false;
        }
        if (node.Dead) return Reject("dead native definition");
        HExpr location = reference.Location;
        if (location is HLocal or HArg || _capturedReferences.Contains(node))
        {
            _capturedReferences.Add(node);
            return true;
        }
        if (location is not (HField or HElement or HDeref) || (looked && _heldProblems.ContainsKey(node)))
            return Reject("unsupported location or unresolved peek");
        bool peekOnly = looked && Held(node);

        var saved = new Dictionary<HExpr, HExpr?>();
        var visited = new HashSet<Node>();
        var pending = new Stack<Node>(node.In);
        int budget = 512;
        while (pending.Count > 0)
        {
            Node input = pending.Pop();
            if (!visited.Add(input)) continue;
            if (--budget < 0 || input.Dead) return Reject($"unproved native ingredient %{input.Id} ({input.Op})");
            if (_capturedValues.TryGetValue(input, out var capture))
            {
                // A phi owns its current value; following its other paths would use a sibling definition.
                if (Held(input)) continue;
                if (saved.TryGetValue(capture.Before, out HExpr? prior) && !ReferenceEquals(prior, capture.Saved))
                    saved[capture.Before] = null;
                else saved[capture.Before] = capture.Saved;
                continue;
            }
            if (input.Op is Op.Phi or Op.Param or Op.Load or Op.Proj or Op.SlotValue) continue;
            foreach (Node part in input.In) pending.Push(part);
        }

        bool ambiguous = false;
        HExpr? Replacement(HExpr expression)
        {
            if (!saved.TryGetValue(expression, out HExpr? held)) return null;
            if (held == null) ambiguous = true;
            return held;
        }
        var components = new Dictionary<HExpr, HExpr>();
        bool Component(HExpr expression)
        {
            if (expression.Type == null) return Reject("untyped address ingredient");
            HExpr copy = HirCopy.Of(expression, Replacement);
            if (ambiguous || !AddressIngredient(copy, 0)) return Reject($"uncaptured or ambiguous ingredient {HirPrinter.Print(copy, _h)}");
            components[expression] = copy;
            return true;
        }
        bool Location(HExpr expression, int depth)
        {
            if (depth > 32 || expression.Type == null) return false;
            return expression switch
            {
                HLocal or HArg => true,
                HField { Object: null } => true,
                HField { Object: { } owner } => IsStructType(owner.Type)
                    ? Location(owner, depth + 1) : Component(owner),
                HElement element => Component(element.Array) && Component(element.Index),
                HDeref dereference => Component(dereference.Pointer),
                _ => false,
            };
        }
        if (!Location(location, 0)) return Reject("location ingredients are not frozen");
        if (peekOnly && !components.Values.All(Plain)) return Reject("peeked reference has non-plain ingredient");
        if (components.Count == 0)
        {
            _capturedReferences.Add(node);
            return true;
        }

        // Never mutate the shared location. A sibling may have cached this very expression too, before
        // either branch was emitted. Only a real SSA descendant dominated by this definition may receive
        // its new capture; independent/sibling meanings keep their own expression and capture point.
        var cachedUsers = new List<(Node Node, Sem Meaning)>();
        foreach (var (user, meaning) in _sem)
        {
            if (ReferenceEquals(user, node) || !ReferenceLocationIn(meaning, location)) continue;
            bool? depends = DependsOnReference(user, node);
            if (depends == null) return Reject($"dependency budget for cached user %{user.Id}");
            if (depends == false) continue;
            if (!ReferenceDefinitionDominates(node, user)) return Reject($"cached user %{user.Id} not dominated by definition");
            cachedUsers.Add((user, meaning));
        }

        var heldComponents = new Dictionary<HExpr, HExpr>();
        HExpr Capture(HExpr expression)
        {
            if (heldComponents.TryGetValue(expression, out HExpr? prior)) return prior;
            HExpr value = components[expression];
            if (value is HConst) return heldComponents[expression] = value;
            HVar temp = _h.NewLocal(value.Type!, "address");
            var held = new HLocal(temp) { Type = temp.Type };
            Emit(new HAssign(held, value), node.Addr);
            return heldComponents[expression] = held;
        }
        HExpr Freeze(HExpr expression) => expression switch
        {
            HField field => new HField
            {
                Object = field.Object == null ? null : IsStructType(field.Object.Type)
                    ? Freeze(field.Object) : Capture(field.Object),
                Field = field.Field, DeclaringType = field.DeclaringType, Type = field.Type,
            },
            HElement element => new HElement
            {
                Array = Capture(element.Array), Index = Capture(element.Index), Type = element.Type,
            },
            HDeref dereference => new HDeref(Capture(dereference.Pointer)) { Type = dereference.Type, Unaligned = dereference.Unaligned },
            _ => expression, // a local/argument's storage address is stable, although its contents may change
        };
        HExpr frozen = Freeze(location);
        snapshot = new SRef(frozen, reference.Type);
        foreach (var (user, meaning) in cachedUsers)
            _sem[user] = WithReferenceLocation(meaning, location, frozen);
        _capturedReferences.Add(node);
        return true;
    }

    // The same pre-cache issue applies to an array offset or owner saved as an ordinary value: a cached
    // dependent address must not retain the old expression and reread it after the capture. Rebind copies
    // belonging to dominated SSA users only; never change the shared expression or widen materialization.
    private void RebindCapturedValue(Node definition, HExpr before, HExpr saved)
    {
        foreach (var (user, meaning) in _sem.ToArray())
        {
            if (ReferenceEquals(user, definition) || !ReferenceLocationIn(meaning, before)) continue;
            bool? depends = DependsOnReference(user, definition);
            if (depends == false) continue;
            if (depends == true && ReferenceDefinitionDominates(definition, user))
                _sem[user] = WithReferenceLocation(meaning, before, saved);
            else
            {
                const string problem = "a cached value is not dominated by its native snapshot";
                if (!_heldProblems.TryGetValue(user, out List<string>? problems)) _heldProblems[user] = problems = [];
                if (!problems.Contains(problem)) problems.Add(problem);
            }
        }
    }

    private bool ReferenceDefinitionDominates(Node definition, Node use)
    {
        if (definition.Block == null || use.Block == null) return false;
        if (!ReferenceEquals(definition.Block, use.Block)) return _cfg.Dominates(definition.Block, use.Block);
        return _position.TryGetValue(definition, out int before) && _position.TryGetValue(use, out int after) && before < after;
    }

    // An emitted phi local owns the current incoming value. Traversing its backedge expressions
    // would confuse a later iteration's definition with a dependency of the current cached value.
    // Only the planner's exact, still-current local is a barrier; unresolved/aliased meanings keep
    // the original conservative walk and dominance checks.
    private bool OwnsReferencePhiValue(Node node)
    {
        if (node.Op != Op.Phi || node.Dead || node.Block is not { } block ||
            !block.Phis.Contains(node) || node.In.Length == 0 || node.In.Length != block.Preds.Count ||
            node.In.Any(input => input.Type != node.Type) ||
            !_cfg.IsReachable(block) || !_phiVar.TryGetValue(node, out HVar? variable) ||
            variable.AddressTaken || Held(node) ||
            !_phiOfVar.TryGetValue(variable, out Node? owner) || !ReferenceEquals(owner, node) ||
            !_sem.TryGetValue(node, out Sem? meaning)) return false;
        if (meaning is SVal { Expr: HLocal local })
            return ReferenceEquals(local.Variable, variable) && ReferenceEquals(local.Type, variable.Type);
        return meaning is SArrayAddress { Array: HLocal array, Index: HLocal index } &&
            ReferenceEquals(index.Variable, variable) && ReferenceEquals(index.Type, variable.Type) &&
            _arrayPhiOwners.TryGetValue(node, out HVar? arrayVariable) && !arrayVariable.AddressTaken &&
            ReferenceEquals(array.Variable, arrayVariable) && ReferenceEquals(array.Type, arrayVariable.Type) &&
            _phiOfVar.TryGetValue(arrayVariable, out Node? arrayOwner) && ReferenceEquals(arrayOwner, node);
    }

    private bool? DependsOnReference(Node use, Node definition)
    {
        if (ReferenceEquals(use, definition)) return true;
        if (OwnsReferencePhiValue(use)) return false;
        var visited = new HashSet<Node>();
        var pending = new Stack<Node>(use.In);
        int budget = 4096;
        while (pending.Count > 0)
        {
            Node part = pending.Pop();
            if (ReferenceEquals(part, definition)) return true;
            if (!visited.Add(part)) continue;
            if (--budget < 0) return null;
            if (OwnsReferencePhiValue(part)) continue;
            foreach (Node input in part.In) pending.Push(input);
        }
        return false;
    }

    private static bool ReferenceLocationIn(Sem meaning, HExpr location)
    {
        bool found = false;
        void Check(HExpr? expression) => FinallyFolding.Visit(expression, value => found |= ReferenceEquals(value, location));
        switch (meaning)
        {
            case SVal value: Check(value.Expr); break;
            case SArrayAddress address: Check(address.Array); Check(address.Index); break;
            case SRef reference: Check(reference.Location); break;
            case SHalf half: Check(half.Whole); Check(half.Part); break;
            case SPair pair: Check(pair.Low); Check(pair.High); break;
            case SParts parts: foreach (Part part in parts.Parts) Check(part.Value); break;
        }
        return found;
    }

    private static Sem WithReferenceLocation(Sem meaning, HExpr original, HExpr frozen)
    {
        HExpr Copy(HExpr expression) => HirCopy.Of(expression, value => ReferenceEquals(value, original) ? frozen : null);
        return meaning switch
        {
            SVal value => new SVal(Copy(value.Expr)),
            SArrayAddress address => new SArrayAddress(Copy(address.Array), address.ArrayType,
                Copy(address.Index), address.Offset, address.OwnerNode, address.OwnerIdentity),
            SRef reference => new SRef(Copy(reference.Location), reference.Type),
            SHalf half => new SHalf(Copy(half.Whole), half.High, half.Part == null ? null : Copy(half.Part)),
            SPair pair => new SPair(Copy(pair.Low), Copy(pair.High)),
            SParts parts => new SParts(parts.Parts.Select(part => part with { Value = Copy(part.Value) }).ToList(), parts.Size),
            _ => meaning,
        };
    }

    private bool AddressIngredient(HExpr expression, int depth)
    {
        if (depth > 64) return false;
        bool Child(HExpr child) => AddressIngredient(child, depth + 1);
        return expression switch
        {
            HConst or HLocal or HArg => true,
            HAddressOf address => StableStorageAddress(address.Target, depth + 1),
            HUnary unary => Child(unary.Operand),
            HBinary { Op: HBinaryOp.Div or HBinaryOp.DivUn, Right: HConst { Value: long divisor } } quotient
                when divisor > 0 => Child(quotient.Left), // exact-index quotient: no zero or signed -1 divisor
            HBinary { Op: HBinaryOp.Div or HBinaryOp.DivUn, Right: HConv { Kind: HConvKind.U8,
                Operand: HTypeExpr { Op: HTypeOp.SizeOf, Target: var sized, Operand: null } } } quotient =>
                RuntimeSizeType(sized) && Child(quotient.Left), // positive sizeof: no zero or signed -1 divisor
            HBinary binary => binary.Op is not (HBinaryOp.Div or HBinaryOp.DivUn or HBinaryOp.Rem or HBinaryOp.RemUn
                or HBinaryOp.AddOvf or HBinaryOp.AddOvfUn or HBinaryOp.SubOvf or HBinaryOp.SubOvfUn
                or HBinaryOp.MulOvf or HBinaryOp.MulOvfUn) && Child(binary.Left) && Child(binary.Right),
            HCompare compare => Child(compare.Left) && Child(compare.Right),
            HConv conversion => conversion.Kind < HConvKind.OvfI1 && Child(conversion.Operand),
            HSelect select => Child(select.Condition) && Child(select.WhenTrue) && Child(select.WhenFalse),
            HTypeExpr { Op: HTypeOp.SizeOf or HTypeOp.TypeToken, Operand: null } => true,
            _ => false, // in particular a field/element/dereference has not necessarily been read yet
        };
    }

    private void HoldReferenceSnapshotProblem(Node node)
    {
        const string problem = "reference address inputs were not captured at their native definition";
        if (!_heldProblems.TryGetValue(node, out List<string>? problems)) _heldProblems[node] = problems = [];
        if (!problems.Contains(problem)) problems.Add(problem);
    }
    private bool StableStorageAddress(HExpr location, int depth)
    {
        if (depth > 32) return false;
        bool InlineSlot(HExpr value, int level) => level <= 32 && (value switch
        {
            HLocal => true,
            HArg { Index: >= 0 } => true,
            HField { Object: { } owner } when IsStructType(owner.Type) => InlineSlot(owner, level + 1),
            _ => false,
        });
        return location switch
        {
            HLocal or HArg => true,
            HField { Object: { } owner } when IsStructType(owner.Type) => InlineSlot(owner, depth + 1),
            // &*p emits p itself. A field reached through *p or a possibly-null struct receiver is not
            // admitted by InlineSlot: forming that field address could otherwise observe null early.
            HDeref dereference => AddressIngredient(dereference.Pointer, depth + 1),
            _ => false,
        };
    }
}
