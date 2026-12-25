using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Rewind.Output;

/// <summary>
/// Folds IL2CPP-inlined <c>Cysharp.Threading.Tasks.UniTask</c> and <c>UniTask&lt;T&gt;</c>
/// awaiter unpack/status sequences directly in Mono.Cecil IL before ILSpy runs:
/// <list type="bullet">
///   <item><b>Rule A (GetAwaiter pair unpack):</b> <c>call Awaiter GetAwaiter(); stloc x0; ... aw.task.source = x0; aw.task.token = ...; [aw.task.result = ...;]</c> -&gt; <c>stloc aw;</c></item>
///   <item><b>Rule B (Awaiter Pending status):</b> <c>ldloca aw; ldflda task; call get_Status(); [stloc s; ldloc s;] ldc.i4.0; ceq</c> -&gt; <c>ldloca aw; call get_IsCompleted(); ldc.i4.0; ceq</c> (inverted cleanly!)</item>
///   <item><b>Rule C (UniTask rewrap):</b> <c>ldloca u; ldfld source; stloc s; ldloca u; ldfld token; stloc t; ldloc s; ldloc t; newobj UniTask(s, t); call GetAwaiter();</c> -&gt; <c>ldloca u; call GetAwaiter();</c></item>
/// </list>
/// Opt-in via <c>--unity-compat</c> / <c>REWIND_UNITASK_IL_FOLDING=1</c> so default-mode regression
/// snapshots remain byte-for-byte unchanged.
/// </summary>
internal static class UniTaskIlFolding
{
    private static bool IsUniTask(TypeReference t) =>
        t.FullName == "Cysharp.Threading.Tasks.UniTask" ||
        (t is GenericInstanceType gi && gi.ElementType.FullName == "Cysharp.Threading.Tasks.UniTask`1");

    private static bool IsUniTaskAwaiter(TypeReference t) =>
        t.FullName == "Cysharp.Threading.Tasks.UniTask/Awaiter" ||
        (t is GenericInstanceType gi && gi.ElementType.FullName == "Cysharp.Threading.Tasks.UniTask`1/Awaiter");

    private static bool IsField(Instruction i, Code code, string name) =>
        i.OpCode.Code == code && i.Operand is FieldReference f && f.Name == name;

    private static bool IsTaskField(Instruction i) =>
        IsField(i, Code.Ldflda, "task") &&
        i.Operand is FieldReference f &&
        IsUniTaskAwaiter(f.DeclaringType);

    private static bool IsUniTaskMemberField(Instruction i, Code code, string name) =>
        IsField(i, code, name) &&
        i.Operand is FieldReference f &&
        IsUniTask(f.DeclaringType);

    private static bool IsGetAwaiter(Instruction i) =>
        i.OpCode.Code == Code.Call &&
        i.Operand is MethodReference m &&
        m.Name == "GetAwaiter" &&
        m.Parameters.Count == 0 &&
        IsUniTask(m.DeclaringType);

    private static bool IsGetStatus(Instruction i) =>
        i.OpCode.Code == Code.Call &&
        i.Operand is MethodReference m &&
        m.Name == "get_Status" &&
        m.Parameters.Count == 0 &&
        IsUniTask(m.DeclaringType);

    private static bool IsZero(Instruction i) =>
        (i.OpCode.Code == Code.Ldc_I4 && i.Operand is int v && v == 0) ||
        i.OpCode.Code == Code.Ldc_I4_0;

    internal static int Run(MethodBody body)
    {
        if (!body.Instructions.Any(i =>
                i.Operand is FieldReference f &&
                (IsUniTask(f.DeclaringType) || IsUniTaskAwaiter(f.DeclaringType))))
            return 0;

        body.SimplifyMacros();
        int count = 0;
        count += FoldGetAwaiterPairUnpack(body);
        count += FoldAwaiterStatusPending(body);
        count += FoldInlinedAwaiterIsCompleted(body);
        count += FoldUniTaskRewrap(body);
        body.OptimizeMacros();
        return count;
    }

