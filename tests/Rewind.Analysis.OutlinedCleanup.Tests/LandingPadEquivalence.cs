using System.Reflection;
using Rewind.Analysis.Arm64;
using Rewind.Analysis.Ir;
using Rewind.Analysis.X64;
using Rewind.Binary;

internal static partial class Program
{
    private sealed class PadContext(ElfImage image) : ILiftContext
    {
        public readonly Dictionary<ulong, CallShape?> Shapes = [];
        public NativeImage Image => image;
        public ulong Limit = Fixture.Caller + 0x400;
        public bool IsFunctionStart(ulong address) => address == Fixture.Caller || address == Limit;
        public ulong NextFunctionStart(ulong address) => address < Limit ? Limit : 0;
        public bool IsNoReturn(ulong target) => target is PadFixture.Throw or NativeBoundaryFixture.Resume or NativeBoundaryFixture.Terminate;
        public CallShape? ShapeOf(ulong target) => Shapes.GetValueOrDefault(target);
    }

    // Native layout reproduces the duplicated typed-catch prefixes: the same helper calls have different
    // BL encodings, TBZ/TBNZ exchange their ordered edges, and each copy has its own cleanup-only LSDA pad.
    private sealed class PadFixture
    {
        public const ulong TypeCall = 0x2600, TestCall = 0x2610, ProtectedA = 0x2620, ProtectedB = 0x2630, Throw = 0x2640;
        public const int First = 0x80, Second = 0x120, Common = 0x220;
        public const long BaseSp = 0x10000000, Wrapper = 0xB000, Exception = 0xC000, Klass = 0xD000, RaisedWrapper = 0xB100, RaisedException = 0xC100;
        public const long Buffer = BaseSp - 128 - 0x300000;
        public readonly Fixture Data = new();
        public readonly PadContext Context;
        public readonly int Selector;
        public readonly bool Invert;

