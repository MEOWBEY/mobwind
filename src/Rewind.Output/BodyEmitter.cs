// Modified by xob0t (2026): inlined constructor folding, bits read as float/double.
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using Rewind.Analysis.Hir;
using Rewind.Model;
using Rewind.Runtime;
using MethodBody = Mono.Cecil.Cil.MethodBody;

namespace Rewind.Output;

/// <summary>
/// Writes a recovered method body as IL into the rebuilt assembly. The body is already expressed in managed
/// terms (fields, calls, typed locals, basic blocks), so this is a direct, statement-by-statement translation;
/// turning the result into structured C# is left to an IL decompiler.
///
/// Whatever the recovery could not express stays visible: it becomes a call to a marker method whose string
/// argument describes the missing piece, instead of being dropped or guessed.
/// </summary>
public sealed partial class BodyEmitter
{
    private readonly AssemblyEmitter _emitter;
    private readonly Il2CppModel _model;
    private readonly Dictionary<ModuleDefinition, Markers> _markers = [];
    private readonly DoubleBitCast _doubleBitCast = new();

    /// <summary>
    /// How to make an object without running a constructor (and Type.GetTypeFromHandle, which it needs): the
    /// form an inlined constructor takes when its statements could not be put back into a "new" expression.
    /// </summary>
    public MethodDef? RawAllocator, TypeFromHandle;

    private sealed class Markers
    {
        public MethodDefinition Opaque = null!, Effect = null!, Note = null!, Reference = null!;


}

    public BodyEmitter(AssemblyEmitter emitter, Il2CppModel model)
    {
        _emitter = emitter;
        _model = model;
    }

    /// <summary>Thrown when a construct has no IL form yet; the method then keeps its placeholder body.</summary>
    private sealed class CannotEmit(string why) : Exception(why);

    /// <summary>Replaces the placeholder body of <paramref name="method"/>. Returns null on success, else why not.</summary>
    public string? Emit(MethodDef method, HMethod h)
    {
        return EmitTo(method,h,_emitter[method]);
    }

    internal string? EmitTo(MethodDef method,HMethod h,MethodDefinition target)
    {
        MethodBody saved = target.Body;
        try
        {
            // (An assembly that gets recovered code has the markers' class, used or not: the C# written from it may
            // name "__Rewind.Unset<T>.Value" for a "ref" variable - see RefLocals - whatever the code itself needed.)
            MarkersFor(target.Module);
            var body = new MethodBody(target) { InitLocals = true };
            new Writer(this, method, h, target, body).Run();
            // HIR already folds many List.Add diamonds. A final exact
            // IL-shape pass handles only the remaining proven patterns.
            if (Environment.GetEnvironmentVariable("REWIND_NO_LIST_APPEND_IL_FOLDING") == null &&
                ListAppendIlFolding.Run(body) is int folded && folded > 0)
                h.Notes.Add($"public List.Add restored from {folded} complete emitted capacity diamond(s)");
            if (Environment.GetEnvironmentVariable("REWIND_NO_LIST_CLEAR_IL_FOLDING") == null &&
                ListClearIlFolding.Run(body) is int cleared && cleared>0)
                h.Notes.Add($"public List.Clear restored from {cleared} complete emitted clear tail(s)");
            if (Environment.GetEnvironmentVariable("REWIND_NO_DOUBLE_BITCAST_LAYOUT") == null &&
                _model.FindType("System.ValueType") is { } valueType &&
                _doubleBitCast.Run(body,_emitter.Import(target.Module,valueType)) is int bitcasts && bitcasts>0)
                h.Notes.Add($"restored {bitcasts} integer-to-double bit reinterpretation(s) with primitive explicit layout");
            if (Environment.GetEnvironmentVariable("REWIND_NO_VIRTUAL_DELEGATE_DUP") == null &&
                VirtualDelegateDup.Run(body) is int delegates && delegates>0)
                h.Notes.Add($"canonical virtual delegate construction restored at {delegates} identical receiver load(s)");
            if (ReadOnlyFieldReadIlFolding.Run(body) is int readonlyReads && readonlyReads > 0)
                h.Notes.Add($"restored {readonlyReads} readonly struct field value read(s)");
            if (Environment.GetEnvironmentVariable("REWIND_UNITASK_IL_FOLDING") == "1" &&
                UniTaskIlFolding.Run(body) is int uniTaskFolded && uniTaskFolded > 0)
                h.Notes.Add($"folded {uniTaskFolded} UniTask awaiter/status sequence(s) to public API");
            body.OptimizeMacros();
            target.Body = body;
            return null;
        }
        catch (CannotEmit e)
        {
            target.Body = saved;
            return e.Message;
        }
    }

    // ---- marker methods ----------------------------------------------------------------------------------------

