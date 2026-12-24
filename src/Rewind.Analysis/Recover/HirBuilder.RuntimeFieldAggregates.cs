using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Binary;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private bool TryEmitRuntimeFieldAggregateValue(Node call, HelperInfo helper, HField field)
    {
        if (_ptr != 8 || _m.Image.Arch != CpuArch.Arm64 || _fn.Regs != RegisterModel.Arm64 ||
            helper.Kind != HelperKind.WriteInstanceFieldData || helper.IntArgs != 4 ||
            helper.FloatArgs != 0 || helper.IsDouble || helper.NoReturn || helper.ReturnsValue || helper.BufferFirst ||
            call.Dead || call.Op is not (Op.Call or Op.TailCall) || call.Type != VT.None ||
            call.Block is not { } block || !_fn.Blocks.Contains(block) || !block.Nodes.Contains(call) ||
            !_fn.OwnsCodeAddress(call.Addr) ||
            call.Aux is not CallInfo { Indirect: false, Intrinsic: null, NoReturn: false } info ||
            _p.Helpers.At(info.Target) != helper || info.Slots.Count != 4 || call.In.Length != 4 ||
            !RuntimeFieldWriteTarget(field) || field.Type is not { } type || !IsStructType(type) ||
            field.Object?.Type?.Key != (field.DeclaringType ?? field.Field.DeclaringType.Sig).Key ||
            !RuntimeIndependentStorage(type, unmanaged: true) ||
            _p.Layouts.Of(type) is not { Known: true, Size: 16 } ||
            _uses.TryGetValue(call, out List<Node>? direct) && direct.Any(n => !n.Dead && n.Op != Op.Proj) ||
            Projections(call).Values.Any(n => !n.Dead && IsUsed(n)))
            return false;
        if (call.Op == Op.TailCall &&
            (!_abi.Known || _abi.Return != ReturnKind.Void || !_abi.ReturnType.IsVoid ||
             _abi.ReturnBuffer != null || !_method.ReturnType.IsVoid ||
             _fn.TryRegions.Count != 0 || block.Scope != -1 || block.Succs.Count != 0 ||
             !ReferenceEquals(block.Terminator, call) ||
             !ReferenceEquals(block.Nodes.LastOrDefault(n => !n.Dead), call)))
            return false;

        var inputs = new Node?[4];
        for (int i = 0; i < 4; i++)
        {
            ArgSlot slot = info.Slots[i];
            if (call.In[i].Dead || slot.Kind != ArgSlotKind.IntReg || slot.Index is < 0 or > 3 ||
                inputs[slot.Index] != null || call.In[i].Type != VT.I64) return false;
            inputs[slot.Index] = call.In[i];
        }
        if (inputs.Any(n => n == null) ||
            !RuntimeFieldPairArgument(inputs[2]!, inputs[3]!, type, out HArg argument) ||
            !RuntimeFieldArgumentUntouched(call, inputs[2]!, inputs[3]!, argument) ||
            !RuntimeFieldExpressionKnown(field.Object, argument.Index) ||
            !Arm64RuntimeFieldValueWrites.IsIntegerPairWrite(_p, info.Target, helper))
            return false;

        // BindRegisterStruct established both words from this exact whole argument, independently of
        // the destination type. The entry-only first-use proof below prevents a formal-argument write,
        // address escape, park, receiver call or delayed leaf capture from changing it before this read.
        // No StructFromRegisters fallback invents a value, and no leaves are reloaded from memory.
        // The original native barrier still follows its store; managed field assignment supplies the
        // target runtime's GC field semantics for this proved unmanaged payload.
        Emit(new HAssign(field, argument), call.Addr);
        return true;
    }

    private bool RuntimeFieldPairArgument(Node low, Node high, TypeSig type, out HArg argument)
    {
        argument = null!;
        if (!_abi.Known || ReferenceEquals(low, high) || Held(low) || Held(high) ||
            _materialize.Contains(low) || _materialize.Contains(high) ||
            _lookedAt.ContainsKey(low) || _lookedAt.ContainsKey(high) ||
            _capturedValues.ContainsKey(low) || _capturedValues.ContainsKey(high) ||
            !_sem.TryGetValue(low, out Sem? lowMeaning) || Word(lowMeaning) is not { } lower ||
            !_sem.TryGetValue(high, out Sem? highMeaning) || Word(highMeaning) is not { } upper ||
            lower.Parts.Count == 0 || upper.Parts.Count == 0)
            return false;
        static SParts? Word(Sem meaning) => meaning switch
        {
            SParts { Size: 8 } parts => parts,
            SVal { Expr: HField { Type: PointerSig } field } => new SParts([new Part(0, 8, field)], 8),
            _ => null
        };
        HExpr root = lower.Parts[0].Value;
        int depth = 0;
        while (root is HField { Object: { } owner })
        {
            if (++depth > 8) return false;
            root = owner;
        }
        if (root is not HArg { Index: >= 0 } source || source.Type?.Key != type.Key ||
            source.Index >= _method.Parameters.Length ||
            _m.Sigs.Substitute(_method.Parameters[source.Index].Type, _l.ClassArguments, _l.MethodArguments).Key != type.Key)
            return false;
        AbiParam[] matches = _abi.Params.Where(p => p.Role == ParamRole.Argument &&
            p.ArgumentIndex == source.Index).ToArray();
        if (matches is not [var parameter] || parameter.Type?.Key != type.Key ||
            parameter.Pass != PassKind.IntegerPair || parameter.Count != 2 || parameter.Size != 16 ||
            parameter.IsDouble || _fn.Regs.IsStackPosition(parameter.Position))
            return false;
        int first = _fn.Regs.IntRegisterOf(parameter.Position);
        if (first < 0 || first + 1 >= _fn.Regs.IntArgs.Length ||
            !OriginalRegister(low, _fn.Regs.IntArgs[first]) ||
            !OriginalRegister(high, _fn.Regs.IntArgs[first + 1]))
            return false;

        // Derive every scalar from the original fields and instantiated layout. Every byte of each
        // word must be covered once. Padding, overlap, references, booleans and floating payloads fail.
        if (!ExactWord(lower, 0) || !ExactWord(upper, 8)) return false;
        argument = source;
        return true;

        bool OriginalRegister(Node node, int register) =>
            node is { Op: Op.Param, Type: VT.I64, Block: null, Aux: null, Dead: false } &&
            node.In.Length == 0 && node.Imm == register &&
            _fn.Params.TryGetValue(register, out Node? original) && ReferenceEquals(original, node) &&
            _fn.Params.Count(pair => ReferenceEquals(pair.Value, node)) == 1 &&
            !_fn.StackParams.Values.Any(other => ReferenceEquals(other, node));

        bool ExactWord(SParts actual, int offset)
        {
            var expected = new List<Part>();
            if (!Leaves(source, type, offset, 8, 0, expected) || expected.Count == 0 ||
                expected.Count != actual.Parts.Count) return false;
            Part[] ordered = expected.OrderBy(p => p.Offset).ToArray();
            int end = 0;
            foreach (Part part in ordered)
            {
                if (part.Offset != end || part.Size <= 0 || part.Size > 8 - end ||
                    part.Value.Type is not { } leaf || !IntegerFieldLeaf(leaf, part.Size)) return false;
                end += part.Size;
            }
            if (end != 8) return false;
            for (int i = 0; i < expected.Count; i++)
            {
                Part wanted = expected[i], found = actual.Parts[i];
                if (found.Offset != wanted.Offset || found.Size != wanted.Size ||
                    !RuntimeFieldExactPath(found.Value, wanted.Value, source, 0)) return false;
            }
            return true;
        }
    }

    private bool IntegerFieldLeaf(TypeSig type, int size)
    {
        if (_p.Layouts.SizeOf(type) is not { Known: true } layout || layout.Size != size) return false;
        if (type is PointerSig) return size == 8;
        if (type.Definition is { IsEnum: true, EnumUnderlyingType: { } underlying }) type = underlying;
        return type is PrimitiveSig { Element: Il2CppTypeEnum.I1 or Il2CppTypeEnum.U1 or
            Il2CppTypeEnum.I2 or Il2CppTypeEnum.U2 or Il2CppTypeEnum.Char or
            Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4 or Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 or
            Il2CppTypeEnum.I or Il2CppTypeEnum.U };
    }

    private static bool RuntimeFieldExactPath(HExpr actual, HExpr expected, HArg root, int depth)
    {
        if (depth > 8 || actual.Type?.Key != expected.Type?.Key) return false;
        if (ReferenceEquals(expected, root)) return ReferenceEquals(actual, root);
        return actual is HField { Object: { } a } af && expected is HField { Object: { } e } ef &&
            ReferenceEquals(af.Field, ef.Field) && af.DeclaringType?.Key == ef.DeclaringType?.Key &&
            RuntimeFieldExactPath(a, e, root, depth + 1);
    }

    private bool RuntimeFieldArgumentUntouched(Node call, Node low, Node high, HArg argument)
    {
        Block block = call.Block!;
        if (!ReferenceEquals(block, _fn.Entry) || block.Preds.Count != 0 || block.Scope != -1 ||
            block.Phis.Any(n => !n.Dead) || _fn.Blocks.Any(b => b.Succs.Contains(block)) ||
            !ReferenceEquals(_block, block) || !ReferenceEquals(_node, call) ||
            !_hblock.TryGetValue(block, out HBlock? output) || !ReferenceEquals(output, _cur) ||
            !_h.Blocks.Contains(output))
            return false;
        foreach (Node word in new[] { low, high })
            if (!_uses.TryGetValue(word, out List<Node>? uses) ||
                uses.Count(n => !n.Dead && ReferenceEquals(n, call)) != 1 ||
                uses.Any(n => !n.Dead && !ReferenceEquals(n, call)))
                return false;

        // Cross-check all live input edges, including nested pure expressions and phi operands:
        // a stale uses table cannot hide a park, address derivation or an earlier consuming call.
        var seen = new HashSet<Node>();
        var pending = new Stack<Node>(_fn.Blocks.SelectMany(b => b.Phis.Concat(b.Nodes))
            .Concat(_fn.Params.Values).Concat(_fn.StackParams.Values));
        while (pending.Count != 0)
        {
            Node node = pending.Pop();
            if (node.Dead || !seen.Add(node)) continue;
            foreach (Node input in node.In)
            {
                if ((ReferenceEquals(input, low) || ReferenceEquals(input, high)) && !ReferenceEquals(node, call))
                    return false;
                pending.Push(input);
            }
        }
        foreach (HStmt statement in output.Statements)
        {
            // A terminal statement or an unknown statement before this entry call is not explained.
            if (statement is not (HAssign or HEval)) return false;
            bool known = true;
            FinallyFolding.Visit(statement, expression => known &= RuntimeFieldExpressionNodeKnown(expression, argument.Index));
            if (!known) return false;
        }
        return true;
    }

    private static bool RuntimeFieldExpressionKnown(HExpr? expression, int argument)
    {
        bool known = expression != null;
        FinallyFolding.Visit(expression, item => known &= RuntimeFieldExpressionNodeKnown(item, argument));
        return known;
    }

    private static bool RuntimeFieldExpressionNodeKnown(HExpr expression, int argument)
    {
        if (expression is HArg a && a.Index == argument) return false;
        // FinallyFolding.Visit traverses every operand of these classes. CachedDelegate's cache and
        // unknown future expression kinds are deliberately excluded, as are unresolved operations.
        return expression is HConst or HLocal or HArg or HField or HElement or HArrayLength or
            HAddressOf or HDeref or HUnary or HBinary or HCompare or HConv or HCall or HNewObject or
            HNewArray or HMethodPointer or HTypeExpr or HSelect or HMemberToken;
    }
}