    /// <summary>
    /// Collapses <c>call Awaiter GetAwaiter(); stloc x0; [copy] aw.task.source = x0; [aw.task.result = ...;] aw.task.token = ...;</c>
    /// directly into <c>stloc aw;</c> when <c>aw</c>'s type matches the <c>GetAwaiter()</c> return type.
    /// </summary>
    private static int FoldGetAwaiterPairUnpack(MethodBody body)
    {
        int count = 0;
        var branchTargets = CollectBranchTargets(body);

        for (int i = 0; i + 5 < body.Instructions.Count; i++)
        {
            var ins = body.Instructions;
            if (!IsGetAwaiter(ins[i])) continue;
            var retType = ((MethodReference)ins[i].Operand).ReturnType;
            // Handle generic instantiations: UniTask<T>::GetAwaiter() returns UniTask`1/Awaiter<!0> -> substitute T!
            TypeReference resolvedAwaiterType = retType;
            var decl = ((MethodReference)ins[i].Operand).DeclaringType;
            if (decl is GenericInstanceType gDecl && retType is GenericInstanceType gRet &&
                gRet.GenericArguments.Count == 1 && gRet.GenericArguments[0].IsGenericParameter)
            {
                // Find matching local later to confirm exact type.
                resolvedAwaiterType = gDecl.GenericArguments[0];
            }

            if (ins[i + 1].OpCode.Code != Code.Stloc || ins[i + 1].Operand is not VariableDefinition vLow)
                continue;
            // Do not fold if vLow itself already IS the exact Awaiter type.
            if (IsUniTaskAwaiter(vLow.VariableType)) continue;

            // Scan forward in a tight straight-line window (no branch targets or branches) for writes to `aw.task.*`.
            VariableDefinition? awVar = null;
            bool sawSource = false, sawToken = false;
            int lastWriteEnd = -1;
            var touchedTemps = new HashSet<VariableDefinition> { vLow };
            var safe = true;
            var maxEnd = Math.Min(ins.Count, i + 28);
            int k = i + 2;
            while (k < maxEnd)
            {
                Instruction cur = ins[k];
                if (branchTargets.Contains(cur) || cur.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw)
                    break;

                // Optional temp copy: `ldloc x; stloc y`
                if (k + 1 < maxEnd &&
                    cur.OpCode.Code == Code.Ldloc && cur.Operand is VariableDefinition srcCopy &&
                    ins[k + 1].OpCode.Code == Code.Stloc && ins[k + 1].Operand is VariableDefinition dstCopy &&
                    !IsUniTaskAwaiter(dstCopy.VariableType))
                {
                    touchedTemps.Add(srcCopy);
                    touchedTemps.Add(dstCopy);
                    k += 2;
                    continue;
                }

                // Store into `aw.task.source`: `ldloca aw; ldflda task; ldloc x; stfld source`
                if (k + 3 < maxEnd &&
                    cur.OpCode.Code == Code.Ldloca && cur.Operand is VariableDefinition a0 &&
                    IsUniTaskAwaiter(a0.VariableType) &&
                    IsTaskField(ins[k + 1]) &&
                    ins[k + 2].OpCode.Code == Code.Ldloc && ins[k + 2].Operand is VariableDefinition sVal &&
                    touchedTemps.Contains(sVal) &&
                    IsUniTaskMemberField(ins[k + 3], Code.Stfld, "source"))
                {
                    if (awVar != null && awVar != a0) { safe = false; break; }
                    awVar = a0;
                    sawSource = true;
                    lastWriteEnd = k + 3;
                    k += 4;
                    continue;
                }

                // Store into `aw.task.token`:
                //   `ldloca aw; ldflda task; ldloc x; [ldc.i4.s 32; shr.un;] [conv.i2;] stfld token`
                if (cur.OpCode.Code == Code.Ldloca && cur.Operand is VariableDefinition a1 &&
                    IsUniTaskAwaiter(a1.VariableType) &&
                    k + 2 < maxEnd && IsTaskField(ins[k + 1]))
                {
                    int t = k + 2;
                    while (t < maxEnd && ins[t].OpCode.Code is Code.Ldloc or Code.Ldc_I4 or Code.Ldc_I4_S or Code.Shr_Un or Code.Shr or Code.Conv_I2 or Code.Conv_U2 or Code.Conv_I4 or Code.Conv_U1)
                        t++;
                    if (t < maxEnd && IsUniTaskMemberField(ins[t], Code.Stfld, "token"))
                    {
                        if (awVar != null && awVar != a1) { safe = false; break; }
                        awVar = a1;
                        sawToken = true;
                        lastWriteEnd = t;
                        k = t + 1;
                        continue;
                    }
                    // Store into `aw.task.result` (direct or nested field write on struct T):
                    //   `ldloca aw; ldflda task; ldflda result; ...; stfld <prop>` OR `ldloca aw; ldflda task; ldloc x; ...; stfld result`
                    int r = k + 2;
                    if (r < maxEnd && IsUniTaskMemberField(ins[r], Code.Ldflda, "result"))
                    {
                        r++;
                        while (r < maxEnd && ins[r].OpCode.Code is Code.Ldloc or Code.Ldc_I4 or Code.Ldc_I4_S or Code.Conv_I4 or Code.Conv_I2 or Code.Conv_I1 or Code.Conv_U1 or Code.Conv_U2 or Code.Conv_U4)
                            r++;
                        if (r < maxEnd && ins[r].OpCode.Code == Code.Stfld)
                        {
                            if (awVar != null && awVar != a1) { safe = false; break; }
                            awVar = a1;
                            lastWriteEnd = r;
                            k = r + 1;
                            continue;
                        }
                    }
                    else
                    {
                        while (r < maxEnd && ins[r].OpCode.Code is Code.Ldloc or Code.Ldc_I4 or Code.Ldc_I4_S or Code.Conv_I4 or Code.Conv_I2 or Code.Conv_I1 or Code.Conv_U1 or Code.Conv_U2 or Code.Conv_U4 or Code.Shr_Un)
                            r++;
                        if (r < maxEnd && IsUniTaskMemberField(ins[r], Code.Stfld, "result"))
                        {
                            if (awVar != null && awVar != a1) { safe = false; break; }
                            awVar = a1;
                            lastWriteEnd = r;
                            k = r + 1;
                            continue;
                        }
                    }
                }
                break;
            }

            if (!safe || awVar == null || !sawSource || !sawToken || lastWriteEnd <= i + 1)
                continue;

            // Verify the awaiter local's generic arg matches the GetAwaiter() declaring type (prevent cross-type mismatch!).
            if (decl is GenericInstanceType gD && awVar.VariableType is GenericInstanceType gAw)
            {
                if (gAw.GenericArguments.Count != 1 || gD.GenericArguments.Count != 1 ||
                    gAw.GenericArguments[0].FullName != gD.GenericArguments[0].FullName)
                    continue;
            }
            else if (decl is not GenericInstanceType && awVar.VariableType.FullName != "Cysharp.Threading.Tasks.UniTask/Awaiter")
                continue;

            // Safety: confirm none of the touched temp locals are read after lastWriteEnd before being overwritten.
            if (AnyLocalReadBeforeWrite(body, lastWriteEnd + 1, touchedTemps))
                continue;

            // Replace `stloc x0; ... lastWriteEnd` with `stloc aw;`!
            ins[i + 1].OpCode = OpCodes.Stloc;
            ins[i + 1].Operand = awVar;
            for (int rm = i + 2; rm <= lastWriteEnd; rm++)
            {
                ins[rm].OpCode = OpCodes.Nop;
                ins[rm].Operand = null;
            }
            count++;
            i = lastWriteEnd;
        }
        return count;
    }

