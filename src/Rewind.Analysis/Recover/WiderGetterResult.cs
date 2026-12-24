using Rewind.Analysis.Hir;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

/// <summary>Restore the declared result type of an accessor that replaced a
/// direct native field read. Narrow it only with exact field/getter evidence.</summary>
internal static class WiderGetterResult
{
    private static bool PlainRef(TypeSig? sig) => sig switch
    {
        TypeDefSig { Definition: { IsValueType: false, IsGenericDefinition: false } } => true,
        GenericInstSig { IsValueType: false, Definition: { IsValueType: false } } g when
            !g.ContainsGenericParameter && g.Arguments.Length == g.Definition.GenericParameters.Length => true,
        SzArraySig a when !a.ContainsGenericParameter => true,
        _ => false,
    };

    private static bool IsArrayInterface(TypeSig array, TypeSig target, SigFactory? sigs)
    {
        if (array is not SzArraySig sz) return false;
        if (target is TypeDefSig { Definition: { IsInterface: true } td })
            return td.FullName is "System.Collections.IList" or "System.Collections.ICollection" or
                "System.Collections.IEnumerable" or "System.Collections.IStructuralComparable" or
                "System.Collections.IStructuralEquatable";
        if (target is GenericInstSig { Definition: { IsInterface: true } gd, Arguments.Length: 1 } gi &&
            gd.FullName is "System.Collections.Generic.IList" or
                "System.Collections.Generic.ICollection" or
                "System.Collections.Generic.IEnumerable" or
                "System.Collections.Generic.IReadOnlyList" or
                "System.Collections.Generic.IReadOnlyCollection")
            return gi.Arguments[0].Key == sz.ElementType.Key ||
                sigs != null && !sz.ElementType.IsValueType && !gi.Arguments[0].IsValueType &&
                Assignable(sz.ElementType, gi.Arguments[0], sigs);
        return false;
    }

    private static bool Assignable(TypeSig from, TypeSig to, SigFactory? sigs)
    {
        if (from.Key == to.Key) return true;
        if (from is SzArraySig) return IsArrayInterface(from, to, sigs);
        if (from is TypeDefSig { Definition: { } fd } && to is TypeDefSig { Definition: { } td })
            return Assignable(fd, td);
        if (sigs == null) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<TypeSig>();
        pending.Push(from);
        while (pending.TryPop(out TypeSig? cur))
        {
            if (!seen.Add(cur.Key)) continue;
            if (cur.Key == to.Key) return true;
            TypeDef? def = cur.Definition;
            if (def == null) continue;
            TypeSig[] args = (cur as GenericInstSig)?.Arguments ?? [];
            if (args.Length != def.GenericParameters.Length) continue;
            if (def.BaseType != null)
            {
                TypeSig parent = sigs.Substitute(def.BaseType, args, []);
                if (PlainRef(parent)) pending.Push(parent);
            }
            foreach (TypeSig iface in def.Interfaces)
            {
                TypeSig inst = sigs.Substitute(iface, args, []);
                if (PlainRef(inst)) pending.Push(inst);
            }
        }
        return false;
    }

    private static bool Assignable(TypeDef from, TypeDef to)
    {
        var seen=new HashSet<TypeDef>();
        var pending=new Stack<TypeDef>();
        pending.Push(from);
        while(pending.TryPop(out var t))
        {
            if(!seen.Add(t))continue;
            if(ReferenceEquals(t,to))return true;
            if(t.BaseType is TypeDefSig b && PlainRef(b))pending.Push(b.Definition);
            foreach(var i in t.Interfaces)
                if(i is TypeDefSig d && PlainRef(d))pending.Push(d.Definition);
        }
        return false;
    }

    internal static bool ProvesFieldReturn(MethodDef getter,FieldDef field,TypeSig? expected,
        uint first,uint second,int extent,bool arm64,int pointerSize,SigFactory? sigs=null)
    {
        if(!arm64||pointerSize!=8||extent!=8||getter.IsStatic||getter.IsVirtual||getter.IsAbstract||
           getter.IsConstructor||getter.IsGenericDefinition||getter.Parameters.Length!=0||
           getter.DeclaringType.IsValueType||getter.DeclaringType.IsGenericDefinition||
           field.IsStatic||!ReferenceEquals(getter.DeclaringType,field.DeclaringType)||
           !PlainRef(field.Type)||!PlainRef(expected)||!PlainRef(getter.ReturnType)||
           !ReferenceEquals(expected,field.Type)||field.Type.Key==getter.ReturnType.Key||
           field.Offset<16||field.Offset%8!=0||field.Offset/8>4095||
           getter.DeclaringType.Fields.Count(f=>!f.IsStatic&&f.Offset==field.Offset)!=1||
           !getter.DeclaringType.Fields.Contains(field))return false;
        if(!Assignable(field.Type,getter.ReturnType,sigs)||
           Assignable(getter.ReturnType,field.Type,sigs))return false;
        return first==(0xf9400000u|((uint)(field.Offset/8)<<10)) && second==0xd65f03c0u;
    }

    internal static HExpr? TryRestore(HField field,HCall call,ProgramAnalysis program)
    {
        var getter=call.Method;var image=program.Model.Image;
        if(Environment.GetEnvironmentVariable("REWIND_NO_TYPED_WIDER_GETTER")!=null||
           call.This==null||call.Virtual||call.Constrained!=null||call.Arguments.Length!=0||
           call.MethodArguments.Length!=0||call.DeclaringType!=null||
           !ReferenceEquals(call.This.Type?.Definition,getter.DeclaringType)||
           getter.Address==0||program.RangeOf(getter.Address) is not {} r||
           r.Start!=getter.Address||r.End-r.Start!=8||!image.IsCodeAddress(r.Start)||
           !image.IsMapped(r.Start,8))return null;
        if(!ProvesFieldReturn(getter,field.Field,field.Type,image.U32(r.Start),
              image.U32(r.Start+4),8,image.Arch==CpuArch.Arm64,image.PointerSize,program.Model.Sigs))return null;
        call.Type=getter.ReturnType;
        return new HTypeExpr(HTypeOp.CastClass,field.Field.Type,call){Type=field.Field.Type};
    }
}