        public PadFixture(int selector = 1, bool invert = false)
        {
            Selector = selector; Invert = invert;
            Context = new PadContext(Data.Image);
            Backing(Data.Image, "FunctionTable", new List<FunctionRange> { new(Fixture.Caller, Context.Limit, 2) });
            for (int at = 0; at < 0x400; at += 4) W(at, 0xD503201F);
            Data.Image.ImportStubs.Add(NativeBoundaryFixture.Begin, "__cxa_begin_catch");
            Data.Image.ImportStubs.Add(NativeBoundaryFixture.End, "__cxa_end_catch");
            Data.Image.ImportStubs.Add(NativeBoundaryFixture.Allocate, "__cxa_allocate_exception");
            Context.Shapes[TypeCall] = Shape(CallReturn.Integer, 0);
            Context.Shapes[TestCall] = Shape(CallReturn.Integer, 0, 1);
            Context.Shapes[Throw] = Shape(CallReturn.Void, 0, 1, 2);
            Context.Shapes[NativeBoundaryFixture.Resume] = Shape(CallReturn.Void, 0);
            Context.Shapes[NativeBoundaryFixture.Terminate] = Shape(CallReturn.Void);
            Context.Shapes[ProtectedA] = Context.Shapes[ProtectedB] = Shape(CallReturn.Void);
            W(0, 0xD10203FF); // sub sp, sp, #128
            BL(8, ProtectedA); BL(12, ProtectedB);
            W(0x10, 0xAA1F03E0); // mov x0, xzr
            W(0x14, 0x910203FF); // add sp, sp, #128
            W(0x18, 0xD65F03C0);
            Prefix(First); Prefix(Second);
            W(First + 0x30, TestBranch(First + 0x30, Common, !invert));
            Rethrow(First + 0x34);
            W(Second + 0x30, TestBranch(Second + 0x30, 0x160, invert));
            W(Second + 0x34, B(Second + 0x34, Common));
            Rethrow(0x160);
            W(Common, 0xF90013F3); // str x19, [sp, #32] -- observable common-join state
            BL(Common + 4, NativeBoundaryFixture.End);
            W(Common + 8, B(Common + 8, 0x10));
            W(0x240, 0xAA0003F3); BL(0x244, NativeBoundaryFixture.End); W(0x248, B(0x248, 0x280));
            W(0x260, 0xAA0003F3); BL(0x264, NativeBoundaryFixture.End); W(0x268, B(0x268, 0x280));
            W(0x280, 0xAA1303E0); BL(0x284, NativeBoundaryFixture.Resume);
            BL(0x290, NativeBoundaryFixture.Terminate);
            Data.CallerTable.Lsda = 0x9000;
            Data.CallerTable.CallSites.Clear();
            Site(0, 8); Site(8, 12, First, 1, selector); Site(12, 16, Second, 1, selector);
            Site(0x10, 0x98); Site(0x98, 0xB0, 0x240); Site(0xB0, 0xC4); Site(0xC4, 0xD4, 0x240);
            Site(0xD4, 0x138); Site(0x138, 0x150, 0x260); Site(0x150, 0x170); Site(0x170, 0x180, 0x260);
            Site(0x180, 0x244); Site(0x244, 0x248, 0x290, 3, 2, true); Site(0x248, 0x264);
            Site(0x264, 0x268, 0x290, 3, 2, true); Site(0x268, 0x400);
        }
        private void Prefix(int at)
        {
            W(at, 0xAA0003F3); W(at + 4, 0x7100003FU | ((uint)Selector << 10));
            W(at + 8, CondBranch(at + 8, 0x280, 1));
            W(at + 12, 0xAA1303E0); BL(at + 16, NativeBoundaryFixture.Begin); W(at + 20, 0xAA0003F3);
            W(at + 24, Adrp(0, at + 24, 0x8000)); W(at + 28, 0xF9410000); // ldr x0, [x0, #512]
            BL(at + 32, TypeCall); W(at + 36, 0xF9400268); W(at + 40, 0xF9400101); BL(at + 44, TestCall);
        }
        private void Rethrow(int at)
        {
            W(at, 0x52800100); BL(at + 4, NativeBoundaryFixture.Allocate); W(at + 8, 0xF9400268); W(at + 12, 0xF9000008);
            W(at + 16, Adrp(1, at + 16, 0x8000)); W(at + 20, 0x91100021); W(at + 24, 0xAA1F03E2); BL(at + 28, Throw);
        }
        public void Site(int start, int end, int pad = 0, int action = 0, long filter = 0, bool catchAll = false) =>
            Data.CallerTable.CallSites.Add(new(Fixture.Caller + (ulong)start, Fixture.Caller + (ulong)end,
                pad == 0 ? 0 : Fixture.Caller + (ulong)pad, action, filter, catchAll));
        public void W(int at, uint word) => Data.Word(Fixture.Caller + (ulong)at, word);
        public void BL(int at, ulong target) => W(at, Fixture.Bl(Fixture.Caller + (ulong)at, target));
        public static uint B(int from, int to) => NativeBoundaryFixture.B(from, to);
        public static uint CondBranch(int from, int to, uint condition) =>
            0x54000000U | (((uint)((to - from) >> 2) & 0x7FFFFU) << 5) | condition;
        public static uint TestBranch(int from, int to, bool nonzero) =>
            (nonzero ? 0x37000000U : 0x36000000U) | (((uint)((to - from) >> 2) & 0x3FFFU) << 5);
        public static uint Adrp(byte rd, int at, ulong target)
        {
            long pages = ((long)(target & ~0xFFFUL) - (long)((Fixture.Caller + (ulong)at) & ~0xFFFUL)) >> 12;
            return 0x90000000U | (((uint)pages & 3) << 29) | ((((uint)pages >> 2) & 0x7FFFF) << 5) | rd;
        }
        public static CallShape Shape(CallReturn returns, params int[] registers) => new()
        {
            Count = registers.Length, Returns = returns, Slots = registers.Select(r => new ArgSlot(ArgSlotKind.IntReg, r)).ToList()
        };
        public Function Lift() => new A64Lifter(Context).Lift(Fixture.Caller);
    }

