// Added by xob0t (2026): helpers behind widening wrappers, array accessors by shape.
using Iced.Intel;
using Rewind.Analysis.Arm64;
using Rewind.Binary;
using Rewind.Model;
using Decoder = Iced.Intel.Decoder;

namespace Rewind.Analysis.Runtime;

/// <summary>
/// Finds runtime support functions whose own few instructions say what they are, where no signature library
/// recognized them.
/// </summary>
public static partial class HelperShapes
{
    private static readonly bool NoWidened = Environment.GetEnvironmentVariable("REWIND_NO_WIDENED_HELPERS") != null;

    /// <summary>Adds what the code shows to <paramref name="helpers"/>; returns a line for the log, or null.</summary>
    public static string? Identify(Il2CppModel model, ModelCodeContext context, CodeIndex code, RuntimeHelpers helpers)
    {
        if (model.Image.Arch is not (CpuArch.X64 or CpuArch.Arm64)) return null;
        var found = new List<string>();
        if (model.Image.Arch == CpuArch.Arm64)
        {
            if (Arm64RuntimeFields.Identify(model, context, helpers) is > 0 and var fields)
                found.Add($"{fields} static field address accessors");
            if (!NoArm64Thunks && AddArm64Thunks(model, context, helpers) is > 0 and var thunks)
                found.Add($"{thunks} thunks of support functions");
            if (Arm64ExportHelperShapes.Add(model.Image, context.IsManaged, helpers, context.FunctionStarts) is > 0 and var exported)
                found.Add($"{exported} support functions anchored by complete public API wrappers");
            if (Arm64ArrayAllocationShapes.Add(model.Image, context.IsManaged, helpers, context.FunctionStarts) is > 0 and var arrays)
                found.Add($"{arrays} array-class allocation helpers with complete public API contracts");
            if (Arm64MetadataInitializerShapes.Add(model.Image, context.IsManaged, helpers, context.FunctionStarts) is > 0 and var metadataResults)
                found.Add($"{metadataResults} metadata initializer results with complete native return proofs");
            if (Environment.GetEnvironmentVariable("REWIND_NO_ARM64_COMPARE_EXCHANGE") == null)
            {
                int references = Arm64ReferenceCompareExchangeShape.Add(model.Image, context.IsManaged, helpers, context.FunctionStarts);
                if (references != 0) found.Add($"{references} complete reference compare-exchange wrappers with caller proof");
                int atomics = 0;
                foreach (ulong start in context.FunctionStarts)
                {
                    if (context.IsManaged(start) || helpers.At(start) != null || !Arm64CompareExchangeShape.Matches(model.Image, start)) continue;
                    helpers.Add(start, new HelperInfo(HelperKind.InterlockedCompareExchange, 3, false, true, "ARM64 outlined compare-exchange (verified shape)"));
                    atomics++;
                }
                if (atomics > 0) found.Add($"{atomics} outlined compare-exchange wrappers");
            }
            if (!NoArm64Exceptions && Arm64ExceptionFactories.Identify(context, context.FunctionStarts, model.Types,
                    helpers, context.IsManaged, address => model.Image is ElfImage elf &&
                        elf.ExceptionTableOf(address)?.HasLandingPads == true) is > 0 and var factories)
                found.Add($"{factories} exception factories/raisers proved by runtime APIs and metadata");
            if (!NoArm64Exceptions && (AddArm64TypedExceptionStubs(model, context, helpers) + AddArm64ExceptionStubs(model, context, helpers)) is > 0 and var exceptions)
                found.Add($"{exceptions} exception throwers");
            if (!NoArm64Exceptions && Arm64ArrayMismatchFactoryShape.Add(model.Image, context.IsManaged, helpers,
                    context.FunctionStarts) is > 0 and var exceptionFactories)
                found.Add($"{exceptionFactories} complete null-message exception factories with caller proof");
            if (Arm64RuntimeFields.Identify(model, context, helpers) is > 0 and var staticFieldAddresses)
                found.Add($"{staticFieldAddresses} complete static field address leaves");
            if (Arm64MetadataFieldHelperShape.Add(model.Image, context.IsManaged, helpers,
                    context.FunctionStarts) is > 0 and var metadataFields)
                found.Add($"{metadataFields} complete metadata field helpers with caller proof");
            if (Arm64RuntimeDispatchShapes.AddClassInitializers(model, context, helpers) is > 0 and var classInitializers)
                found.Add($"{classInitializers} one-argument class metadata initializers");
            if (Arm64RuntimeTypeQueries.Identify(model, context, helpers) is > 0 and var typeQueries)
                found.Add($"{typeQueries} complete runtime reference type queries");
            if (Arm64ClassConstructorShape.Add(model, context, helpers) is > 0 and var constructors)
                found.Add($"{constructors} retained runtime class-constructor wrappers with caller proof");
            if (!NoAccessors && AddArm64ArrayAccessors(model, context, helpers) is > 0 and var arrayStores)
                found.Add($"{arrayStores} checked object-array stores");
            if (AddArm64MultiArrayAccessors(model, context, helpers) is > 0 and var rectangular)
                found.Add($"{rectangular} rank-two array getters");
            if (AddArm64NativeUnwind(model, context, helpers) is > 0 and var unwinds)
                found.Add($"{unwinds} LLVM _Unwind_Resume entries");
            if (Arm64SemanticHelpers.Identify(model, context, helpers) is > 0 and var semantic)
                found.Add($"{semantic} semantic ARM64 helpers");
            return found.Count == 0 ? null : "shapes:   found by their code: " + string.Join("; ", found);
        }
        if (!NoWidened && AddWidenedTargets(model, context, code, helpers) is > 0 and var widened)
            found.Add($"{widened} called through a function that only widens arguments");
        if (!NoAccessors && AddArrayAccessors(model, context, code, helpers) is { Count: > 0 } accessors)
            found.Add($"{accessors.Count} array element accessors (" + string.Join(", ", accessors.Take(8).Select(a => $"0x{a:X}")) + (accessors.Count > 8 ? ", ...)" : ")"));
        return found.Count == 0 ? null : "shapes:   found by their code: " + string.Join("; ", found);
    }