    /// <summary>
    /// Replaces <c>ldloca aw; ldflda task; call get_Status(); [stloc s; ldloc s;] ldc.i4.0; ceq</c>
    /// with <c>ldloca aw; call get_IsCompleted(); ldc.i4.0; ceq</c> (preserving exact branch semantics:
    /// <c>Status == Pending (0)</c> iff <c>!IsCompleted</c>).
    /// </summary>
    private static int FoldAwaiterStatusPending(MethodBody body)
    {
        int count = 0;
        var ins = body.Instructions;
        for (int i = 0; i + 4 < ins.Count; i++)
        {
            if (ins[i].OpCode.Code != Code.Ldloca || ins[i].Operand is not VariableDefinition awVar ||
                !IsUniTaskAwaiter(awVar.VariableType))
                continue;
            if (!IsTaskField(ins[i + 1]) || !IsGetStatus(ins[i + 2])) continue;

            // Look for `[stloc s; ldloc s;] ldc.i4.0; ceq`
            int cmpIdx = i + 3;
            if (cmpIdx + 3 < ins.Count &&
                ins[cmpIdx].OpCode.Code == Code.Stloc && ins[cmpIdx].Operand is VariableDefinition st &&
                ins[cmpIdx + 1].OpCode.Code == Code.Ldloc && ins[cmpIdx + 1].Operand == st)
            {
                cmpIdx += 2;
            }
            if (cmpIdx + 1 >= ins.Count || !IsZero(ins[cmpIdx]) || ins[cmpIdx + 1].OpCode.Code != Code.Ceq)
                continue;

            TypeDefinition? awDef = null;
            try { awDef = awVar.VariableType.Resolve(); } catch { }
            MethodDefinition? getIsCompleted = awDef?.Methods.FirstOrDefault(m => m.Name == "get_IsCompleted" && m.Parameters.Count == 0);
            if (getIsCompleted == null) continue;

            MethodReference mr = body.Method.Module.ImportReference(getIsCompleted);
            if (awVar.VariableType is GenericInstanceType gi)
            {
                mr = new MethodReference(getIsCompleted.Name, body.Method.Module.ImportReference(getIsCompleted.ReturnType), awVar.VariableType)
                {
                    HasThis = true,
                };
            }

            // `Status == Pending (0)` <=> `IsCompleted == false (0)`!
            // Keep `ldc.i4.0; ceq` verbatim — it turns `IsCompleted` into `!IsCompleted` identically!
            ins[i + 1].OpCode = OpCodes.Call;
            ins[i + 1].Operand = mr;
            ins[i + 2].OpCode = OpCodes.Nop;
            ins[i + 2].Operand = null;
            count++;
        }
        return count;
    }