    private sealed class PadExecution
    {
        public string Outcome = "";
        public readonly List<string> Effects = [], Runtime = [];
        public readonly Dictionary<long, long> Memory = new()
        {
            [0x8200] = 0xA000, [PadFixture.Wrapper] = PadFixture.Exception, [PadFixture.Exception] = PadFixture.Klass,
            [PadFixture.RaisedWrapper] = PadFixture.RaisedException
        };
        public static string Address(long value) => value switch
        {
            PadFixture.Buffer => "copy", PadFixture.BaseSp - 96 => "join-slot", _ => "0x" + value.ToString("X")
        };
        public long Read(long address, int size)
        {
            long value = Memory.GetValueOrDefault(address);
            Effects.Add($"load{size}:{Address(address)}={Address(value)}");
            return value;
        }
        public void Write(long address, long value, int size)
        {
            Memory[address] = value;
            Effects.Add($"store{size}:{Address(address)}={Address(value)}");
        }
        public long Call(ulong target, long[] args, bool match)
        {
            string name = target switch { PadFixture.TypeCall => "type", PadFixture.TestCall => "test", PadFixture.Throw => "throw", _ => throw new InvalidOperationException("Unexpected observable call") };
            Effects.Add("call:" + name + "(" + string.Join(",", args.Select(Address)) + ")");
            return target == PadFixture.TypeCall ? 0xA100 : target == PadFixture.TestCall ? (match ? 1 : 0) : 0;
        }
    }

    // Independent bounded native executor. It executes actual decoded branch targets and LSDA cleanup edges;
    // it does not call any of the production equivalence or read/write classifiers.
    private static PadExecution ExecuteNativePad(PadFixture f, int start, bool match, ulong throwAt, int salt)
    {
        var result = new PadExecution();
        var r = Enumerable.Range(0, 33).Select(i => 0x400000L + i * 8).ToArray();
        for (int i = 2; i <= 18; i++) r[i] += salt;
        r[0] = PadFixture.Wrapper; r[1] = f.Selector; r[32] = PadFixture.BaseSp - 128;
        bool zero = false;
        long Read(byte reg) => reg == A64Instruction.Zr ? 0 : r[reg];
        void Write(byte reg, long value, bool wide = true) { if (reg != A64Instruction.Zr) r[reg] = wide ? value : (uint)value; }
        void Clobber()
        {
            for (int i = 0; i <= 18; i++) r[i] = 0x700000 + salt + i * 16;
            r[30] = 0x800000 + salt; zero = false;
        }
        ulong at = Fixture.Caller + (ulong)start;
        for (int budget = 0; budget < 160; budget++)
        {
            A64Instruction i = A64Decoder.Decode(f.Data.Image.U32(at), at);
            ulong next = i.NextAddress;
            switch (i.Op)
            {
                case A64Op.Nop: break;
                case A64Op.B: next = i.Target; break;
                case A64Op.BCond:
                    if (i.Cond is not (0 or 1)) throw new InvalidOperationException("Native oracle condition");
                    if (i.Cond == 0 ? zero : !zero) next = i.Target;
                    break;
                case A64Op.Tbz or A64Op.Tbnz:
                    bool set = ((Read(i.Rd) >> (int)i.Imm) & 1) != 0;
                    if (set == (i.Op == A64Op.Tbnz)) next = i.Target;
                    break;
                case A64Op.Orr:
                    if (i.Rn != A64Instruction.Zr || i.Amount != 0) throw new InvalidOperationException("Native oracle MOV");
                    Write(i.Rd, Read(i.Rm), i.Is64); break;
                case A64Op.MovZ: Write(i.Rd, i.Imm, i.Is64); break;
                case A64Op.Adrp or A64Op.Adr: Write(i.Rd, (long)i.Target); break;
                case A64Op.AddImm or A64Op.SubImm:
                    long arithmetic = i.Op == A64Op.AddImm ? Read(i.Rn) + i.Imm : Read(i.Rn) - i.Imm;
                    if (i.SetFlags) zero = i.Is64 ? arithmetic == 0 : (uint)arithmetic == 0;
                    Write(i.Rd, arithmetic, i.Is64); break;
                case A64Op.Ldr:
                    if (i.Mode != A64Mode.Offset || i.Vector || i.Size != 8) throw new InvalidOperationException("Native oracle load");
                    Write(i.Rd, result.Read(Read(i.Rn) + i.Imm, i.Size)); break;
                case A64Op.Str:
                    if (i.Mode != A64Mode.Offset || i.Vector || i.Size != 8) throw new InvalidOperationException("Native oracle store");
                    result.Write(Read(i.Rn) + i.Imm, Read(i.Rd), i.Size); break;
                case A64Op.Bl:
                {
                    ulong target = i.Target;
                    long[] args = target == NativeBoundaryFixture.End ? [] : target == NativeBoundaryFixture.Begin || target == NativeBoundaryFixture.Allocate ||
                        target == NativeBoundaryFixture.Resume ? [r[0]] :
                        f.Context.Shapes[target]!.Slots!.Select(s => r[s.Index]).ToArray();
                    if (target == NativeBoundaryFixture.Begin)
                    {
                        result.Runtime.Add("begin"); Clobber(); r[0] = PadFixture.Wrapper; break;
                    }
                    if (target == NativeBoundaryFixture.End) { result.Runtime.Add("end"); Clobber(); break; }
                    if (target == NativeBoundaryFixture.Allocate)
                    {
                        if (args[0] != 8) throw new InvalidOperationException("Native wrapper allocation size");
                        result.Runtime.Add("allocate"); Clobber(); r[0] = PadFixture.Buffer; break;
                    }
                    if (target == NativeBoundaryFixture.Resume)
                    {
                        result.Runtime.Add("resume"); result.Outcome = "throw:" + PadExecution.Address(result.Memory[args[0]]); return result;
                    }
                    long returned = result.Call(target, args, match);
                    bool raised = target == PadFixture.Throw || target == throwAt;
                    if (raised)
                    {
                        CallSite site = f.Data.CallerTable.CallSites.Single(s => s.Start <= at && s.End >= i.NextAddress);
                        if (site.LandingPad == 0) throw new InvalidOperationException("Native oracle missing cleanup");
                        long exception = target == PadFixture.Throw ? args[0] : PadFixture.RaisedWrapper;
                        Clobber(); r[0] = exception; r[1] = salt; next = site.LandingPad;
                    }
                    else { Clobber(); r[0] = returned; }
                    break;
                }
                case A64Op.Ret:
                    if (r[32] != PadFixture.BaseSp) throw new InvalidOperationException("Native oracle unbalanced SP");
                    result.Outcome = "return:" + r[0]; return result;
                default: throw new InvalidOperationException("Native oracle does not implement " + i.Op);
            }
            at = next;
        }
        throw new InvalidOperationException("Native oracle budget");
    }