    private static readonly bool NoAccessors = Environment.GetEnvironmentVariable("REWIND_NO_ACCESSOR_SHAPES") != null;
    private static readonly bool NoArm64Thunks = Environment.GetEnvironmentVariable("REWIND_NO_ARM64_THUNKS") != null;

    /// <summary>
    /// The compiler leaves small functions that do nothing but hand their arguments to a support function: a
    /// bare branch, a branch after setting a flag the generated code passes, or a call whose result is dropped
    /// before returning. They are the same helper; the signature library only has room for a few of them.
    /// </summary>
    private static int AddArm64Thunks(Il2CppModel model, ModelCodeContext context, RuntimeHelpers helpers)
    {
        int added = 0;
        KlassLayout klass = KlassLayout.For(model.Version, 8, model.UnityVersion);
        for (int pass = 0; pass < 4; pass++)
        {
            int before = added;
            foreach (ulong start in context.FunctionStarts)
            {
                if (context.IsManaged(start) || helpers.At(start) != null) continue;
                if (Arm64Stub(model, context, start) is not { } stub || helpers.At(stub.Target) is not { } info) continue;
                // A newly proven mark-only helper carries a caller proof obligation; do not copy it
                // through a branch prefix whose complete function may contain other behavior.
                if (info.ManagedStoreBarrierOnly && !Arm64MarkOnlyWriteBarrierShape.HasCompleteAliasExtent(model.Image.FunctionTable, start)) continue;
                // This effectful contract owns its complete B-only alias proof in its discovery rule.
                if (info.Kind is HelperKind.InterfaceInvokeDataEntry or HelperKind.RuntimeClassConstructor || info.ReferenceAtomicCallerProof ||
                    info.ArrayMismatchFactoryCallerProof || info.MetadataFieldCallerProof) continue;
                HelperInfo? alias = stub.Kind switch
                {
                    // A branch is the helper itself.
                    Arm64StubKind.Branch => info,
                    // "mov w1, #1; b initializer": a flag the initializer's managed meaning does not have.
                    Arm64StubKind.FlagBranch when info.Kind == HelperKind.MetadataInitInline => info,
                    // "bl initializer; dmb; ret": the initializer whose result is not used.
                    Arm64StubKind.CallBarrierReturn when info.Kind == HelperKind.MetadataInitInline =>
                        info with { Kind = HelperKind.MetadataInit, NoReturn = false, ReturnsValue = false },
                    _ => null,
                };
                if (alias == null) continue;
                helpers.Add(start, alias with { Name = info.Name + " (thunk)" });
                added++;
            }
            if (added == before) break;
        }
        return added;
    }

    private static readonly bool NoArm64Exceptions = Environment.GetEnvironmentVariable("REWIND_NO_ARM64_EXCEPTIONS") != null;