    /// <summary>
    /// Collapses IL2CPP-inlined <c>UniTask.Awaiter.IsCompleted</c> / <c>UniTask&lt;T&gt;.Awaiter.IsCompleted</c>:
    /// <c>s = aw.task.source; if (s != null) b = s.GetStatus(aw.task.token) != Pending; else b = true;</c>
    /// back into <c>b = aw.IsCompleted;</c> (handling both <c>ceq; ldc.i4.0; ceq</c> and <c>cgt.un</c> forms).
    /// </summary>
    private static int FoldInlinedAwaiterIsCompleted(MethodBody body)
    {
        int count = 0;
        var ins = body.Instructions;
        var branchTargets = CollectBranchTargets(body);

        for (int i = 0; i + 12 < ins.Count; i++)
        {
            // Match: ldloca aw; ldflda task; ldfld source; stloc s;
            if (ins[i].OpCode.Code != Code.Ldloca || ins[i].Operand is not VariableDefinition awVar ||
                !IsUniTaskAwaiter(awVar.VariableType))
                continue;
            if (!IsTaskField(ins[i + 1])) continue;
            if (!IsUniTaskMemberField(ins[i + 2], Code.Ldfld, "source")) continue;
            if (ins[i + 3].OpCode.Code != Code.Stloc || ins[i + 3].Operand is not VariableDefinition sVar) continue;

            // Match: ldloc s; brfalse ELSE;
            if (ins[i + 4].OpCode.Code != Code.Ldloc || ins[i + 4].Operand != sVar) continue;
            if (ins[i + 5].OpCode.Code != Code.Brfalse || ins[i + 5].Operand is not Instruction elseTarget) continue;

            // Match: ldloc s; ldloca aw; ldflda task; ldfld token; callvirt IUniTaskSource::GetStatus(int16);
            if (ins[i + 6].OpCode.Code != Code.Ldloc || ins[i + 6].Operand != sVar) continue;
            if (ins[i + 7].OpCode.Code != Code.Ldloca || ins[i + 7].Operand != awVar) continue;
            if (!IsTaskField(ins[i + 8])) continue;
            if (!IsUniTaskMemberField(ins[i + 9], Code.Ldfld, "token")) continue;
            if (ins[i + 10].OpCode.Code != Code.Callvirt || ins[i + 10].Operand is not MethodReference gm ||
                gm.Name != "GetStatus" || gm.Parameters.Count != 1)
                continue;

            // Match either:
            //   (a) [stloc status;] [ldloc status;] ldc.i4.0; ceq; ldc.i4.0; ceq; br END;
            //   (b) [stloc status;] [ldloc status;] ldc.i4.0; cgt.un; br END;
            int p = i + 11;
            VariableDefinition? statusTemp = null;
            if (p + 1 < ins.Count &&
                ins[p].OpCode.Code == Code.Stloc && ins[p].Operand is VariableDefinition st &&
                ins[p + 1].OpCode.Code == Code.Ldloc && ins[p + 1].Operand == st)
            {
                statusTemp = st;
                p += 2;
            }
            if (p + 2 >= ins.Count || !IsZero(ins[p])) continue;
            int brEndIdx;
            if (ins[p + 1].OpCode.Code == Code.Cgt_Un)
            {
                brEndIdx = p + 2;
            }
            else if (p + 4 < ins.Count &&
                     ins[p + 1].OpCode.Code == Code.Ceq &&
                     IsZero(ins[p + 2]) &&
                     ins[p + 3].OpCode.Code == Code.Ceq)
            {
                brEndIdx = p + 4;
            }
            else continue;

            if (ins[brEndIdx].OpCode.Code != Code.Br || ins[brEndIdx].Operand is not Instruction endTarget)
                continue;

            // ELSE block must immediately follow `br END` and be `ldc.i4.1; [stloc b]` where `endTarget` is `stloc b` or right after `ldc.i4.1`.
            int elseIdx = ins.IndexOf(elseTarget);
            int endIdx = ins.IndexOf(endTarget);
            if (elseIdx != brEndIdx + 1) continue;
            if (elseIdx + 1 >= ins.Count) continue;
            if (ins[elseIdx].OpCode.Code != Code.Ldc_I4_1 &&
                !(ins[elseIdx].OpCode.Code == Code.Ldc_I4 && ins[elseIdx].Operand is int one && one == 1))
                continue;
            if (endIdx != elseIdx + 1) continue;

            // Confirm no external branch enters inside the folded region [i+1 .. elseIdx].
            bool internalEntry = false;
            for (int chk = i + 1; chk <= elseIdx; chk++)
            {
                if (chk == elseIdx) continue;
                if (branchTargets.Contains(ins[chk])) { internalEntry = true; break; }
            }
            if (internalEntry) continue;

            // Ensure `sVar` (and optional `statusTemp`) are not read after `endIdx` before overwrite.
            var temps = new List<VariableDefinition> { sVar };
            if (statusTemp != null) temps.Add(statusTemp);
            if (AnyLocalReadBeforeWrite(body, endIdx, temps)) continue;

            MethodReference? getIsCompleted = ResolveAwaiterGetIsCompleted(body, awVar.VariableType);
            if (getIsCompleted == null) continue;

            // Replace [i .. elseIdx] with `ldloca aw; call get_IsCompleted();` (leaves bool on stack for `endTarget`).
            ins[i].OpCode = OpCodes.Ldloca;
            ins[i].Operand = awVar;
            ins[i + 1].OpCode = OpCodes.Call;
            ins[i + 1].Operand = getIsCompleted;
            for (int rm = i + 2; rm <= elseIdx; rm++)
            {
                ins[rm].OpCode = OpCodes.Nop;
                ins[rm].Operand = null;
            }
            count++;
            i = elseIdx;
        }
        return count;
    }