    // Execute the real A64Lifter result from its prologue through its synthetic catch gate. Runtime catch
    // bookkeeping is represented by the lifter's existing idioms; program calls and memory effects remain.
    private static PadExecution ExecuteLiftedPad(Function function, bool match, ulong throwAt)
    {
        var result = new PadExecution();
        var values = new Dictionary<Node, long>();
        var incoming = new Dictionary<Block, Block?>();
        long Value(Node n)
        {
            if (values.TryGetValue(n, out long cached)) return cached;
            long value = n.Op switch
            {
                Op.Const => n.Imm,
                Op.Phi => Value(n.In[n.Block!.Preds.IndexOf(incoming[n.Block]!)]),
                Op.Param => n.Imm == function.Regs.StackPointer ? PadFixture.BaseSp : 0x400000 + n.Imm * 8,
                Op.Add => Value(n.In[0]) + Value(n.In[1]),
                Op.Sub => Value(n.In[0]) - Value(n.In[1]),
                Op.And => Value(n.In[0]) & Value(n.In[1]),
                Op.Or => Value(n.In[0]) | Value(n.In[1]),
                Op.Xor => Value(n.In[0]) ^ Value(n.In[1]),
                Op.Trunc or Op.ZExt => n.Type == VT.I32 || n.In[0].Type == VT.I32 ? (uint)Value(n.In[0]) : Value(n.In[0]),
                Op.CmpEq => Value(n.In[0]) == Value(n.In[1]) ? 1 : 0,
                Op.CmpNe => Value(n.In[0]) != Value(n.In[1]) ? 1 : 0,
                Op.Idiom when n.Imm == (long)IdiomKind.TryEntry => 1,
                Op.Idiom when n.Imm == (long)IdiomKind.CaughtWrapper => PadFixture.Wrapper,
                Op.Proj when n.Imm == CallResult.IntReturn => Value(n.In[0]),
                _ => throw new InvalidOperationException("Lifted oracle observed " + n.Op + " at " + n.Addr.ToString("X"))
            };
            values[n] = value; return value;
        }
        Block block = function.Entry;
        Block? previous = null;
        for (int budget = 0; budget < 100; budget++)
        {
            incoming[block] = previous;
            Block? next = null;
            foreach (Node n in block.Nodes.Where(n => !n.Dead))
            {
                switch (n.Op)
                {
                    case Op.Load: values[n] = result.Read(Value(n.In[0]), n.Type.Bytes()); break;
                    case Op.Store: result.Write(Value(n.In[0]), Value(n.In[1]), n.In[1].Type.Bytes()); break;
                    case Op.Call:
                    {
                        var call = (CallInfo)n.Aux!;
                        long[] args = n.In.Select(Value).ToArray();
                        values[n] = result.Call(call.Target, args, match);
                        if (call.Target == PadFixture.Throw || call.Target == throwAt)
                        {
                            result.Outcome = "throw:" + PadExecution.Address(call.Target == PadFixture.Throw ? result.Memory[args[0]] : PadFixture.RaisedException);
                            return result;
                        }
                        break;
                    }
                    case Op.Branch: next = block.Succs[Value(n.In[0]) != 0 ? 0 : 1]; break;
                    case Op.Jump: next = block.Succs.Single(); break;
                    case Op.Return: result.Outcome = "return:" + Value(n.In[0]); return result;
                    case Op.Unreachable: throw new InvalidOperationException("Lifted no-return call continued");
                }
            }
            previous = block;
            block = next ?? throw new InvalidOperationException("Lifted oracle missing continuation");
        }
        throw new InvalidOperationException("Lifted oracle budget");
    }