    /// <summary>
    /// A no-return wrapper may have only an LR/frame save before handing control to a known thrower.
    /// Its callee proves the exception kind. A nearby message is not proof: it can belong to the next
    /// function, or follow a call that never returns.
    /// </summary>
    private static int AddArm64ExceptionStubs(Il2CppModel model, ModelCodeContext context, RuntimeHelpers helpers)
    {
        // Unwind extents can end before the next known entry. Build this once, not by scanning the full
        // unwind table for every support function in a large image.
        var ends = new Dictionary<ulong, ulong>();
        foreach (FunctionRange range in model.Image.FunctionTable)
            if (!range.Chained && range.End > range.Start)
                ends[range.Start] = ends.TryGetValue(range.Start, out ulong previous)
                    ? Math.Min(previous, range.End) : range.End;

        int added = 0;
        foreach (ulong start in context.FunctionStarts)
        {
            if (context.IsManaged(start) || helpers.At(start) != null) continue;
            ulong end = context.NextFunctionStart(start);
            if (ends.TryGetValue(start, out ulong unwindEnd)) end = end == 0 ? unwindEnd : Math.Min(end, unwindEnd);
            if (Arm64ExceptionStub(model.Image, helpers, start, end) is not { } info) continue;
            helpers.Add(start, info);
            added++;
        }
        return added;
    }

    private static HelperInfo? Arm64ExceptionStub(NativeImage image, RuntimeHelpers helpers, ulong start, ulong end)
    {
        if ((start & 3) != 0 || end <= start || image.SectionAt(start) is not { IsExecutable: true } section) return null;
        ulong limit = Math.Min(end, Math.Min(section.End, image.MemoryEnd));
        if (limit <= start || !image.TrySpan(start, (int)Math.Min(12UL, limit - start), out ReadOnlySpan<byte> bytes) ||
            bytes.Length < 4) return null;

        int offset = 0;
        uint first = BitConverter.ToUInt32(bytes);
        if (first == 0xF81F0FFE) offset = 4; // str x30, [sp, #-16]!
        else if (first == 0xA9BF7BFD)        // stp x29, x30, [sp, #-16]!
        {
            offset = 4;
            if (bytes.Length >= 8 && BitConverter.ToUInt32(bytes[4..]) == 0x910003FD) offset = 8; // mov x29, sp
        }
        if (bytes.Length < offset + 4) return null;
        A64Instruction transfer = A64Decoder.Decode(BitConverter.ToUInt32(bytes[offset..]), start + (ulong)offset);
        if (transfer.Op is not (A64Op.B or A64Op.Bl) || transfer.Target >= start && transfer.Target < limit ||
            helpers.At(transfer.Target) is not { NoReturn: true, ReturnsValue: false, IntArgs: 0, FloatArgs: 0 } info ||
            info.Kind is not (HelperKind.ThrowNullReference or HelperKind.ThrowIndexOutOfRange or
                HelperKind.ThrowDivideByZero or HelperKind.ThrowInvalidCast or HelperKind.GetOverflowException))
            return null;
        // Nothing after this transfer is reachable. In particular, do not inspect a following literal,
        // call, return or neighboring function to guess what exception the callee throws.
        return info with { Name = info.Name + " (no-return wrapper)" };
    }

    // A function's neighbour must never supply its message, call or return instruction.
    private static ReadOnlySpan<byte> Arm64Function(Il2CppModel model, ModelCodeContext context, ulong start)
    {
        ReadOnlySpan<byte> bytes = model.Image.SpanToSectionEnd(start);
        ulong next = context.NextFunctionStart(start);
        return next > start && next - start < (ulong)bytes.Length ? bytes[..(int)(next - start)] : bytes;
    }