    private static MethodReference? ResolveAwaiterGetIsCompleted(MethodBody body, TypeReference awType)
    {
        TypeDefinition? awDef = null;
        try { awDef = awType.Resolve(); } catch { }
        MethodDefinition? getIsCompleted = awDef?.Methods.FirstOrDefault(m => m.Name == "get_IsCompleted" && m.Parameters.Count == 0);
        if (getIsCompleted == null) return null;
        if (awType is GenericInstanceType)
        {
            return new MethodReference(getIsCompleted.Name, body.Method.Module.ImportReference(getIsCompleted.ReturnType), awType)
            {
                HasThis = true,
            };
        }
        return body.Method.Module.ImportReference(getIsCompleted);
    }

    /// <summary>
    /// Collapses <c>ldloca u; ldfld source; stloc s; ldloca u; ldfld token; stloc t; ldloc s; ldloc t; newobj UniTask(s, t);</c>
    /// back into <c>ldloc u;</c>.
    /// </summary>
    private static int FoldUniTaskRewrap(MethodBody body)
    {
        int count = 0;
        var ins = body.Instructions;
        for (int i = 0; i + 8 < ins.Count; i++)
        {
            if (ins[i].OpCode.Code != Code.Ldloca || ins[i].Operand is not VariableDefinition uVar ||
                !IsUniTask(uVar.VariableType))
                continue;
            if (!IsUniTaskMemberField(ins[i + 1], Code.Ldfld, "source")) continue;
            if (ins[i + 2].OpCode.Code != Code.Stloc || ins[i + 2].Operand is not VariableDefinition sVar) continue;
            if (ins[i + 3].OpCode.Code != Code.Ldloca || ins[i + 3].Operand != uVar) continue;
            if (!IsUniTaskMemberField(ins[i + 4], Code.Ldfld, "token")) continue;
            if (ins[i + 5].OpCode.Code != Code.Stloc || ins[i + 5].Operand is not VariableDefinition tVar) continue;
            if (ins[i + 6].OpCode.Code != Code.Ldloc || ins[i + 6].Operand != sVar) continue;
            if (ins[i + 7].OpCode.Code != Code.Ldloc || ins[i + 7].Operand != tVar) continue;
            if (ins[i + 8].OpCode.Code != Code.Newobj || ins[i + 8].Operand is not MethodReference ctor ||
                ctor.Name != ".ctor" || ctor.Parameters.Count != 2 || !IsUniTask(ctor.DeclaringType))
                continue;
            // Only replace when sVar/tVar aren't read later (common pattern: check `if (s == null)` right after).
            if (AnyLocalReadBeforeWrite(body, i + 9, [sVar, tVar])) continue;

            ins[i].OpCode = OpCodes.Ldloc;
            ins[i].Operand = uVar;
            for (int rm = i + 1; rm <= i + 8; rm++)
            {
                ins[rm].OpCode = OpCodes.Nop;
                ins[rm].Operand = null;
            }
            count++;
        }
        return count;
    }