    private static void LandingPadEquivalenceDelta()
    {
        foreach (bool invert in new[] { false, true })
        {
            var f = new PadFixture(invert ? 7 : 1, invert);
            Function function = f.Lift();
            Check(function.Problems.Count == 0 && function.TryRegions.Count == 1, "Actual A64 lifter reconstructs one region for duplicate whole-pad CFGs: " + string.Join("; ", function.Problems));
            Check(function.TryRegions[0].Funclet == Fixture.Caller + PadFixture.First, "Canonical primary selection remains deterministic");
            Node[] calls = function.Blocks.SelectMany(b => b.Nodes).Where(n => !n.Dead && n.Op == Op.Call).ToArray();
            Check(calls.Count(n => ((CallInfo)n.Aux!).Target == PadFixture.TypeCall) == 1 &&
                  calls.Count(n => ((CallInfo)n.Aux!).Target == PadFixture.TestCall) == 1 &&
                  calls.Count(n => ((CallInfo)n.Aux!).Target == PadFixture.Throw) == 1, "Merged handler keeps one copy of each real program call");
            Check(calls.Where(n => ((CallInfo)n.Aux!).Target is PadFixture.TypeCall or PadFixture.TestCall or PadFixture.Throw)
                  .All(n => n.Block!.Scope == 1), "Helper and rethrow calls retain the actual catch scope");
            Check(calls.Where(n => ((CallInfo)n.Aux!).Target is PadFixture.ProtectedA or PadFixture.ProtectedB)
                  .Count(n => n.Block!.Scope == 0) == 2, "Both original protected calls retain the same try region");
            Check(function.Blocks.SelectMany(b => b.Nodes).Any(n => n.Op == Op.Idiom && n.Imm == (long)IdiomKind.CaughtWrapper) &&
                  function.Blocks.SelectMany(b => b.Nodes).Any(n => n.Op == Op.Store && n.Addr == Fixture.Caller + PadFixture.Common),
                  "Caught wrapper and observable common-join write survive the real lifter");
            foreach ((bool match, ulong raisedAt) in new[] { (false, 0UL), (true, 0UL), (true, PadFixture.TypeCall), (true, PadFixture.TestCall) })
            {
                PadExecution first = ExecuteNativePad(f, PadFixture.First, match, raisedAt, 0x100);
                PadExecution second = ExecuteNativePad(f, PadFixture.Second, match, raisedAt, 0x900);
                PadExecution merged = ExecuteLiftedPad(function, match, raisedAt);
                Check(first.Outcome == second.Outcome && first.Outcome == merged.Outcome, "Original pads and lifted merged handler agree on return or exception identity");
                Check(first.Effects.SequenceEqual(second.Effects), "Both original paths have the same ordered program calls, loads and stores despite different scratch inputs");
                Check(first.Effects.SequenceEqual(merged.Effects), "The actual merged IR preserves observable effects and common-join state");
                Check(first.Runtime.SequenceEqual(second.Runtime) && first.Runtime.Count(x => x == "end") == 1,
                    "Both original normal/rethrow/helper-throw paths close the same catch exactly once");
            }
        }
    }