    private static int AddArm64TypedExceptionStubs(Il2CppModel model, ModelCodeContext context, RuntimeHelpers helpers)
    {
        A64Instruction[] Body(ulong start)
        {
            if (!context.IsFunctionStart(start) || context.IsManaged(start)) return [];
            ReadOnlySpan<byte> bytes = Arm64Function(model, context, start);
            if (bytes.Length is < 8 or > 64 || bytes.Length % 4 != 0) return [];
            var result = new A64Instruction[bytes.Length / 4];
            for (int i = 0; i < result.Length; i++)
                result[i] = A64Decoder.Decode(BitConverter.ToUInt32(bytes[(i * 4)..]), start + (ulong)i * 4);
            return result;
        }
        string? Text(ulong at) => model.Image.TryCString(at, 100);
        var contracts = helpers.AddressesOf(HelperKind.ThrowNullReference)
            .Select(at => Arm64ExceptionChain.FromNullThrower(at, Body, Text)).OfType<Arm64ExceptionChain.Contract>().Distinct().ToArray();
        if (contracts.Length == 0) return 0;
        int added = 0;
        foreach (Arm64ExceptionChain.Contract contract in contracts)
        {
            var factories = new HashSet<ulong>();
            foreach (ulong start in context.FunctionStarts)
            {
                if (context.IsManaged(start) || !Arm64ExceptionChain.IsIndexFactory(Body(start), contract, Text)) continue;
                factories.Add(start);
                if (helpers.At(start) != null) continue;
                helpers.Add(start, new HelperInfo(HelperKind.GetIndexOutOfRangeException, 0, false, true, "IndexOutOfRangeException factory (anchored native chain)"));
                added++;
            }
            foreach (ulong start in context.FunctionStarts)
            {
                if (context.IsManaged(start) || helpers.At(start) != null || Arm64ExceptionChain.Raise(Body(start)) is not { } raise ||
                    !factories.Contains(raise.Factory) || raise.Raiser != contract.Raise) continue;
                helpers.Add(start, new HelperInfo(HelperKind.ThrowIndexOutOfRange, 0, true, false, "index-out-of-range thrower (anchored native chain)"));
                added++;
            }
        }
        for (int pass = 0; pass < 4; pass++)
        {
            int before = added;
            foreach (ulong start in context.FunctionStarts)
            {
                if (context.IsManaged(start) || helpers.At(start) != null || Arm64ExceptionChain.CallOnly(Body(start)) is not { } target ||
                    helpers.At(target) is not { NoReturn: true, ReturnsValue: false } known ||
                    known.Kind is not (HelperKind.ThrowIndexOutOfRange or HelperKind.ThrowNullReference)) continue;
                helpers.Add(start, known with { Name = known.Name + " (no-return call wrapper)" });
                added++;
            }
            if (before == added) break;
        }
        return added;
    }

    private static int AddArm64MultiArrayAccessors(Il2CppModel model, ModelCodeContext context, RuntimeHelpers helpers)
    {
        int added = 0;
        foreach (ulong start in context.FunctionStarts)
        {
            if (context.IsManaged(start) || helpers.At(start) != null) continue;
            HelperInfo? accessor = Arm64MultiArrayAccessShape.Match(Arm64Function(model, context, start), start,
                target => helpers.At(target) is { Kind: HelperKind.ThrowIndexOutOfRange, NoReturn: true, ReturnsValue: false });
            if (accessor == null) continue;
            helpers.Add(start, accessor); added++;
        }
        return added;
    }


    private static int AddArm64ArrayAccessors(Il2CppModel model, ModelCodeContext context, RuntimeHelpers helpers)
    {
        int added = 0;
        bool Throws(ulong at) => helpers.At(at) is
            { Kind: HelperKind.ThrowIndexOutOfRange, NoReturn: true, ReturnsValue: false };
        bool Barrier(ulong at) => helpers.At(at) is
            { Kind: HelperKind.WriteBarrier, NoReturn: false, ReturnsValue: false, BufferFirst: false, IntArgs: 1 or 2 };
        foreach (ulong start in context.FunctionStarts)
        {
            if (context.IsManaged(start) || helpers.At(start) != null) continue;
            if (Arm64ArrayAccessShape.Match(Arm64Function(model, context, start), start, Throws, Barrier) is not { } info) continue;
            helpers.Add(start, info);
            added++;
        }
        return added;
    }

    private enum Arm64StubKind { Branch, FlagBranch, CallBarrierReturn }

    private static (Arm64StubKind Kind, ulong Target)? Arm64Stub(Il2CppModel model, ModelCodeContext context, ulong start)
    {
        ReadOnlySpan<byte> bytes = Arm64Function(model, context, start);
        if (bytes.Length < 4) return null;
        A64Instruction first = A64Decoder.Decode(BitConverter.ToUInt32(bytes), start);
        if (first.Op == A64Op.B && first.Target != start) return (Arm64StubKind.Branch, first.Target);
        if (bytes.Length < 8) return null;
        if (first.Op == A64Op.MovZ && first.Rd >= 1 && first.Rd <= 7)
        {
            A64Instruction second = A64Decoder.Decode(BitConverter.ToUInt32(bytes[4..]), start + 4);
            if (second.Op == A64Op.B && second.Target != start) return (Arm64StubKind.FlagBranch, second.Target);
            return null;
        }
        if (first.Op != A64Op.Bl) return null;
        A64Instruction next = A64Decoder.Decode(BitConverter.ToUInt32(bytes[4..]), start + 4);
        if (next.Op == A64Op.Barrier)
        {
            if (bytes.Length < 12) return null;
            A64Instruction last = A64Decoder.Decode(BitConverter.ToUInt32(bytes[8..]), start + 8);
            if (last.Op == A64Op.Ret) return (Arm64StubKind.CallBarrierReturn, first.Target);
            return null;
        }
        // "bl helper; ret": the result is returned as it is.
        if (next.Op == A64Op.Ret) return (Arm64StubKind.Branch, first.Target);
        return null;
    }