    private Markers MarkersFor(ModuleDefinition module)
    {
        if (_markers.TryGetValue(module, out Markers? known)) return known;
        TypeDef? objectType = _model.FindType("System.Object");
        TypeDef? exceptionType = _model.FindType("System.NotSupportedException") ?? _model.FindType("System.Exception");
        MethodDef? exceptionCtor = exceptionType?.Methods.FirstOrDefault(m =>
            m.Name == ".ctor" && m.Parameters.Length == 1 && m.Parameters[0].Type is PrimitiveSig { Element: Il2CppTypeEnum.String });
        if (objectType == null || exceptionCtor == null) throw new CannotEmit("the class library lacks the types the markers need");

        TypeReference voidType = _emitter.Import(module, _model.Sigs.Primitive(Il2CppTypeEnum.Void));
        TypeReference stringType = _emitter.Import(module, _model.Sigs.Primitive(Il2CppTypeEnum.String));
        var holder = new TypeDefinition("", "__Rewind",
            TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _emitter.Import(module, objectType));
        module.Types.Add(holder);

        MethodDefinition Define(string name, bool generic, bool throws)
        {
            var m = new MethodDefinition(name, MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, voidType);
            if (generic)
            {
                var t = new GenericParameter("T", m);
                m.GenericParameters.Add(t);
                m.ReturnType = t;
            }
            m.Parameters.Add(new ParameterDefinition("what", ParameterAttributes.None, stringType));
            m.Body = new MethodBody(m);
            ILProcessor il = m.Body.GetILProcessor();
            if (throws)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Newobj, _emitter.ImportMethod(module, exceptionCtor));
                il.Emit(OpCodes.Throw);
            }
            else il.Emit(OpCodes.Ret);
            holder.Methods.Add(m);
            return m;
        }

        // T Reference<T>(long bits): a number the recovered code uses as an object (a value whose type was not
        // found, read as its bits). It says so where C# would otherwise need a cast no compiler takes
        // ("(Enemy)number"), and throws like the other markers: what the object was is not known.
        MethodDefinition DefineReference()
        {
            var m = new MethodDefinition("Reference", MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, voidType);
            var t = new GenericParameter("T", m);
            m.GenericParameters.Add(t);
            m.ReturnType = t;
            m.Parameters.Add(new ParameterDefinition("bits", ParameterAttributes.None, _emitter.Import(module, _model.Sigs.Primitive(Il2CppTypeEnum.I8))));
            m.Body = new MethodBody(m);
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldstr, "a number used as an object: what object it was is not known");
            il.Emit(OpCodes.Newobj, _emitter.ImportMethod(module, exceptionCtor));
            il.Emit(OpCodes.Throw);
            holder.Methods.Add(m);
            return m;
        }

        // Unset<T>.Value: what a "ref" variable refers to in C# before it is given a place (see RefLocals). No code
        // reads or writes it.
        var unset = new TypeDefinition("", "Unset`1",
            TypeAttributes.NestedAssembly | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _emitter.Import(module, objectType));
        var unsetType = new GenericParameter("T", unset);
        unset.GenericParameters.Add(unsetType);
        unset.Fields.Add(new FieldDefinition("Value", FieldAttributes.Assembly | FieldAttributes.Static, unsetType));
        holder.NestedTypes.Add(unset);

        var markers = new Markers
        {
            Opaque = Define("Opaque", generic: true, throws: true),
            Effect = Define("Effect", generic: false, throws: true),
            Note = Define("Note", generic: false, throws: false),
            Reference = DefineReference(),
        };
        _markers[module] = markers;
        return markers;
    }

    // ---- one method --------------------------------------------------------------------------------------------

    private sealed class Writer
    {
        private readonly BodyEmitter _owner;
        private readonly AssemblyEmitter _e;
        private readonly Il2CppModel _model;
        private readonly MethodDef _method;
        private readonly HMethod _h;
        private readonly ModuleDefinition _module;
        private readonly MethodBody _body;
        private readonly ILProcessor _il;
        private readonly Dictionary<HVar, VariableDefinition> _locals = [];
        private readonly Dictionary<HBlock, Instruction> _labels = [];
        /// <summary>The try region scope of the block being written (see HBlock.Scope).</summary>
        private int _scope = -1;
        /// <summary>Inside try regions a return stores its value and leaves to this shared epilogue.</summary>
        private Instruction? _epilogue;
        private VariableDefinition? _returnLocal;

        /// <summary>One step of the layout: a block, or the start of a try region, of its handler, or the end of the handler.</summary>
        private readonly record struct Item(HBlock? Block, int Mark, HTryRegion? Region);

        public Writer(BodyEmitter owner, MethodDef method, HMethod h, MethodDefinition target, MethodBody body)
        {
            _owner = owner;
            _e = owner._emitter;
            _model = owner._model;
            _method = method;
            _h = h;
            _module = target.Module;
            _body = body;
            _il = body.GetILProcessor();
        }

        private TypeReference Ref(TypeSig? sig) => _e.Import(_module, sig ?? _model.Sigs.Primitive(Il2CppTypeEnum.I4));

        /// <summary>A type parameter of the method being written, or of its class: one it can name. Null for anything else.</summary>
        private GenericParamSig? Own(TypeSig? t) =>
            t is GenericParamSig p && (Array.IndexOf(_method.DeclaringType.GenericParameters, p.Parameter) >= 0 || Array.IndexOf(_method.GenericParameters, p.Parameter) >= 0) ? p : null;

        private static bool OpenOnlyIn(TypeSig? t, MethodDef method) => t switch
        {
            null => true,
            GenericParamSig p => Array.IndexOf(method.DeclaringType.GenericParameters, p.Parameter) >= 0 || Array.IndexOf(method.GenericParameters, p.Parameter) >= 0,
            GenericInstSig g => g.Arguments.All(a => OpenOnlyIn(a, method)),
            SzArraySig s => OpenOnlyIn(s.ElementType, method),
            ArraySig a => OpenOnlyIn(a.ElementType, method),
            PointerSig p => OpenOnlyIn(p.ElementType, method),
            ByRefSig r => OpenOnlyIn(r.ElementType, method),
            _ => !t.ContainsGenericParameter,
        };

        private static bool OpaqueResultArgument(TypeSig type) => type switch
        {
            PointerSig or ByRefSig or OpaqueSig => false,
            PrimitiveSig p => p.Element is Il2CppTypeEnum.Boolean or Il2CppTypeEnum.Char or
                Il2CppTypeEnum.I1 or Il2CppTypeEnum.U1 or Il2CppTypeEnum.I2 or Il2CppTypeEnum.U2 or
                Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4 or Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 or
                Il2CppTypeEnum.R4 or Il2CppTypeEnum.R8 or Il2CppTypeEnum.I or Il2CppTypeEnum.U or
                Il2CppTypeEnum.String or Il2CppTypeEnum.Object,
            TypeDefSig d => !d.Definition.IsByRefLike && !d.Definition.IsGenericDefinition,
            GenericInstSig g => !g.Definition.IsByRefLike &&
                g.Arguments.Length == g.Definition.GenericParameters.Length && g.Arguments.All(OpaqueResultArgument),
            SzArraySig a => OpaqueResultArgument(a.ElementType),
            ArraySig a => OpaqueResultArgument(a.ElementType),
            GenericParamSig => true, // caller ownership is checked separately by OpenOnlyIn
            _ => false
        };

        public void Run()
        {
            foreach (HVar v in _h.Locals)
            {
                // A type parameter of the method's own, or of its class, is a type like any other here.
                if (v.Type.ContainsGenericParameter && !OpenOnlyIn(v.Type, _method)) throw new CannotEmit("local of an open generic type");
                var local = new VariableDefinition(Ref(v.Type));
                _body.Variables.Add(local);
                _locals[v] = local;
            }
            foreach (HBlock b in _h.Blocks) _labels[b] = Instruction.Create(OpCodes.Nop);

            if (_h.Problems.Count != 0)
            {
                string note = $"{_h.Problems.Count} part(s) of this method were not recovered: " + string.Join("; ", _h.Problems.Distinct().Take(4));
                _il.Emit(OpCodes.Ldstr, note);
                _il.Emit(OpCodes.Call, _owner.MarkersFor(_module).Note);
            }

            if (_h.TryRegions.Count != 0)
            {
                _epilogue = Instruction.Create(OpCodes.Nop);
                if (!_method.ReturnType.IsVoid)
                {
                    _returnLocal = new VariableDefinition(Ref(_method.ReturnType));
                    _body.Variables.Add(_returnLocal);
                }
            }

            List<Item> items = Layout();
            var tryStart = new Dictionary<HTryRegion, Instruction>();
            var handlerStart = new Dictionary<HTryRegion, Instruction>();
            var handlerEnd = new Dictionary<HTryRegion, int>();
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item.Block is not { } block)
                {
                    HTryRegion region = item.Region!;
                    switch (item.Mark)
                    {
                        case 0:
                            tryStart[region] = _labels[region.Entry];
                            break;
                        case 1:
                        {
                            if (region.Finally)
                            {
                                // A finally handler is entered with nothing on the stack.
                                Instruction enter = Instruction.Create(OpCodes.Nop);
                                _il.Append(enter);
                                handlerStart[region] = enter;
                                break;
                            }
                            // The handler starts with the caught exception on the stack.
                            Instruction store = Instruction.Create(OpCodes.Stloc, _locals[region.Exception]);
                            _il.Append(store);
                            handlerStart[region] = store;
                            break;
                        }
                        default:
                            handlerEnd[region] = _body.Instructions.Count;
                            break;
                    }
                    continue;
                }
                _scope = block.Scope;
                _il.Append(_labels[block]);
                // Control may fall into the next block, and into the start of a try region, but never out of one.
                HBlock? next = i + 1 < items.Count ? items[i + 1].Block : null;
                if (next == null && i + 2 < items.Count && items[i + 1].Mark == 0 && items[i + 2].Block is { } entry &&
                    ReferenceEquals(entry, items[i + 1].Region!.Entry))
                    next = entry;
                bool terminated = false;
                foreach (HStmt s in block.Statements) terminated = Statement(s, next);
                if (!terminated)
                {
                    // A block that simply ends continues nowhere defined; make that explicit and verifiable.
                    if (next == null || block.Statements.Count == 0 || block.Statements[^1] is not HJump)
                    {
                        _il.Emit(OpCodes.Ldstr, "control reaches the end of a block");
                        _il.Emit(OpCodes.Call, _owner.MarkersFor(_module).Effect);
                        EmitDefaultReturn();
                    }
                }
            }

            if (_epilogue != null)
            {
                _il.Append(_epilogue);
                if (_returnLocal != null) _il.Emit(OpCodes.Ldloc, _returnLocal);
                _il.Emit(OpCodes.Ret);
                // Nested regions come before the regions around them.
                foreach (HTryRegion region in _h.TryRegions.Values.OrderByDescending(r => Depth(r.Outer)))
                {
                    if (!tryStart.ContainsKey(region) || !handlerStart.ContainsKey(region) || !handlerEnd.ContainsKey(region))
                        throw new CannotEmit("try region not laid out");
                    var clause = new ExceptionHandler(region.Finally ? ExceptionHandlerType.Finally : ExceptionHandlerType.Catch)
                    {
                        TryStart = tryStart[region],
                        TryEnd = handlerStart[region],
                        HandlerStart = handlerStart[region],
                        HandlerEnd = _body.Instructions[handlerEnd[region]],
                    };
                    if (!region.Finally) clause.CatchType = Ref(region.Exception.Type);
                    _body.ExceptionHandlers.Add(clause);
                }
            }
        }

        private int Depth(int scope)
        {
            int depth = 0;
            for (int s = scope; s >= 0 && depth < 64; s = _h.OuterOf(s)) depth++;
            return depth;
        }

        /// <summary>
        /// The order blocks are written in. Without try regions it is the method's own. With them, each region is
        /// written in one piece right after the block that enters it - its protected code from its first block,
        /// then its handler - as IL requires.
        /// </summary>
        private List<Item> Layout()
        {
            var items = new List<Item>();
            if (_h.TryRegions.Count == 0)
            {
                foreach (HBlock b in _h.Blocks) items.Add(new Item(b, -1, null));
                return items;
            }
            var placed = new HashSet<HBlock>();
            var placedRegions = new HashSet<HTryRegion>();
            void Scope(int scope, HBlock first)
            {
                foreach (HBlock b in _h.Blocks.Where(b => ReferenceEquals(b, first)).Concat(_h.Blocks.Where(b => !ReferenceEquals(b, first))))
                {
                    if (b.Scope != scope || !placed.Add(b)) continue;
                    items.Add(new Item(b, -1, null));
                    if (b.Statements.Count == 0 || b.Statements[^1] is not HJump jump) continue;
                    foreach (HTryRegion r in _h.TryRegions.Values)
                        if (r.Outer == scope && ReferenceEquals(r.Entry, jump.Target) && placedRegions.Add(r))
                        {
                            items.Add(new Item(null, 0, r));
                            Scope(2 * r.Index, r.Entry);
                            items.Add(new Item(null, 1, r));
                            Scope(2 * r.Index + 1, r.HandlerEntry);
                            items.Add(new Item(null, 2, r));
                        }
                }
            }
            Scope(-1, _h.Blocks[0]);
            if (placed.Count != _h.Blocks.Count) throw new CannotEmit("try regions could not be laid out");
            return items;
        }

        /// <summary>True when going from the current block to <paramref name="target"/> leaves a try region or handler.</summary>
        private bool Leaves(HBlock target)
        {
            if (target.Scope == _scope) return false;
            foreach (HTryRegion r in _h.TryRegions.Values)
                if (ReferenceEquals(r.Entry, target) && r.Outer == _scope)
                    return false; // entering a region at its start
            return true;
        }

        /// <summary>Continues at <paramref name="target"/>: falls through, branches, or leaves the region it is in.</summary>
        private void Transfer(HBlock target, HBlock? next)
        {
            if (Leaves(target)) _il.Emit(OpCodes.Leave, _labels[target]);
            else if (!ReferenceEquals(target, next)) _il.Emit(OpCodes.Br, _labels[target]);
        }

        private bool InHandler()
        {
            for (int s = _scope, guard = 0; s >= 0 && guard < 64; guard++, s = _h.OuterOf(s))
                if ((s & 1) == 1 && !(_h.TryRegions.TryGetValue(s >> 1, out HTryRegion? region) && region.Finally)) return true;
            return false;
        }

        /// <summary>Returns the value on the stack (if any): directly, or through the epilogue from inside a try region.</summary>
        private void EmitReturn()
        {
            if (_scope < 0 || _epilogue == null)
            {
                _il.Emit(OpCodes.Ret);
                return;
            }
            if (_returnLocal != null) _il.Emit(OpCodes.Stloc, _returnLocal);
            _il.Emit(OpCodes.Leave, _epilogue);
        }

        private void EmitDefaultReturn()
        {
            if (!_method.ReturnType.IsVoid) Default(_method.ReturnType);
            EmitReturn();
        }

        // ---- statements ----------------------------------------------------------------------------------------

        /// <summary>Emits one statement; returns true when control cannot continue past it.</summary>
        private bool Statement(HStmt s, HBlock? next)
        {
            switch (s)
            {
                case HAssign a:
                    Assign(a.Target, a.Value);
                    return false;
                case HEval e:
                    if (e.Expression is HOpaque opaque)
                    {
                        EmitOpaqueOperands(opaque);
                        _il.Emit(OpCodes.Ldstr, opaque.Remark ? opaque.Problem ?? Describe(opaque) : Describe(opaque));
                        _il.Emit(OpCodes.Call, opaque.Remark ? _owner.MarkersFor(_module).Note : _owner.MarkersFor(_module).Effect);
                        return false;
                    }
                    Value(e.Expression);
                    if (!IsVoid(e.Expression)) _il.Emit(OpCodes.Pop);
                    return false;
                case HReturn r:
                    if (r.Value != null && AggregateReferenceReturns.Error(r.Value, _method, _model.Sigs) is { } returnError)
                        throw new CannotEmit(returnError);
                    if (r.Value != null && !_method.ReturnType.IsVoid) ValueAs(r.Value, _method.ReturnType);
                    else if (!_method.ReturnType.IsVoid) Default(_method.ReturnType);
                    EmitReturn();
                    return true;
                case HThrow t:
                    if (t.Exception == null)
                    {
                        if (!InHandler()) throw new CannotEmit("rethrow outside a catch clause");
                        _il.Emit(OpCodes.Rethrow);
                    }
                    else if (t.Exception is HOpaque marker)
                    {
                        EmitOpaqueOperands(marker);
                        _il.Emit(OpCodes.Ldstr, Describe(marker));
                        _il.Emit(OpCodes.Call, _owner.MarkersFor(_module).Effect);
                        EmitDefaultReturn();
                    }
                    else
                    {
                        // (A number thrown - an exception object whose type was not found: as the exception it is used as.)
                        if (_model.FindType("System.Exception")?.Sig is { } exception && NumberForReference(t.Exception, exception)) ReferenceOf(t.Exception, exception);
                        else Value(t.Exception);
                        _il.Emit(OpCodes.Throw);
                    }
                    return true;
                case HEndFinally:
                    _il.Emit(OpCodes.Endfinally);
                    return true;
                case HJump j:
                    Transfer(j.Target, next);
                    return true;
                case HBranch b:
                    Value(b.Condition);
                    if (!Leaves(b.WhenTrue)) _il.Emit(OpCodes.Brtrue, _labels[b.WhenTrue]);
                    else
                    {
                        Instruction otherwise = Instruction.Create(OpCodes.Nop);
                        _il.Emit(OpCodes.Brfalse, otherwise);
                        _il.Emit(OpCodes.Leave, _labels[b.WhenTrue]);
                        _il.Append(otherwise);
                    }
                    Transfer(b.WhenFalse, next);
                    return true;
                case HSwitch sw:
                {
                    Value(sw.Value);
                    if (Bits(sw.Value.Type) == 64) _il.Emit(OpCodes.Conv_U4);
                    // Cases that leave the region go through a stub that does.
                    var stubs = new List<(Instruction Stub, HBlock Target)>();
                    Instruction[] labels = sw.Targets.Select(t =>
                    {
                        if (!Leaves(t)) return _labels[t];
                        Instruction stub = Instruction.Create(OpCodes.Leave, _labels[t]);
                        stubs.Add((stub, t));
                        return stub;
                    }).ToArray();
                    _il.Emit(OpCodes.Switch, labels);
                    Transfer(sw.Default, null);
                    foreach (var (stub, _) in stubs) _il.Append(stub);
                    return true;
                }
                default:
                    throw new CannotEmit("statement " + s.GetType().Name);
            }
        }

        private void Assign(HExpr target, HExpr value)
        {
            switch (target)
            {
                case HLocal l:
                    ValueAs(value, l.Variable.Type);
                    _il.Emit(OpCodes.Stloc, _locals[l.Variable]);
                    return;
                case HArg a when a.Index >= 0:
                    ValueAs(value, ParameterType(a.Index));
                    _il.Emit(OpCodes.Starg, _body.Method.Parameters[a.Index]);
                    return;
                case HField f:
                {
                    FieldReference field = _e.ImportField(_module, f.Field, f.DeclaringType);
                    if (f.Object == null)
                    {
                        ValueAs(value, f.Type ?? f.Field.Type);
                        _il.Emit(OpCodes.Stsfld, field);
                        return;
                    }
                    Owner(f.Object, f.DeclaringType ?? f.Field.DeclaringType.Sig);
                    ValueAs(value, f.Type ?? f.Field.Type);
                    _il.Emit(OpCodes.Stfld, field);
                    return;
                }
                case HElement el:
                    if (el.Array.Type is ArraySig rectangular)
                    {
                        RectangularIndices(el, rectangular);
                        ValueAs(value, el.Type);
                        _il.Emit(OpCodes.Call, RectangularMember(rectangular, "Set"));
                        return;
                    }
                    Value(el.Array);
                    Index(el.Index);
                    ValueAs(value, el.Type);
                    // Boolean arrays use the CLI byte storage opcodes. The
                    // evaluation stack still carries int32 values for bool.
                    if (el.Type is PrimitiveSig { Element: Il2CppTypeEnum.Boolean } &&
                        el.Array.Type is SzArraySig { ElementType: PrimitiveSig { Element: Il2CppTypeEnum.Boolean } })
                        _il.Emit(OpCodes.Stelem_I1);
                    else
                        _il.Emit(OpCodes.Stelem_Any, Ref(el.Type));
                    return;
                case HDeref d:
                    Value(d.Pointer);
                    ValueAs(value, d.Type);
                    if (d.Unaligned) _il.Emit(OpCodes.Unaligned, (byte)1);
                    _il.Emit(OpCodes.Stobj, Ref(d.Type));
                    return;
                case HArg a when a.Index < 0 && a.Type is { IsValueType: true }:
                    if (!_body.Method.HasThis) throw new CannotEmit("receiver-elided original body writes this");
                    // "this = value" in a struct method.
                    _il.Emit(OpCodes.Ldarg_0);
                    ValueAs(value, a.Type);
                    _il.Emit(OpCodes.Stobj, Ref(a.Type));
                    return;
                default:
                    throw new CannotEmit("assignment to " + target.GetType().Name);
            }
        }

        // ---- expressions ---------------------------------------------------------------------------------------

        private static bool IsVoid(HExpr e) => e switch
        {
            HCall c => c.Type == null ? c.Method.ReturnType.IsVoid : c.Type.IsVoid,
            HIndirectCall c => c.Type?.IsVoid == true,
            _ => false,
        };

        private static bool IsValueType(TypeSig? t) => t is { IsValueType: true } and not PrimitiveSig && t.Definition is not { IsEnum: true };

        private static int Bits(TypeSig? t) => t switch
        {
            PrimitiveSig p => p.Element switch
            {
                Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 or Il2CppTypeEnum.R8 or Il2CppTypeEnum.I or Il2CppTypeEnum.U => 64,
                Il2CppTypeEnum.Void => 0,
                _ => 32,
            },
            { Definition: { IsEnum: true, EnumUnderlyingType: { } u } } => Bits(u),
            PointerSig or ByRefSig => 64,
            _ => 0,
        };

        private static bool IsFloat(TypeSig? t) => t is PrimitiveSig { Element: Il2CppTypeEnum.R4 or Il2CppTypeEnum.R8 };

        private static bool IsUnsigned(TypeSig? t) => t is PrimitiveSig
        {
            Element: Il2CppTypeEnum.U1 or Il2CppTypeEnum.U2 or Il2CppTypeEnum.U4 or Il2CppTypeEnum.U8 or Il2CppTypeEnum.U or Il2CppTypeEnum.Char
        } or PointerSig;

        private TypeSig ParameterType(int index) =>
            index >= 0 && index < _method.Parameters.Length ? _method.Parameters[index].Type : _model.Sigs.Primitive(Il2CppTypeEnum.I4);

        private string Describe(HExpr e) => HirPrinter.Print(e, _h);

        /// <summary>The integer width an expression has on the IL stack: 64 for long and native int, else 32.</summary>
        private int StackBits(HExpr e) => e switch
        {
            HLocal l => Bits(l.Variable.Type),
            HArg a when a.Index >= 0 => Bits(ParameterType(a.Index)),
            HArg a => Bits(a.Type),
            HBinary b => StackBits(b.Left) == 64 ||
                         (b.Op is not (HBinaryOp.Shl or HBinaryOp.Shr or HBinaryOp.ShrUn) && StackBits(b.Right) == 64)
                ? 64 : 32,
            HConv c => Bits(c.Type),
            HCompare => 32,
            HSelect s => Bits(s.Type),
            _ => Bits(e.Type),
        };

        // Managed reference downcasts are explicit IL operations. IL2CPP
        // sometimes leaves only the checked native type test in a getter;
        // recover that cast when the declared destination is a strict subtype
        // of the recovered source type (e.g. Graphic -> Image).
        private bool IsReferenceAssignable(TypeSig from, TypeSig to)
        {
            if (ReferenceEquals(from, to)) return true;
            TypeDef? target = to.Definition;
            if (target == null) return false;
            for (TypeSig? t = from; t?.Definition != null;)
            {
                TypeDef def = t.Definition;
                if (ReferenceEquals(def, target)) return true;
                if (target.IsInterface)
                    foreach (TypeSig iface in def.Interfaces)
                        if (ReferenceEquals(iface.Definition, target)) return true;
                if (def.BaseType == null) break;
                t = _model.Sigs.Substitute(def.BaseType, t is GenericInstSig g ? g.Arguments : [], []);
            }
            return false;
        }
        // ldloc pushes the declared local type even when a merge read has no annotation.
        private static TypeSig? EmittedType(HExpr e)
        {
            if (e is HLocal local) return local.Variable.Type;
            if (e is not HBinary binary) return e.Type;
            TypeSig? left = EmittedType(binary.Left), right = EmittedType(binary.Right);
            if (IsFloat(left) || IsFloat(right)) return e.Type ?? left ?? right;
            if (left is not PrimitiveSig || right is not PrimitiveSig) return e.Type;
            bool shift = binary.Op is HBinaryOp.Shl or HBinaryOp.Shr or HBinaryOp.ShrUn;
            TypeSig actual = Bits(left) == 64 || shift ? left : right;
            // Binary emits at the operands' stack width; an expression annotation does not narrow it.
            return Bits(e.Type) == Bits(actual) ? e.Type : actual;
        }

        /// <summary>Pushes a value and adapts integer width to what the destination holds.</summary>
        private void ValueAs(HExpr e, TypeSig? target)
        {
            TypeSig? source = EmittedType(e);
            // "null" given to a T is T's nothing: null only where T is a class.
            if (Own(target) is { } openTarget && e is HConst { Value: null })
            {
                Default(openTarget);
                return;
            }
            if (NumberForReference(e, target))
            {
                ReferenceOf(e, target!);
                return;
            }
            Value(e);
            if (target != null && e.Type != null &&
                !IsValueType(e.Type) && !IsValueType(target) &&
                IsReferenceAssignable(target, e.Type) &&
                !IsReferenceAssignable(e.Type, target))
            {
                _il.Emit(OpCodes.Castclass, Ref(target));
                return;
            }
            // The address of a local handed over as an unmanaged pointer: "&local" (ldloca, conv.u).
            if (target is PointerSig && (e is HAddressOf || source is ByRefSig))
            {
                _il.Emit(OpCodes.Conv_U);
                return;
            }
            // A T handed on as something else - an object, the class or interface it is declared to be - is
            // boxed, which leaves a reference what it is; something else handed on as a T is taken out likewise.
            if (Own(source) is { } from)
            {
                if (target != null && !ReferenceEquals(target, from) && target is not (GenericParamSig or ByRefSig or PointerSig) && !target.IsValueType)
                    _il.Emit(OpCodes.Box, Ref(from));
                return;
            }
            if (Own(target) is { } to)
            {
                if (source != null && source is not (ByRefSig or PointerSig) && !source.IsValueType) _il.Emit(OpCodes.Unbox_Any, Ref(to));
                return;
            }
            if (target == null || IsFloat(target) || IsFloat(source)) return;
            // Native integers/pointers and Int64 occupy the same number of
            // bits on the original 64-bit target, but different IL stack
            // categories. A captured pointer may be parked in an I8 local
            // and later restored; preserve its bits at both typed boundaries.
            // Managed byrefs and object/value-type conversions are excluded.
            if (source is PointerSig or PrimitiveSig { Element: Il2CppTypeEnum.I or Il2CppTypeEnum.U } &&
                target is PrimitiveSig { Element: Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 })
            {
                _il.Emit(IsUnsigned(source) ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
                return;
            }
            if (source is PrimitiveSig { Element: Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 } &&
                target is PointerSig or PrimitiveSig { Element: Il2CppTypeEnum.I or Il2CppTypeEnum.U })
            {
                _il.Emit(target is PointerSig || IsUnsigned(target) ? OpCodes.Conv_U : OpCodes.Conv_I);
                return;
            }
            if (target == null || IsFloat(target) || IsFloat(e.Type)) return;
            int want = Bits(target), have = StackBits(e);
            if (want == 64 && have == 32 && target is PrimitiveSig or { Definition.IsEnum: true })
                _il.Emit(IsUnsigned(e.Type) ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
            else if (want == 32 && have == 64 && e.Type is PrimitiveSig or { Definition.IsEnum: true })
                _il.Emit(OpCodes.Conv_I4);
        }

        private static readonly bool NoNumberReferences = Environment.GetEnvironmentVariable("REWIND_NO_NUMBER_REFERENCES") != null;

        private static bool IsNumber(TypeSig? t) => t is PrimitiveSig
        {
            Element: Il2CppTypeEnum.I1 or Il2CppTypeEnum.U1 or Il2CppTypeEnum.I2 or Il2CppTypeEnum.U2 or Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4 or
                     Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 or Il2CppTypeEnum.I or Il2CppTypeEnum.U or Il2CppTypeEnum.Boolean or Il2CppTypeEnum.Char
        };

        /// <summary>A class, an interface, an array, a string, object: what a variable holds a reference to.</summary>
        private static bool IsReferenceType(TypeSig? t) =>
            t is { IsVoid: false, IsValueType: false } and not (GenericParamSig or ByRefSig or PointerSig or OpaqueSig);

        /// <summary>
        /// Whether a number stands where an object is wanted: a value whose type the recovery did not find (read as
        /// its bits, a "long") handed on as an object, called a method on, read a field of. IL has no such
        /// conversion and C# no such cast.
        /// </summary>
        private bool NumberForReference(HExpr e, TypeSig? wanted) =>
            // (A T of the method's own: in the code all classes share, what a T holds is a reference. A callee's T -
            // "Task.FromResult<int>(5)" - is whatever the call makes it.)
            !NoNumberReferences && IsNumber(Held(e)) && (IsReferenceType(wanted) || Own(wanted) != null);

        /// <summary>
        /// The type of what an expression pushes: for a variable, the type the variable is declared with - a
        /// variable that holds a number stays one where a use of it is written as the object the use wants.
        /// </summary>
        private static TypeSig? Held(HExpr e) => e is HLocal { Variable.Type: { } declared } ? declared : e.Type;

        /// <summary>
        /// Pushes a number as the object it is used as: nothing, for a zero; a placeholder of the wanted type where
        /// the number is one already; else the marker that says a number was used as an object (Markers.Reference).
        /// </summary>
        private void ReferenceOf(HExpr e, TypeSig wanted)
        {
            if (e is HConst { Value: var constant } && constant is 0 or 0L or 0u or 0uL or false or (short)0 or (ushort)0 or (byte)0 or (sbyte)0 or '\0')
            {
                // (A T's nothing is "default": null only where T is a class.)
                if (Own(wanted) != null) Default(wanted);
                else _il.Emit(OpCodes.Ldnull);
                return;
            }
            // A class that cannot be named from here - a generic class as it is declared ("List<T>" with its own
            // T, the class of a method called without its type arguments known): any object. (Its T belongs to
            // another assembly's declaration; an assembly that names it cannot be written.)
            if (!OpenOnlyIn(wanted, _method) || (wanted is not GenericInstSig && wanted.Definition is { GenericParameters.Length: > 0 }))
                wanted = _model.Sigs.Primitive(Il2CppTypeEnum.Object);
            if (e is HOpaque placeholder)
            {
                var opaque = new GenericInstanceMethod(_owner.MarkersFor(_module).Opaque);
                opaque.GenericArguments.Add(Ref(wanted));
                _il.Emit(OpCodes.Ldstr, Describe(placeholder));
                _il.Emit(OpCodes.Call, opaque);
                return;
            }
            Value(e);
            if (Bits(Held(e)) != 64) _il.Emit(IsUnsigned(Held(e)) ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
            var marker = new GenericInstanceMethod(_owner.MarkersFor(_module).Reference);
            marker.GenericArguments.Add(Ref(wanted));
            _il.Emit(OpCodes.Call, marker);
        }

        private void Index(HExpr e)
        {
            // The actual IL stack width can differ from the HIR use-site annotation:
            // a local is loaded with its declared variable type, and a binary expression
            // widens when either operand is 64-bit. Array instructions accept native int.
            long? constant = e is HConst { Value: var value } ? value switch
            {
                long n => n,
                ulong n when n <= int.MaxValue => (long)n,
                _ => null,
            } : null;
            if (!WideIndexConstants && constant is >= int.MinValue and <= int.MaxValue)
            {
                _il.Emit(OpCodes.Ldc_I4, (int)constant.Value);
                return;
            }
            Value(e);
            if (StackBits(e) == 64)
            {
                if (_model.Image.PointerSize != 8)
                    throw new CannotEmit("64-bit array index has no lossless native-width representation");
                _il.Emit(OpCodes.Conv_I);
            }
        }

        private static readonly bool WideIndexConstants = Environment.GetEnvironmentVariable("REWIND_WIDE_INDEX_CONSTANTS") != null;

        /// <summary>
        /// Pushes what a field access or instance call needs as its receiver: the reference for classes, the
        /// address for structs.
        /// </summary>
        private void Owner(HExpr e, TypeSig? owner = null)
        {
            // Struct rvalues need a temporary address too. Address evaluates the
            // receiver once; pointers and byrefs keep their existing value path.
            if (IsValueType(e.Type) && (IsAddressable(e) || e.Type is TypeDefSig or GenericInstSig)) Address(e);
            else if (NumberForReference(e, owner)) ReferenceOf(e, owner!);
            else Value(e);
            // A field of a T is a field of the class T is declared to derive from: reached through the box.
            if (Own(e.Type) is { } open) _il.Emit(OpCodes.Box, Ref(open));
        }

        private MethodReference RectangularMember(ArraySig array, string name)
        {
            if (array.Rank is < 1 or > 32) throw new CannotEmit("invalid rectangular array rank " + array.Rank);
            TypeSig result = name switch
            {
                "Get" => array.ElementType,
                "Address" => _model.Sigs.ByRef(array.ElementType),
                ".ctor" or "Set" => _model.Sigs.Primitive(Il2CppTypeEnum.Void),
                _ => throw new CannotEmit("unknown rectangular array member " + name),
            };
            var member = new MethodReference(name, Ref(result), Ref(array)) { HasThis = true };
            for (int dimension = 0; dimension < array.Rank; dimension++) member.Parameters.Add(new ParameterDefinition(Ref(_model.Sigs.Primitive(Il2CppTypeEnum.I4))));
            if (name == "Set") member.Parameters.Add(new ParameterDefinition(Ref(array.ElementType)));
            return member;
        }

        // HElement.Index denotes the native row-major linear offset. Convert
        // physical coordinates to the CLR array's actual lower bounds. Evaluate
        // the original array and index once, in their original order.
        private void RectangularIndices(HElement element, ArraySig array)
        {
            var arrayLocal = new VariableDefinition(Ref(array));
            var linearLocal = new VariableDefinition(Ref(_model.Sigs.Primitive(Il2CppTypeEnum.I8)));
            _body.Variables.Add(arrayLocal); _body.Variables.Add(linearLocal);
            Value(element.Array); _il.Emit(OpCodes.Stloc, arrayLocal);
            Value(element.Index); _il.Emit(OpCodes.Conv_I8); _il.Emit(OpCodes.Stloc, linearLocal);
            // Reject invalid physical offsets before dividing by dimension
            // lengths, including every access to an empty array. Null still
            // raises at ldlen; an empty dimension must not introduce a new
            // DivideByZeroException in place of the original bounds failure.
            MethodDef boundsConstructor = _model.FindType("System.IndexOutOfRangeException")?.Methods.SingleOrDefault(m =>
                !m.IsStatic && m.Name == ".ctor" && m.Parameters.Length == 0) ??
                throw new CannotEmit("missing System.IndexOutOfRangeException.ctor()");
            Instruction inRange = _il.Create(OpCodes.Nop);
            _il.Emit(OpCodes.Ldloc, linearLocal);
            _il.Emit(OpCodes.Ldloc, arrayLocal); _il.Emit(OpCodes.Ldlen); _il.Emit(OpCodes.Conv_U8);
            _il.Emit(OpCodes.Blt_Un, inRange);
            _il.Emit(OpCodes.Newobj, _e.ImportMethod(_module, boundsConstructor)); _il.Emit(OpCodes.Throw);
            _il.Append(inRange);
            MethodDef Accessor(string name) => _model.FindType("System.Array")?.Methods.SingleOrDefault(m => !m.IsStatic &&
                m.Name == name && m.Parameters is [{ Type: PrimitiveSig { Element: Il2CppTypeEnum.I4 } }] &&
                m.ReturnType is PrimitiveSig { Element: Il2CppTypeEnum.I4 }) ?? throw new CannotEmit("missing System.Array." + name + "(Int32)");
            MethodReference length = _e.ImportMethod(_module, Accessor("GetLength"));
            MethodReference lower = _e.ImportMethod(_module, Accessor("GetLowerBound"));
            var coordinates = new VariableDefinition[array.Rank];
            for (int dimension = array.Rank - 1; dimension >= 0; dimension--)
            {
                var size = new VariableDefinition(Ref(_model.Sigs.Primitive(Il2CppTypeEnum.I8)));
                _body.Variables.Add(size);
                _il.Emit(OpCodes.Ldloc, arrayLocal); _il.Emit(OpCodes.Ldc_I4, dimension); _il.Emit(OpCodes.Call, length);
                _il.Emit(OpCodes.Conv_I8); _il.Emit(OpCodes.Stloc, size);
                coordinates[dimension] = new VariableDefinition(Ref(_model.Sigs.Primitive(Il2CppTypeEnum.I4)));
                _body.Variables.Add(coordinates[dimension]);
                _il.Emit(OpCodes.Ldloc, linearLocal);
                if (dimension != 0) { _il.Emit(OpCodes.Ldloc, size); _il.Emit(OpCodes.Rem_Un); }
                _il.Emit(OpCodes.Conv_I4);
                _il.Emit(OpCodes.Ldloc, arrayLocal); _il.Emit(OpCodes.Ldc_I4, dimension); _il.Emit(OpCodes.Call, lower);
                _il.Emit(OpCodes.Add); _il.Emit(OpCodes.Stloc, coordinates[dimension]);
                if (dimension != 0)
                {
                    _il.Emit(OpCodes.Ldloc, linearLocal); _il.Emit(OpCodes.Ldloc, size); _il.Emit(OpCodes.Div_Un); _il.Emit(OpCodes.Stloc, linearLocal);
                }
            }
            _il.Emit(OpCodes.Ldloc, arrayLocal);
            foreach (var coordinate in coordinates) _il.Emit(OpCodes.Ldloc, coordinate);
        }

        private static bool IsAddressable(HExpr e) => e is HLocal or HArg or HField or HElement or HDeref;

        /// <summary>Pushes the address of a location.</summary>
        private void Address(HExpr location)
        {
            switch (location)
            {
                case HLocal l:
                    _il.Emit(OpCodes.Ldloca, _locals[l.Variable]);
                    return;
                case HArg a when a.Index < 0:
                    if (!_body.Method.HasThis) throw new CannotEmit("receiver-elided original body takes the address of this");
                    _il.Emit(OpCodes.Ldarg_0); // "this" of a struct method is already its address
                    return;
                case HArg a:
                    if (a.Index >= _body.Method.Parameters.Count) throw new CannotEmit("argument index out of range");
                    _il.Emit(OpCodes.Ldarga, _body.Method.Parameters[a.Index]);
                    return;
                case HField f:
                {
                    FieldReference field = _e.ImportField(_module, f.Field, f.DeclaringType);
                    if (f.Object == null)
                    {
                        _il.Emit(OpCodes.Ldsflda, field);
                        return;
                    }
                    Owner(f.Object, f.DeclaringType ?? f.Field.DeclaringType.Sig);
                    _il.Emit(OpCodes.Ldflda, field);
                    return;
                }
                case HElement el:
                    if (el.Array.Type is ArraySig rectangular)
                    {
                        RectangularIndices(el, rectangular);
                        _il.Emit(OpCodes.Call, RectangularMember(rectangular, "Address"));
                        return;
                    }
                    Value(el.Array);
                    Index(el.Index);
                    _il.Emit(OpCodes.Ldelema, Ref(el.Type));
                    return;
                case HDeref d:
                    Value(d.Pointer);
                    return;
                default:
                {
                    // A value without a home: give it one.
                    TypeSig type = location.Type ?? throw new CannotEmit("address of an untyped value");
                    var temp = new VariableDefinition(Ref(type));
                    _body.Variables.Add(temp);
                    Value(location);
                    _il.Emit(OpCodes.Stloc, temp);
                    _il.Emit(OpCodes.Ldloca, temp);
                    return;
                }
            }
        }

        private void Default(TypeSig type)
        {
            if (IsValueType(type) || type is GenericParamSig)
            {
                var temp = new VariableDefinition(Ref(type));
                _body.Variables.Add(temp);
                _il.Emit(OpCodes.Ldloca, temp);
                _il.Emit(OpCodes.Initobj, Ref(type));
                _il.Emit(OpCodes.Ldloc, temp);
                return;
            }
            if (type is PrimitiveSig p)
            {
                switch (p.Element)
                {
                    case Il2CppTypeEnum.R4: _il.Emit(OpCodes.Ldc_R4, 0f); return;
                    case Il2CppTypeEnum.R8: _il.Emit(OpCodes.Ldc_R8, 0d); return;
                    case Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8: _il.Emit(OpCodes.Ldc_I8, 0L); return;
                    case Il2CppTypeEnum.I or Il2CppTypeEnum.U: _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Conv_I); return;
                    case Il2CppTypeEnum.String or Il2CppTypeEnum.Object: _il.Emit(OpCodes.Ldnull); return;
                    default: _il.Emit(OpCodes.Ldc_I4_0); return;
                }
            }
            if (type.Definition is { IsEnum: true }) { if (Bits(type) == 64) _il.Emit(OpCodes.Ldc_I8, 0L); else _il.Emit(OpCodes.Ldc_I4_0); return; }
            if (type is PointerSig or ByRefSig) { _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Conv_U); return; }
            _il.Emit(OpCodes.Ldnull);
        }

        private void Constant(HConst c)
        {
            switch (c.Value)
            {
                case null: _il.Emit(OpCodes.Ldnull); return;
                case string s: _il.Emit(OpCodes.Ldstr, s); return;
                case bool b: _il.Emit(b ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0); return;
                case float f: _il.Emit(OpCodes.Ldc_R4, f); return;
                case double d: _il.Emit(OpCodes.Ldc_R8, d); return;
                case long l:
                    if (c.Type is PrimitiveSig { Element: Il2CppTypeEnum.I or Il2CppTypeEnum.U } or PointerSig or ByRefSig)
                    {
                        _il.Emit(OpCodes.Ldc_I8, l);
                        _il.Emit(OpCodes.Conv_I);
                    }
                    else _il.Emit(OpCodes.Ldc_I8, l);
                    return;
                case int i:
                    // HIR may carry a 32-bit literal with an explicitly widened 64-bit
                    // stack type (e.g. long index + -8). Emit the declared stack width;
                    // otherwise the following add/ldelem sees mixed Int32/Int64 operands.
                    if (Bits(c.Type) == 64)
                    {
                        if (c.Type is PointerSig or ByRefSig || c.Type is PrimitiveSig
                            { Element: Il2CppTypeEnum.I or Il2CppTypeEnum.U })
                        {
                            _il.Emit(OpCodes.Ldc_I4, i);
                            _il.Emit(IsUnsigned(c.Type) ? OpCodes.Conv_U : OpCodes.Conv_I);
                        }
                        else _il.Emit(OpCodes.Ldc_I8, (long)i);
                    }
                    else _il.Emit(OpCodes.Ldc_I4, i);
                    return;
                default: throw new CannotEmit("constant of type " + c.Value.GetType().Name);
            }
        }

        private void Value(HExpr e)
        {
            switch (e)
            {
                case HConst c:
                    Constant(c);
                    return;
                case HLocal l:
                    _il.Emit(OpCodes.Ldloc, _locals[l.Variable]);
                    return;
                case HArg a when a.Index < 0:
                    if (!_body.Method.HasThis) throw new CannotEmit("receiver-elided original body reads this");
                    _il.Emit(OpCodes.Ldarg_0);
                    if (_method.DeclaringType.IsValueType) _il.Emit(OpCodes.Ldobj, Ref(_method.DeclaringType.Sig));
                    return;
                case HArg a:
                    if (a.Index >= _body.Method.Parameters.Count) throw new CannotEmit("argument index out of range");
                    _il.Emit(OpCodes.Ldarg, _body.Method.Parameters[a.Index]);
                    return;
                case HField f:
                {
                    if (_model.Image.Arch == Rewind.Binary.CpuArch.Arm64 &&
                        Environment.GetEnvironmentVariable("REWIND_NO_PUBLIC_COLOR32_OVERLAY") == null &&
                        f.Object is { } color &&
                        PublicOverlayRead.TryColor32(f.Field,color.Type,2*_model.Image.PointerSize,out FieldDef[] channels))
                    {
                        var snapshot=new VariableDefinition(Ref(color.Type));
                        _body.Variables.Add(snapshot);
                        Value(color);
                        PublicOverlayRead.Emit(_il,snapshot,channels.Select(c=>_e.ImportField(_module,c)).ToArray());
                        return;
                    }
                    FieldReference field = _e.ImportField(_module, f.Field, f.DeclaringType);
                    if (f.Object == null)
                    {
                        _il.Emit(OpCodes.Ldsfld, field);
                        return;
                    }
                    Owner(f.Object, f.DeclaringType ?? f.Field.DeclaringType.Sig);
                    _il.Emit(OpCodes.Ldfld, field);
                    return;
                }
                case HElement el:
                    if (el.Array.Type is ArraySig rectangular)
                    {
                        RectangularIndices(el, rectangular);
                        _il.Emit(OpCodes.Call, RectangularMember(rectangular, "Get"));
                        return;
                    }
                    Value(el.Array);
                    Index(el.Index);
                    // Boolean arrays use the CLI byte storage opcodes. The
                    // evaluation stack still carries int32 values for bool.
                    if (el.Type is PrimitiveSig { Element: Il2CppTypeEnum.Boolean } &&
                        el.Array.Type is SzArraySig { ElementType: PrimitiveSig { Element: Il2CppTypeEnum.Boolean } })
                        _il.Emit(OpCodes.Ldelem_U1);
                    else
                        _il.Emit(OpCodes.Ldelem_Any, Ref(el.Type));
                    return;
                case HArrayLength len:
                    Value(len.Array);
                    _il.Emit(OpCodes.Ldlen);
                    _il.Emit(OpCodes.Conv_I4);
                    return;
                case HAddressOf addr:
                    Address(addr.Target);
                    return;
                case HDeref d when d.IsBitCast(out HExpr bits) && bits is not (HLocal or HArg):
                {
                    // Bits read as another type: from a local of their own (in C# the address of a local needs
                    // no pinning, that of a field or an element would).
                    var temp = new VariableDefinition(Ref(bits.Type));
                    _body.Variables.Add(temp);
                    Value(bits);
                    _il.Emit(OpCodes.Stloc, temp);
                    _il.Emit(OpCodes.Ldloca, temp);
                    if (d.Unaligned) _il.Emit(OpCodes.Unaligned, (byte)1);
                    _il.Emit(OpCodes.Ldobj, Ref(d.Type));
                    return;
                }
                case HDeref d:
                    Value(d.Pointer);
                    if (d.Unaligned) _il.Emit(OpCodes.Unaligned, (byte)1);
                    _il.Emit(OpCodes.Ldobj, Ref(d.Type));
                    return;
                case HUnary u:
                    CheckAggregateNumeric(u.Op.ToString(), u.Operand);
                    Value(u.Operand);
                    switch (u.Op)
                    {
                        case HUnaryOp.Neg: _il.Emit(OpCodes.Neg); break;
                        case HUnaryOp.Not: _il.Emit(OpCodes.Not); break;
                        default:
                            _il.Emit(OpCodes.Ldc_I4_0);
                            _il.Emit(OpCodes.Ceq);
                            break;
                    }
                    return;
                case HBinary b:
                    Binary(b);
                    return;
                case HCompare c:
                    Compare(c);
                    return;
                case HConv c:
                    CheckAggregateNumeric(c.Kind.ToString(), c.Operand);
                    Value(c.Operand);
                    _il.Emit(c.Kind switch
                    {
                        HConvKind.I1 => OpCodes.Conv_I1, HConvKind.U1 => OpCodes.Conv_U1, HConvKind.I2 => OpCodes.Conv_I2,
                        HConvKind.U2 => OpCodes.Conv_U2, HConvKind.I4 => OpCodes.Conv_I4, HConvKind.U4 => OpCodes.Conv_U4,
                        HConvKind.I8 => OpCodes.Conv_I8, HConvKind.U8 => OpCodes.Conv_U8, HConvKind.R4 => OpCodes.Conv_R4,
                        HConvKind.R8 => OpCodes.Conv_R8, HConvKind.RUn => OpCodes.Conv_R_Un, HConvKind.I => OpCodes.Conv_I,
                        HConvKind.U => OpCodes.Conv_U, HConvKind.OvfI1 => OpCodes.Conv_Ovf_I1, HConvKind.OvfU1 => OpCodes.Conv_Ovf_U1,
                        HConvKind.OvfI2 => OpCodes.Conv_Ovf_I2, HConvKind.OvfU2 => OpCodes.Conv_Ovf_U2, HConvKind.OvfI4 => OpCodes.Conv_Ovf_I4,
                        HConvKind.OvfU4 => OpCodes.Conv_Ovf_U4, HConvKind.OvfI8 => OpCodes.Conv_Ovf_I8, _ => OpCodes.Conv_Ovf_U8,
                    });
                    return;
                case HIndirectCall call:
                    IndirectCall(call);
                    return;
                case HCall call:
                    if (Environment.GetEnvironmentVariable("REWIND_NO_PACKED_FLOAT_LANE") == null &&
                        PackedFloatLane.Resolve(call, _model.Image.Arch == Rewind.Binary.CpuArch.Arm64 &&
                            _model.Image.Format == Rewind.Binary.ImageFormat.Elf, 2*_model.Image.PointerSize) is { } lane)
                    {
                        Value(lane);
                        _h.Notes.Add("restored explicit packed float lane using exact sequential field layout");
                        return;
                    }
                    Call(call);
                    return;
                case HNewObject n:
                {
                    if (n.NativeArgumentMap is { } constructorMap)
                    {
                        MethodReference mapped = _owner.ConstructorCompanion(n, _module);
                        for (int i = 0; i < n.Arguments.Length; i++)
                        {
                            HExpr argument = n.Arguments[i];
                            TypeSig parameter = n.Constructor.Parameters[constructorMap[i]].Type;
                            if (parameter is ByRefSig && argument is not HAddressOf && argument.Type is not ByRefSig && IsAddressable(argument)) Address(argument);
                            else ValueAs(argument, parameter);
                        }
                        _il.Emit(OpCodes.Newobj, mapped);
                        return;
                    }
                    MethodReference ctor = n.DeclaringType is ArraySig allocatedArray && n.Constructor.Index == -1 &&
                        n.Constructor.Name == ".ctor" && n.Arguments.Length == allocatedArray.Rank
                        ? RectangularMember(allocatedArray, ".ctor")
                        : _e.ImportMethod(_module, n.Constructor, n.DeclaringType);
                    Arguments(n.Constructor, n.DeclaringType, n.Arguments);
                    _il.Emit(OpCodes.Newobj, ctor);
                    return;
                }
                case HNewArray na:
                    Index(na.Length);
                    _il.Emit(OpCodes.Newarr, Ref(na.ElementType));
                    return;
                case HCachedDelegate cached:
                {
                    // The compiler's own sequence, which is what a C# decompiler knows a lambda by.
                    FieldReference cache = _e.ImportField(_module, cached.Cache.Field, cached.Cache.DeclaringType);
                    Instruction have = Instruction.Create(OpCodes.Nop);
                    _il.Emit(OpCodes.Ldsfld, cache);
                    _il.Emit(OpCodes.Dup);
                    _il.Emit(OpCodes.Brtrue, have);
                    _il.Emit(OpCodes.Pop);
                    Value(cached.Creation);
                    _il.Emit(OpCodes.Dup);
                    _il.Emit(OpCodes.Stsfld, cache);
                    _il.Append(have);
                    return;
                }
                case HTypeExpr t:
                    TypeOperation(t);
                    return;
                case HSelect s:
                {
                    Instruction otherwise = Instruction.Create(OpCodes.Nop), end = Instruction.Create(OpCodes.Nop);
                    Value(s.Condition);
                    _il.Emit(OpCodes.Brfalse, otherwise);
                    ValueAs(s.WhenTrue, s.Type);
                    _il.Emit(OpCodes.Br, end);
                    _il.Append(otherwise);
                    ValueAs(s.WhenFalse, s.Type);
                    _il.Append(end);
                    return;
                }
                case HMethodPointer p:
                {
                    MethodReference target = _e.ImportMethod(_module, p.Method, p.DeclaringType);
                    if (p.VirtualOn != null)
                    {
                        Value(p.VirtualOn);
                        _il.Emit(OpCodes.Ldvirtftn, Instantiate(target, p.MethodArguments));
                    }
                    else _il.Emit(OpCodes.Ldftn, Instantiate(target, p.MethodArguments));
                    return;
                }
                case HMemberToken t:
                    if (t.Method != null) _il.Emit(OpCodes.Ldtoken, Instantiate(_e.ImportMethod(_module, t.Method, t.DeclaringType), t.MethodArguments));
                    else _il.Emit(OpCodes.Ldtoken, _e.ImportField(_module, t.Field!, t.DeclaringType));
                    return;
                case HOpaque o:
                {
                    if (o.Text == "unproved_wider_getter_field_read")
                    {
                        TypeSig? result = o.Type;
                        if (result == null || !OpaqueResultArgument(result) || !OpenOnlyIn(result, _method))
                            throw new CannotEmit("unproved_wider_getter_field_read has an unrepresentable marker result type");
                        EmitOpaqueOperands(o);
                        _il.Emit(OpCodes.Ldstr, Describe(o));
                        // A private nested result type is legal in a local, but not as a
                        // MethodSpec argument on __Rewind.Opaque<T> from an outside caller.
                        // Effect is non-generic and always throws after the original operands.
                        _il.Emit(OpCodes.Call, _owner.MarkersFor(_module).Effect);
                        // Unreachable continuation for the expression's evaluation-stack type.
                        // Do not introduce initobj, a constructor, a cast or a private MethodSpec.
                        if (result.IsValueType || result is GenericParamSig)
                        {
                            if (!_body.InitLocals) throw new CannotEmit("unproved_wider_getter_field_read requires initialized locals");
                            var unused = new VariableDefinition(Ref(result));
                            _body.Variables.Add(unused);
                            _il.Emit(OpCodes.Ldloc, unused);
                        }
                        else _il.Emit(OpCodes.Ldnull);
                        return;
                    }
                    EmitOpaqueOperands(o);
                    TypeSig type = o.Type is { IsVoid: false } known ? known : _model.Sigs.Primitive(Il2CppTypeEnum.I4);
                    var marker = new GenericInstanceMethod(_owner.MarkersFor(_module).Opaque);
                    marker.GenericArguments.Add(Ref(type));
                    _il.Emit(OpCodes.Ldstr, Describe(o));
                    _il.Emit(OpCodes.Call, marker);
                    return;
                }
                default:
                    throw new CannotEmit("expression " + e.GetType().Name);
            }
        }

        // An opaque operation still consumes its operands. In particular, a single-use
        // managed producer may remain inline here rather than in a preceding HAssign.
        // Keep HIR order and normal Value control flow: a throwing operand prevents later
        // operands and the marker. Materialized SSA values are HLocals, so reading them
        // does not repeat their producer. Do not deduplicate calls by expression identity
        // or text, or hoist operands out of the current statement/branch/exception region.
        private void EmitOpaqueOperands(HOpaque opaque)
        {
            foreach (HExpr operand in opaque.Operands)
            {
                Value(operand);
                if (!IsVoid(operand)) _il.Emit(OpCodes.Pop);
            }
        }

        private void CheckAggregateNumeric(string operation, HExpr operand)
        {
            TypeSig? declared = operand is HArg a
                ? (a.Index < 0 ? _method.DeclaringType.Sig : ParameterType(a.Index))
                : null;
            if (AggregateNumericOperands.Error(operation, operand, declared) is { } error)
                throw new CannotEmit(error);
        }

        // CLI native int (I) and Int64 (I8) have different evaluation-stack
        // categories even on a64-bit target. A materialized native address
        // must not receive the I8 result of a mixed pointer/Int64 addition.
        // HIR offsets are already byte offsets: never scale them by sizeof(T).
        private bool TryNativeAddressBinary(HBinary binary)
        {
            static bool Native(TypeSig? type) => type is PointerSig or
                PrimitiveSig { Element: Il2CppTypeEnum.I or Il2CppTypeEnum.U };
            static bool Integer(TypeSig? type) => type is PrimitiveSig
            {
                Element: Il2CppTypeEnum.I1 or Il2CppTypeEnum.U1 or Il2CppTypeEnum.I2 or Il2CppTypeEnum.U2 or
                    Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4 or Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 or
                    Il2CppTypeEnum.I or Il2CppTypeEnum.U or Il2CppTypeEnum.Char
            };
            if (binary.Op is not (HBinaryOp.Add or HBinaryOp.Sub) || !Native(binary.Type)) return false;
            TypeSig? left = EmittedType(binary.Left), right = EmittedType(binary.Right);
            bool leftPointer = left is PointerSig, rightPointer = right is PointerSig;
            // Existing native pointer difference already has I-I -> I stack
            // form. It is not a pointer-valued address update and stays intact.
            if (leftPointer && rightPointer && binary.Op == HBinaryOp.Sub &&
                binary.Type is PrimitiveSig { Element: Il2CppTypeEnum.I or Il2CppTypeEnum.U }) return false;
            // Do not change already-native arithmetic on other target widths.
            // A fixed Int64 mixed into a native address needs a separate 32-bit proof.
            if (_model.Image.PointerSize != 8 &&
                left is not PrimitiveSig { Element: Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 } &&
                right is not PrimitiveSig { Element: Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 }) return false;
            if (_model.Image.PointerSize != 8 ||
                (!Native(left) && !Native(right)) ||
                (!leftPointer && !Integer(left)) || (!rightPointer && !Integer(right)) ||
                leftPointer && rightPointer || binary.Op == HBinaryOp.Sub && rightPointer)
                throw new CannotEmit("unproved native-address binary operands or target width");

            void Operand(HExpr expression, TypeSig? type)
            {
                Value(expression);
                // Signed32-bit offsets sign-extend; unsigned32-bit offsets
                // zero-extend. Both64-bit forms preserve their original bits.
                // Native pointer arithmetic wraps as the original unchecked
                // a64-bit address instruction; no checked conversion is added.
                _il.Emit(IsUnsigned(type) ? OpCodes.Conv_U : OpCodes.Conv_I);
            }
            Operand(binary.Left, left);
            Operand(binary.Right, right);
            _il.Emit(binary.Op == HBinaryOp.Add ? OpCodes.Add : OpCodes.Sub);
            return true;
        }

        private void Binary(HBinary b)
        {
            CheckAggregateNumeric(b.Op.ToString(), b.Left);
            CheckAggregateNumeric(b.Op.ToString(), b.Right);
            if (TryNativeAddressBinary(b)) return;
            bool shift = b.Op is HBinaryOp.Shl or HBinaryOp.Shr or HBinaryOp.ShrUn;
            bool wide = StackBits(b.Left) == 64 || (!shift && StackBits(b.Right) == 64);
            Value(b.Left);
            if (wide && StackBits(b.Left) == 32 && !IsFloat(EmittedType(b.Left))) _il.Emit(IsUnsigned(EmittedType(b.Left)) ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
            Value(b.Right);
            if (shift)
            {
                if (StackBits(b.Right) == 64) _il.Emit(OpCodes.Conv_I4);
                // IL leaves shifts by the width or more undefined; C# (and the CPU) use the low bits of the count.
                if (b.Right is not HConst)
                {
                    _il.Emit(OpCodes.Ldc_I4, wide ? 63 : 31);
                    _il.Emit(OpCodes.And);
                }
            }
            else if (wide && StackBits(b.Right) == 32 && !IsFloat(EmittedType(b.Right)))
                _il.Emit(IsUnsigned(EmittedType(b.Right)) ? OpCodes.Conv_U8 : OpCodes.Conv_I8);

            _il.Emit(b.Op switch
            {
                HBinaryOp.Add => OpCodes.Add, HBinaryOp.Sub => OpCodes.Sub, HBinaryOp.Mul => OpCodes.Mul, HBinaryOp.Div => OpCodes.Div,
                HBinaryOp.DivUn => OpCodes.Div_Un, HBinaryOp.Rem => OpCodes.Rem, HBinaryOp.RemUn => OpCodes.Rem_Un, HBinaryOp.And => OpCodes.And,
                HBinaryOp.Or => OpCodes.Or, HBinaryOp.Xor => OpCodes.Xor, HBinaryOp.Shl => OpCodes.Shl, HBinaryOp.Shr => OpCodes.Shr,
                HBinaryOp.ShrUn => OpCodes.Shr_Un, HBinaryOp.AddOvf => OpCodes.Add_Ovf, HBinaryOp.AddOvfUn => OpCodes.Add_Ovf_Un,
                HBinaryOp.SubOvf => OpCodes.Sub_Ovf, HBinaryOp.SubOvfUn => OpCodes.Sub_Ovf_Un, HBinaryOp.MulOvf => OpCodes.Mul_Ovf,
                _ => OpCodes.Mul_Ovf_Un,
            });
            // ARM64 scalar/vector FP32 arithmetic rounds at each instruction.
            // A CLI runtime may retain excess precision on the evaluation
            // stack (in particular Mono before widening an operand to R8).
            // Preserve the native rounding boundary explicitly.
            if (_model.Image.Arch == Rewind.Binary.CpuArch.Arm64 &&
                b.Type is PrimitiveSig { Element: Il2CppTypeEnum.R4 } &&
                b.Op is HBinaryOp.Add or HBinaryOp.Sub or HBinaryOp.Mul or HBinaryOp.Div or HBinaryOp.Rem &&
                Environment.GetEnvironmentVariable("REWIND_NO_EXPLICIT_FP32_ROUNDING") == null)
                _il.Emit(OpCodes.Conv_R4);
        }

        private void Compare(HCompare c)
        {
            // IsInst yields an object reference even when its HIR type (or the literal null's
            // type) is the tested struct. Classify this exact pair before the numeric guard;
            // Operand below already preserves that reference instead of unboxing it.
            bool referenceTypeTest = (c.Op is HCompareOp.Eq or HCompareOp.Ne) &&
                ((c.Left is HTypeExpr { Op: HTypeOp.IsInst } && c.Right is HConst { Value: null }) ||
                 (c.Right is HTypeExpr { Op: HTypeOp.IsInst } && c.Left is HConst { Value: null }));
            if (!referenceTypeTest)
            {
                CheckAggregateNumeric(c.Op.ToString(), c.Left);
                CheckAggregateNumeric(c.Op.ToString(), c.Right);
            }
            bool isFloat = IsFloat(c.Left.Type) || IsFloat(c.Right.Type);
            // ("x as long" is an object or null, not a number of 64 bits: nothing to widen the other side to.)
            bool tested = c.Left is HTypeExpr { Op: HTypeOp.IsInst } || c.Right is HTypeExpr { Op: HTypeOp.IsInst };
            bool wide = !isFloat && !tested && (StackBits(c.Left) == 64 || StackBits(c.Right) == 64);
            void Operand(HExpr value, HExpr other)
            {
                // A type test compared with null asks whether isinst returned an object. Do not unbox
                // that object as T first: when T is a value type, a failed test must be false rather
                // than throw while unboxing null. The reference also needs no box afterwards.
                if (c.Op is HCompareOp.Eq or HCompareOp.Ne && other is HConst { Value: null } &&
                    value is HTypeExpr { Op: HTypeOp.IsInst } test)
                {
                    TypeOperation(test, preserveIsInstObject: true);
                    return;
                }
                Value(value);
                if (wide && StackBits(value) == 32 && value.Type is PrimitiveSig)
                    _il.Emit(IsUnsigned(value.Type) ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
                // A T is compared as its boxed object. A literal null already pushes an object
                // reference, even when recovery annotated it as T; boxing that null is invalid IL.
                if (value is not HConst { Value: null } && Own(value.Type) is { } open)
                    _il.Emit(OpCodes.Box, Ref(open));
            }
            Operand(c.Left, c.Right);
            Operand(c.Right, c.Left);

            void Not()
            {
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ceq);
            }
            bool unsigned = IsUnsigned(EmittedType(c.Left)) && (IsUnsigned(EmittedType(c.Right)) || c.Right is HConst);
            switch (c.Op)
            {
                case HCompareOp.Eq: _il.Emit(OpCodes.Ceq); break;
                case HCompareOp.Ne: _il.Emit(OpCodes.Ceq); Not(); break;
                case HCompareOp.Lt: _il.Emit(unsigned ? OpCodes.Clt_Un : OpCodes.Clt); break;
                case HCompareOp.Gt: _il.Emit(unsigned ? OpCodes.Cgt_Un : OpCodes.Cgt); break;
                case HCompareOp.LtUn: _il.Emit(OpCodes.Clt_Un); break;
                case HCompareOp.GtUn: _il.Emit(OpCodes.Cgt_Un); break;
                // "a <= b" is "not (a > b)"; for floats the inner test must also be true for NaN so that the
                // whole comparison is false for NaN, which is what the unordered form does.
                case HCompareOp.Le: _il.Emit(isFloat || unsigned ? OpCodes.Cgt_Un : OpCodes.Cgt); Not(); break;
                case HCompareOp.Ge: _il.Emit(isFloat || unsigned ? OpCodes.Clt_Un : OpCodes.Clt); Not(); break;
                case HCompareOp.LeUn: _il.Emit(OpCodes.Cgt_Un); Not(); break;
                default: _il.Emit(OpCodes.Clt_Un); Not(); break;
            }
        }

        private MethodReference Instantiate(MethodReference method, TypeSig[] methodArguments)
        {
            if (methodArguments.Length == 0) return method;
            var instance = new GenericInstanceMethod(method);
            foreach (TypeSig a in methodArguments) instance.GenericArguments.Add(Ref(a));
            return instance;
        }

        private void Arguments(MethodDef method, TypeSig? declaringType, HExpr[] arguments, int[]? nativeMap = null)
        {
            if (nativeMap != null && !NativeArgumentMapping.OmitsFirst(nativeMap, arguments.Length, method.Parameters.Length))
                throw new CannotEmit("invalid native companion original-parameter map");
            for (int i = 0; i < arguments.Length; i++)
            {
                HExpr? a = arguments[i];
                if (a == null) throw new CannotEmit("missing call argument");
                int formal = nativeMap == null ? i : nativeMap[i];
                TypeSig parameter = formal < method.Parameters.Length ? method.Parameters[formal].Type : _model.Sigs.Primitive(Il2CppTypeEnum.Object);
                if (declaringType is GenericInstSig g) parameter = _model.Sigs.Substitute(parameter, g.Arguments, []);
                if (parameter is ByRefSig && a is not HAddressOf && a.Type is not ByRefSig && IsAddressable(a)) Address(a);
                else ValueAs(a, parameter);
            }
        }

        private void IndirectCall(HIndirectCall call)
        {
            if (call.Type == null || call.Type.ContainsGenericParameter ||
                call.Operands.Length != call.ParameterTypes.Length + 1 ||
                call.ParameterTypes.Any(t => t.IsVoid || t.ContainsGenericParameter) ||
                call.Operands[^1].Type is not PrimitiveSig { Element: Il2CppTypeEnum.I or Il2CppTypeEnum.U })
                throw new CannotEmit("unmanaged indirect call lost its closed signature or function pointer");
            var signature = new CallSite(Ref(call.Type)) { CallingConvention = MethodCallingConvention.C };
            for (int i = 0; i < call.ParameterTypes.Length; i++)
            {
                TypeSig parameter = call.ParameterTypes[i];
                signature.Parameters.Add(new ParameterDefinition(Ref(parameter)));
                HExpr argument = call.Operands[i];
                if (parameter is ByRefSig && argument is not HAddressOf &&
                    argument.Type is not ByRefSig && IsAddressable(argument)) Address(argument);
                else ValueAs(argument, parameter);
            }
            Value(call.Operands[^1]);
            _il.Emit(OpCodes.Conv_I);
            _il.Emit(OpCodes.Calli, signature);
        }

        private void Call(HCall call)
        {
            MethodDef m = call.Method;
            // This narrow marker carries a native proof, not a general change to instance-call lowering.
            // Reject it if a later transformation changed the closed class/target/context it proved.
            if (call.ReceiverUnused && (!ReferenceEquals(call.ReceiverIndependentTarget, m) || m.IsStatic || m.IsVirtual || m.Name == ".ctor" ||
                m.DeclaringType.IsValueType || m.DeclaringType.IsInterface ||
                m.GenericParameters.Length != 0 || m.DeclaringType.GenericParameters.Length != 0 ||
                m.ReturnType.ContainsGenericParameter || m.Parameters.Any(p => p.Type.ContainsGenericParameter) ||
                call.Virtual || call.Constrained != null || call.DeclaringType != null || call.MethodArguments.Length != 0 ||
                !ReferenceEquals(call.This?.Type, m.DeclaringType.Sig)))
                throw new CannotEmit("unused native receiver proof no longer matches its direct closed target");
            if (call.DirectNativeCopy && (!ReferenceEquals(call.NativeCopyTarget, m) || call.ReceiverUnused ||
                m.Address == 0 || m.IsAbstract || m.IsStatic || m.IsVirtual || m.IsConstructor || m.Name == "Finalize" ||
                (m.Flags & MethodDef.PInvokeImpl) != 0 || (m.ImplFlags & 0x1027) != 0 ||
                m.DeclaringType.IsValueType || m.DeclaringType.IsInterface ||
                m.GenericParameters.Length != 0 || m.DeclaringType.GenericParameters.Length != 0 ||
                m.ReturnType.ContainsGenericParameter || m.Parameters.Any(p => p.Type.ContainsGenericParameter) ||
                call.Virtual || call.Constrained != null || call.DeclaringType != null || call.MethodArguments.Length != 0 ||
                call.Alternatives.Count != 0 || !ReferenceEquals(call.This?.Type, m.DeclaringType.Sig)))
                throw new CannotEmit("native copy proof no longer matches its direct closed target");
            if (call.NativeArgumentMap is { } nativeMap)
            {
                if (!m.IsStatic || !m.ReturnType.IsVoid || m.IsConstructor || m.IsGenericDefinition || m.DeclaringType.IsGenericDefinition ||
                    call.This != null || call.NativeIndirectCdecl || call.ReceiverIndependent || call.ElidedNativeReceiver || call.Virtual ||
                    call.Constrained != null || call.DeclaringType != null || call.MethodArguments.Length != 0 ||
                    call.Alternatives.Count != 0 || call.Type?.Key != m.ReturnType.Key ||
                    !NativeArgumentMapping.OmitsFirst(nativeMap, call.Arguments.Length, m.Parameters.Length) ||
                    !ReferenceEquals(m.DeclaringType.Assembly, _method.DeclaringType.Assembly))
                    throw new CannotEmit("invalid native argument companion call contract");
                MethodReference companion = _owner.ArgumentCompanion(m, _module);
                Arguments(m, null, call.Arguments, nativeMap);
                _il.Emit(OpCodes.Call, companion);
                return;
            }
            if (call.ElidedNativeReceiver)
            {
                if (call.This != null || call.NativeIndirectCdecl || call.ReceiverIndependent || call.Virtual ||
                    call.Constrained != null || call.DeclaringType != null || call.MethodArguments.Length != 0 ||
                    call.Alternatives.Count != 0 || call.Arguments.Length != m.Parameters.Length || call.Type?.Key != m.ReturnType.Key ||
                    !ReferenceEquals(m.DeclaringType.Assembly, _method.DeclaringType.Assembly))
                    throw new CannotEmit("invalid receiver-elided native call contract");
                MethodReference companion = _owner.ReceiverCompanion(m, _module);
                Arguments(m, null, call.Arguments);
                _il.Emit(OpCodes.Call, companion);
                return;
            }
            if (call.NativeIndirectCdecl)
            {
                if (!m.IsStatic || m.IsConstructor || m.IsGenericDefinition || m.DeclaringType.IsGenericDefinition ||
                    call.This == null || call.Virtual || call.Constrained != null || call.ReceiverIndependent ||
                    call.DeclaringType != null || call.MethodArguments.Length != 0 || call.Alternatives.Count != 0 ||
                    call.Arguments.Length != m.Parameters.Length || call.Type?.Key != m.ReturnType.Key)
                    throw new CannotEmit("invalid original unmanaged Cdecl call signature");
                var signature = new CallSite(Ref(m.ReturnType)) { CallingConvention = MethodCallingConvention.C, HasThis = false };
                foreach (var parameter in m.Parameters) signature.Parameters.Add(new ParameterDefinition(Ref(parameter.Type)));
                Arguments(m, null, call.Arguments);
                Value(call.This);
                _il.Emit(OpCodes.Conv_I);
                _il.Emit(OpCodes.Calli, signature);
                return;
            }
            if(call.ReceiverIndependent&&(call.This is not HArg {Index:-1}||m.IsStatic||m.IsVirtual||
                m.IsConstructor||m.IsGenericDefinition||m.DeclaringType.IsValueType||m.DeclaringType.IsGenericDefinition||
                _method.IsStatic||_method.IsConstructor||_method.IsGenericDefinition||
                !Rewind.Analysis.Recover.HirBuilder.IsNonGenericReceiverOwner(_method.DeclaringType,m.DeclaringType)||
                !ReferenceEquals(call.This.Type?.Definition,_method.DeclaringType)||
                call.Virtual||call.Constrained!=null||call.MethodArguments.Length!=0||call.DeclaringType!=null||call.Alternatives.Count!=0))
                throw new CannotEmit("invalid proven receiver-independent direct call");
            if (call.ReceiverIndependent && !_body.Method.HasThis)
            {
                // The containing native body was itself receiver independent.
                // Its old HIR receiver denotes that proven unused parameter,
                // not an object which a static companion can load. Preserve the
                // same proof recursively by calling the callee's exact body.
                if (call.Arguments.Length != m.Parameters.Length || call.Type?.Key != m.ReturnType.Key ||
                    !ReferenceEquals(m.DeclaringType.Assembly, _method.DeclaringType.Assembly))
                    throw new CannotEmit("invalid nested receiver-independent companion contract");
                MethodReference companion = _owner.ReceiverCompanion(m, _module, transitiveOriginalReceiverProof: true);
                Arguments(m, null, call.Arguments);
                _il.Emit(OpCodes.Call, companion);
                return;
            }
            MethodReference target = Instantiate(_e.ImportMethod(_module, m, call.DeclaringType), call.MethodArguments);
            if (call.Constrained != null)
            {
                // An interface method called on a struct where it is: the struct's address, and its type for the
                // runtime to find the implementation by.
                if (call.This == null) throw new CannotEmit("constrained call without a receiver");
                Address(call.This!);
                Arguments(m, call.DeclaringType, call.Arguments);
                _il.Emit(OpCodes.Constrained, Ref(call.Constrained));
                _il.Emit(OpCodes.Callvirt, target);
                return;
            }
            // A method called on a T: on the T where it is, with its type for the runtime to find the method by
            // (right for a class and for a struct alike).
            if (!m.IsStatic && m.Name != ".ctor" && call.This is { } actualReceiver &&
                Own(actualReceiver.Type) is { } receiver)
            {
                Address(actualReceiver);
                Arguments(m, call.DeclaringType, call.Arguments);
                _il.Emit(OpCodes.Constrained, Ref(receiver));
                _il.Emit(OpCodes.Callvirt, target);
                return;
            }
            bool structReceiver = m.DeclaringType.IsValueType;
            if (!m.IsStatic)
            {
                if (call.This == null) throw new CannotEmit("instance call without a receiver");
                if (structReceiver) Address(call.This);
                else if (NumberForReference(call.This, call.DeclaringType ?? m.DeclaringType.Sig)) ReferenceOf(call.This, call.DeclaringType ?? m.DeclaringType.Sig);
                else Value(call.This);
            }
            Arguments(m, call.DeclaringType, call.Arguments);

            // Calls on objects check the receiver for null, as "callvirt" does; a direct "call" is for struct
            // methods, constructors, and "base.Method()".
            bool receiverIndependent = ReferenceEquals(call.ReceiverIndependentTarget, m) &&
                !m.IsStatic && !m.IsVirtual && !call.Virtual && call.Constrained == null;
            bool direct = call.ReceiverIndependent || (ReferenceEquals(call.NativeCopyTarget, m) && !call.Virtual && call.Constrained == null) || receiverIndependent || m.IsStatic || structReceiver || m.Name == ".ctor" || (m.IsVirtual && !call.Virtual);
            _il.Emit(direct ? OpCodes.Call : OpCodes.Callvirt, target);
        }

        /// <summary>Pushes what a type test or an unboxing works on: an object - a number used as one is said to be one.</summary>
        private void ObjectOperand(HExpr operand)
        {
            TypeSig anyObject = _model.Sigs.Primitive(Il2CppTypeEnum.Object);
            if (NumberForReference(operand, anyObject)) ReferenceOf(operand, anyObject);
            else Value(operand);
        }

        private void TypeOperation(HTypeExpr t, bool preserveIsInstObject = false)
        {
            TypeReference type = Ref(t.Target);
            switch (t.Op)
            {
                case HTypeOp.Box:
                    Value(t.Operand!);
                    _il.Emit(OpCodes.Box, type);
                    return;
                case HTypeOp.UnboxAny:
                    ObjectOperand(t.Operand!);
                    _il.Emit(OpCodes.Unbox_Any, type);
                    return;
                case HTypeOp.IsInst:
                    ObjectOperand(t.Operand!);
                    if (Own(t.Operand!.Type) is { } tested) _il.Emit(OpCodes.Box, Ref(tested));
                    _il.Emit(OpCodes.Isinst, type);
                    // "x as T": the object, or null, as a T.
                    if (!preserveIsInstObject && Own(t.Target) != null) _il.Emit(OpCodes.Unbox_Any, type);
                    return;
                case HTypeOp.CastClass:
                    // (A number cast to a class: the number used as an object of that class - see ReferenceOf.)
                    if (NumberForReference(t.Operand!, t.Target))
                    {
                        ReferenceOf(t.Operand!, t.Target);
                        return;
                    }
                    Value(t.Operand!);
                    if (Own(t.Operand!.Type) is { } cast) _il.Emit(OpCodes.Box, Ref(cast));
                    // "(T)x" is a cast where T is a class and an unboxing where it is not: one instruction says both.
                    _il.Emit(Own(t.Target) != null ? OpCodes.Unbox_Any : OpCodes.Castclass, type);
                    return;
                case HTypeOp.Default:
                    Default(t.Target);
                    return;
                case HTypeOp.SizeOf:
                    _il.Emit(OpCodes.Sizeof, type);
                    return;
                case HTypeOp.StackAlloc:
                    // "stackalloc T[n]": the byte count, unsigned native, then localloc (zeroed: the body says localsinit).
                    Value(t.Operand!);
                    _il.Emit(OpCodes.Conv_U);
                    if (Bits(t.Target) is int bits and > 8)
                    {
                        _il.Emit(OpCodes.Sizeof, type);
                        _il.Emit(OpCodes.Mul_Ovf_Un);
                    }
                    _il.Emit(OpCodes.Localloc);
                    return;
                case HTypeOp.Allocate:
                    if (_owner.RawAllocator == null || _owner.TypeFromHandle == null)
                        throw new CannotEmit("the class library has no way to allocate an object without a constructor");
                    _il.Emit(OpCodes.Ldtoken, type);
                    _il.Emit(OpCodes.Call, _e.ImportMethod(_module, _owner.TypeFromHandle));
                    _il.Emit(OpCodes.Call, _e.ImportMethod(_module, _owner.RawAllocator));
                    _il.Emit(OpCodes.Castclass, type);
                    return;
                default:
                    _il.Emit(OpCodes.Ldtoken, type);
                    return;
            }
        }




}
}