    private static void LandingPadRejectionsDelta()
    {
        PropertyInfo padOverride = typeof(A64Lifter).GetProperty("NoPadStatesOverride", BindingFlags.NonPublic | BindingFlags.Static)!;
        void Reject(string name, Action<PadFixture> alter, string? diagnostic = null)
        {
            var f = new PadFixture(); alter(f);
            bool prev = (bool)padOverride.GetValue(null)!;
            Function function;
            try
            {
                if (diagnostic != null) padOverride.SetValue(null, true);
                function = f.Lift();
            }
            finally { padOverride.SetValue(null, prev); }
            Check(function.Problems.Any(p => p.Contains(diagnostic ?? "exception handling not reconstructed")),
                name + " must preserve the existing EH rejection: " + string.Join("; ", function.Problems));
            Check(function.TryRegions.Count == 0, name + " must not publish a partially proved merged handler");
        }
        void KeepSeparate(string name, Action<PadFixture> alter)
        {
            var f = new PadFixture(); alter(f);
            Function function = f.Lift();
            Check(function.Problems.Count == 0 && function.TryRegions.Count == 1,
                name + " must preserve distinct landing pads via pad-state dispatch: " + string.Join("; ", function.Problems));
        }
        const string oldFailure = "the landing pads of one try region set up registers differently";
        KeepSeparate("different source dependency (kept pads)", f => f.W(0x134, 0xAA0103F3));
        Reject("different source dependency", f => f.W(0x134, 0xAA0103F3), oldFailure); // mov x19,x1
        Reject("different store value", f => f.W(0x16C, 0xF9000009), oldFailure); // str x9,[x0]
        Reject("different PC-relative page", f => f.W(0x138, PadFixture.Adrp(0, 0x138, 0x9000)), oldFailure);
        Reject("different literal target", f => { f.W(0x98, 0x58000040); f.W(0x138, 0x58000040); }, oldFailure);
        Reject("different called target", f => f.BL(0x14C, PadFixture.TestCall + 4), oldFailure);
        Reject("unknown call ABI", f => f.Context.Shapes[PadFixture.TypeCall] = null, oldFailure);
        Reject("missing argument slot", f => f.Context.Shapes[PadFixture.TypeCall] = new CallShape { Count = 1, Returns = CallReturn.Integer, Slots = [] }, oldFailure);
        Reject("duplicate argument slots", f => f.Context.Shapes[PadFixture.TypeCall] = PadFixture.Shape(CallReturn.Integer, 0, 0), oldFailure);
        Reject("unknown return convention", f => f.Context.Shapes[PadFixture.TypeCall]!.Returns = CallReturn.Unknown, oldFailure);
        Reject("unavailable FP argument lane", f => f.Context.Shapes[PadFixture.TypeCall] = new CallShape
            { Count = 1, Returns = CallReturn.Integer, Slots = [new(ArgSlotKind.FloatReg, 0)] }, oldFailure);
        Reject("invalid argument kind", f => f.Context.Shapes[PadFixture.TypeCall] = new CallShape
            { Count = 1, Returns = CallReturn.Integer, Slots = [new(ArgSlotKind.Target, 0)] }, oldFailure);
        Reject("initial scratch register dependency", f => { f.W(0x80, 0xAA0903F3); f.W(0x120, 0xAA0903F3); }, oldFailure);
        Reject("post-call scratch register dependency", f => { f.W(0xA4, 0xAA0903E8); f.W(0x144, 0xAA0903E8); }, oldFailure);
        Reject("call-clobbered condition flags", f =>
            { f.W(0xB0, PadFixture.CondBranch(0xB0, PadFixture.Common, 0)); f.W(0x150, PadFixture.CondBranch(0x150, 0x160, 1)); }, oldFailure);
        Reject("common join reads clobbered scratch", f => f.W(PadFixture.Common, 0xF90013E9), oldFailure);
        Reject("different SP effect", f => f.W(0x138, 0x910043FF), oldFailure);
        Reject("unsupported SIMD instruction", f => f.W(0x138, 0x4EA01C00), oldFailure);
        Reject("unmodeled system side effect", f => f.W(0x138, 0xD5033BBF), oldFailure);
        // Keep the successful branch's common join, so the pads still form one region. A loop that
        // removes their only shared successor would instead form two unrelated handlers and test no merge.
        Reject("private CFG cycle", f => f.W(0x17C, PadFixture.B(0x17C, 0x160)), oldFailure);
        Reject("ordinary incoming handler edge", f => f.W(0x14, PadFixture.B(0x14, 0x120)));
        Reject("different entry selector", f =>
        {
            CallSite site = f.Data.CallerTable.CallSites[2];
            f.Data.CallerTable.CallSites[2] = new(site.Start, site.End, site.LandingPad, site.Action, 7);
            f.W(0x124, 0x71001C3F);
        });
        Reject("cleanup versus no cleanup", f =>
        {
            int i = f.Data.CallerTable.CallSites.FindIndex(s => s.Start == Fixture.Caller + 0x138);
            CallSite site = f.Data.CallerTable.CallSites[i]; f.Data.CallerTable.CallSites[i] = new(site.Start, site.End, 0, 0);
        }, oldFailure);
        Reject("different cleanup source", f => f.W(0x260, 0xAA0103F3), oldFailure);
        Reject("extra cleanup store", f => { f.W(0x268, 0xF9000BE0); f.W(0x26C, PadFixture.B(0x26C, 0x280)); }, oldFailure);
        Reject("ordinary call inside cleanup", f => f.BL(0x264, PadFixture.ProtectedA), oldFailure);
        Reject("cleanup cycle", f => f.W(0x268, PadFixture.B(0x268, 0x268)), oldFailure);
        Reject("different cleanup catch-all destination", f =>
        {
            int i = f.Data.CallerTable.CallSites.FindIndex(s => s.Start == Fixture.Caller + 0x264);
            CallSite site = f.Data.CallerTable.CallSites[i];
            f.Data.CallerTable.CallSites[i] = new(site.Start, site.End, Fixture.Caller + 0x294, site.Action, site.Filter, true);
        }, oldFailure);
        Reject("missing original LSDA record", f => f.Data.CallerTable.CallSites.RemoveAll(s => s.Start == Fixture.Caller + 0x138), oldFailure);
        Reject("ambiguous original LSDA record", f => f.Data.CallerTable.CallSites.Add(f.Data.CallerTable.CallSites.Single(s => s.Start == Fixture.Caller + 0x138)), oldFailure);
        Reject("unknown common unwind ABI", f => f.Context.Shapes[NativeBoundaryFixture.Resume] = null, oldFailure);
        PadBudgetRejections();
    }