    /// <summary>
    /// An array type's own element accessors (GetAt, SetAt, GetAddressAt), which the compiler keeps as functions
    /// of their own, one per element type: the library has those of the types its builds used. Each is the
    /// bounds check and one access, and nothing else: "cmp edx, [rcx+max_length]; jae throw; one load, store or
    /// lea of [rcx+rdx*size+elements] from or into the argument or result register; ret", the throw being a call
    /// to the identified index-out-of-range thrower. Only accessors of values in one register come out this way
    /// (references go through a write barrier, structs are copied), which is what the translation takes.
    /// </summary>
    private static List<ulong> AddArrayAccessors(Il2CppModel model, ModelCodeContext context, CodeIndex code, RuntimeHelpers helpers)
    {
        var added = new List<ulong>();
        if (!helpers.ByAddress.Values.Any(i => i.Kind == HelperKind.ThrowIndexOutOfRange)) return added;
        foreach (ulong start in context.FunctionStarts)
        {
            if (context.IsManaged(start) || helpers.At(start) != null || ArrayAccessor(model, code, helpers, start) is not { } kind) continue;
            string name = kind switch { HelperKind.ArrayGetAt => "GetAt", HelperKind.ArraySetAt => "SetAt", _ => "GetAddressAt" };
            helpers.Add(start, kind == HelperKind.ArraySetAt
                ? new HelperInfo(kind, 3, false, false, name + " (by its code)")
                : new HelperInfo(kind, 2, false, true, name + " (by its code)"));
            added.Add(start);
        }
        return added;
    }

    private const int ArrayLengthOffset = 0x18, ArrayElementsOffset = 0x20;

    private static HelperKind? ArrayAccessor(Il2CppModel model, CodeIndex code, RuntimeHelpers helpers, ulong start)
    {
        List<Instruction> body = Decode(model, start, 8);
        int i = 0;
        int frame = 0;
        if (i < body.Count && body[i] is { Mnemonic: Mnemonic.Sub, Op0Register: Register.RSP, Op1Kind: OpKind.Immediate8to64 or OpKind.Immediate32to64 } sub)
        {
            frame = (int)sub.GetImmediate(1);
            i++;
        }
        // The bounds check.
        if (i + 1 >= body.Count || body[i] is not { Mnemonic: Mnemonic.Cmp, Op0Kind: OpKind.Register, Op1Kind: OpKind.Memory } check ||
            check.Op0Register is not (Register.EDX or Register.RDX) || check.MemoryBase != Register.RCX || check.MemoryIndex != Register.None ||
            check.MemoryDisplacement64 != ArrayLengthOffset)
            return null;
        if (body[i + 1] is not { Mnemonic: Mnemonic.Jae, Op0Kind: OpKind.NearBranch64 } jump || !Throws(model, code, helpers, jump.NearBranchTarget)) return null;
        i += 2;
        // The access.
        if (i >= body.Count) return null;
        Instruction access = body[i++];
        HelperKind kind;
        bool element(int operand) =>
            access.GetOpKind(operand) == OpKind.Memory && access.MemoryBase == Register.RCX && access.MemoryIndex == Register.RDX &&
            access.MemoryDisplacement64 == ArrayElementsOffset && access.MemorySegment == Register.DS;
        if (access.Mnemonic == Mnemonic.Lea && access.Op0Register == Register.RAX && element(1)) kind = HelperKind.ArrayGetAddressAt;
        else if (access.Mnemonic is Mnemonic.Mov or Mnemonic.Movss or Mnemonic.Movsd && element(0) && access.Op1Kind == OpKind.Register &&
                 access.Op1Register.GetFullRegister() is Register.R8 or Register.ZMM2)
            kind = HelperKind.ArraySetAt;
        else if (access.Mnemonic is Mnemonic.Mov or Mnemonic.Movzx or Mnemonic.Movsx or Mnemonic.Movss or Mnemonic.Movsd && element(1) &&
                 access.Op0Kind == OpKind.Register && access.Op0Register.GetFullRegister() is Register.RAX or Register.ZMM0)
            kind = HelperKind.ArrayGetAt;
        else return null;
        // Nothing else before the return.
        if (frame != 0)
        {
            if (i >= body.Count || body[i] is not { Mnemonic: Mnemonic.Add, Op0Register: Register.RSP } add || (int)add.GetImmediate(1) != frame) return null;
            i++;
        }
        return i < body.Count && body[i].Mnemonic == Mnemonic.Ret && body[i].OpCount == 0 ? kind : null;
    }