    private static HashSet<Instruction> CollectBranchTargets(MethodBody body)
    {
        var targets = new HashSet<Instruction>();
        foreach (Instruction ins in body.Instructions)
        {
            if (ins.Operand is Instruction t) targets.Add(t);
            else if (ins.Operand is Instruction[] arr) foreach (var a in arr) targets.Add(a);
        }
        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (eh.TryStart != null) targets.Add(eh.TryStart);
            if (eh.TryEnd != null) targets.Add(eh.TryEnd);
            if (eh.HandlerStart != null) targets.Add(eh.HandlerStart);
            if (eh.HandlerEnd != null) targets.Add(eh.HandlerEnd);
            if (eh.FilterStart != null) targets.Add(eh.FilterStart);
        }
        return targets;
    }

    private static bool AnyLocalReadBeforeWrite(MethodBody body, int startIndex, ICollection<VariableDefinition> locals)
    {
        var branchTargets = CollectBranchTargets(body);
        var written = new HashSet<VariableDefinition>();
        for (int i = startIndex; i < body.Instructions.Count; i++)
        {
            Instruction ins = body.Instructions[i];
            // Be conservative at merge points: an overwrite in one branch does not dominate past a label.
            if (branchTargets.Contains(ins)) written.Clear();
            if (ins.OpCode.Code is Code.Ldloc or Code.Ldloca && ins.Operand is VariableDefinition lv &&
                locals.Contains(lv) && !written.Contains(lv))
                return true;
            if (ins.OpCode.Code == Code.Stloc && ins.Operand is VariableDefinition sv && locals.Contains(sv))
                written.Add(sv);
        }
        return false;
    }
}