    private static void PadBudgetRejections()
    {
        // Direct proof boundary tests complement the executable fixture. The native snapshot is real;
        // the 258-instruction handler and the malformed incoming edge must fail before any comparison.
        var f = new PadFixture();
        var lifter = new A64Lifter(f.Context);
        var owner = new Function { Address = Fixture.Caller, End = Fixture.Caller + 0x1000, Regs = RegisterModel.Arm64 };
        Set(lifter, "_fn", owner);
        Block left = new() { Start = Fixture.Caller }, right = new() { Start = Fixture.Caller + 0x400 };
        A64Block rawLeft = new() { Start = left.Start }, rawRight = new() { Start = right.Start };
        for (int k = 0; k < 129; k++)
        {
            ulong a = left.Start + (ulong)(k * 4), b = right.Start + (ulong)(k * 4);
            f.Data.Word(a, 0xD503201F); f.Data.Word(b, 0xD503201F);
            rawLeft.Instructions.Add(A64Decoder.Decode(0xD503201F, a)); rawRight.Instructions.Add(A64Decoder.Decode(0xD503201F, b));
        }
        var raw = new Dictionary<Block, A64Block> { [left] = rawLeft, [right] = rawRight };
        var region = new HashSet<Block> { left, right };
        MethodInfo proof = typeof(A64Lifter).GetMethod("EquivalentLandingPads", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object?[] arguments = [left, right, 1L, 1L, region, new HashSet<Block> { left }, new HashSet<Block> { right }, raw,
            (Func<Block, bool>)(_ => false), f.Data.CallerTable];
        Check(!(bool)proof.Invoke(lifter, arguments)!, "The whole-pad instruction budget rejects before attempting an oversized proof");
        rawLeft.Instructions.RemoveRange(1, 128); rawRight.Instructions.RemoveRange(1, 128);
        var outsider = new Block(); left.Preds.Add(outsider);
        Check(!(bool)proof.Invoke(lifter, arguments)!, "An unpaired ordinary incoming edge cannot acquire a handler proof");
    }
}