    /// <summary>Whether the code at the address calls or jumps to the index-out-of-range thrower first thing.</summary>
    private static bool Throws(Il2CppModel model, CodeIndex code, RuntimeHelpers helpers, ulong at)
    {
        List<Instruction> body = Decode(model, at, 1);
        return body.Count == 1 && body[0].Mnemonic is Mnemonic.Call or Mnemonic.Jmp && body[0].Op0Kind == OpKind.NearBranch64 &&
               (helpers.KindAt(body[0].NearBranchTarget) == HelperKind.ThrowIndexOutOfRange ||
                helpers.KindAt(code.ThunkTarget(body[0].NearBranchTarget)) == HelperKind.ThrowIndexOutOfRange);
    }

    private static List<Instruction> Decode(Il2CppModel model, ulong start, int count)
    {
        var list = new List<Instruction>();
        ReadOnlySpan<byte> bytes = model.Image.SpanToSectionEnd(start);
        if (bytes.Length == 0) return list;
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes[..Math.Min(bytes.Length, count * 15)].ToArray()), start);
        while (list.Count < count)
        {
            decoder.Decode(out Instruction ins);
            if (ins.IsInvalid) break;
            list.Add(ins);
            if (ins.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch) break;
        }
        return list;
    }

    /// <summary>
    /// A support function can be a wrapper that does nothing but widen its 32-bit arguments to 64 bits and jump to
    /// the function that does the work: SZArrayNew(klass, uint32 length) is "mov edx, edx; jmp Array::NewSpecific".
    /// The library recognizes the wrapper, but code built with whole-program optimization mostly calls the function
    /// behind it, passing the length already widened. That function does what the wrapper does, for every argument
    /// the wrapper can pass on, and is the same helper. (Not where something else is known to be there, nor a
    /// compiled method, nor where the wrapper does anything but widen a register into itself.)
    /// </summary>
    private static int AddWidenedTargets(Il2CppModel model, ModelCodeContext context, CodeIndex code, RuntimeHelpers helpers)
    {
        int added = 0;
        foreach (var (address, info) in helpers.ByAddress.ToList())
        {
            if (info.Kind == HelperKind.None || WidenedJumpTarget(model, address) is not { } next) continue;
            ulong target = code.ThunkTarget(next);
            foreach (ulong at in new[] { next, target }.Distinct())
            {
                if (at == address || context.IsManaged(at) || helpers.At(at) != null) continue;
                helpers.Add(at, info with { Name = info.Name + " (the function it widens its arguments for)" });
                added++;
            }
        }
        return added;
    }

    /// <summary>Where the function jumps when all it does before is "mov r32, r32" of an argument register into itself.</summary>
    private static ulong? WidenedJumpTarget(Il2CppModel model, ulong start)
    {
        ReadOnlySpan<byte> bytes = model.Image.SpanToSectionEnd(start);
        if (bytes.Length == 0) return null;
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes[..Math.Min(bytes.Length, 64)].ToArray()), start);
        bool widens = false;
        for (int i = 0; i < 5; i++)
        {
            decoder.Decode(out Instruction ins);
            if (ins.IsInvalid) return null;
            if (ins.Mnemonic == Mnemonic.Jmp && ins.Op0Kind == OpKind.NearBranch64)
                return widens ? ins.NearBranchTarget : null;
            if (ins.Mnemonic != Mnemonic.Mov || ins.Op0Kind != OpKind.Register || ins.Op1Kind != OpKind.Register ||
                ins.Op0Register != ins.Op1Register || ins.Op0Register is not (Register.ECX or Register.EDX or Register.R8D or Register.R9D))
                return null;
            widens = true;
        }
        return null;
    }




}
