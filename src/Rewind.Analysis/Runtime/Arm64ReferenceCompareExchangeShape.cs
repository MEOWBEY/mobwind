using Rewind.Analysis.Arm64;
using Rewind.Binary;

namespace Rewind.Analysis.Runtime;

/// <summary>
/// A complete eight-byte acquire/release CAS followed unconditionally by the already
/// API-anchored mark-only GC operation. No entry address, field or game name is assumed.
/// The reference type and observable result lanes remain a caller proof obligation.
/// </summary>
internal static class Arm64ReferenceCompareExchangeShape
{
    internal static int Add(NativeImage image, Func<ulong, bool> isManaged, RuntimeHelpers helpers,
        IEnumerable<ulong>? knownEntries = null)
    {
        if (image.Arch != CpuArch.Arm64) return 0;
        var bodies = new Arm64CompleteHelperBodies(image, isManaged, knownEntries);
        if (Arm64MarkOnlyWriteBarrierShape.Identify(image.Exports, bodies.Body, allowAnyTableOffset: true) is not { } mark) return 0;
        bool MarkOnly(ulong target) => bodies.ResolveBranch(target) == mark &&
            (helpers.At(target) == null ||
             helpers.At(target) is { Kind: HelperKind.WriteBarrier, NoReturn: false, ReturnsValue: false } &&
             (helpers.At(target) is not { ManagedStoreBarrierOnly: true } info ||
              info.IntArgs == 1 && info.Arm64Clobbers == Arm64MarkOnlyWriteBarrierShape.Clobbers));
        var roots = bodies.Sizes.Where(p => p.Value == 68 && helpers.At(p.Key) == null &&
            Matches(bodies.Body(p.Key), MarkOnly)).Select(p => p.Key).ToHashSet();
        int added = 0;
        foreach (ulong start in bodies.Sizes.Keys)
        {
            if (helpers.At(start) != null || !roots.Contains(bodies.ResolveBranch(start))) continue;
            helpers.Add(start, new HelperInfo(HelperKind.InterlockedCompareExchange, 3, false, true,
                "complete ARM64 reference CAS with API-anchored mark-only barrier (typed caller proof required)")
            { ReferenceAtomicCallerProof = true });
            added++;
        }
        return added;
    }

    internal static bool Matches(A64Instruction[] body, Func<ulong, bool> markOnly)
    {
        // x0 is the location throughout the loop and at BL; x1 is the replacement and
        // x2 the comparand. Retry only a failed exclusive store. The mismatch arm clears
        // exclusivity. Both arms execute DMB and the exact mark-only helper. On success
        // x2 equals the old x8; on mismatch x8 is returned directly. x19/LR are restored.
        uint[] exact = [
            0xA9BF4FFE, 0xC85FFC08, 0xEB02011F, 0x540000A1,
            0xC809FC01, 0x35FFFF89, 0x52800029, 0x14000003,
            0xD5033F5F, 0x2A1F03E9, 0xD5033BBF, 0x7100013F,
            0x9A881053, 0, 0xAA1303E0, 0xA8C14FFE, 0xD65F03C0
        ];
        if (body.Length != exact.Length || (body[0].Address & 3) != 0) return false;
        for (int i = 0; i < exact.Length; i++)
            if (body[i].Address != body[0].Address + (ulong)i * 4 || i != 13 && body[i].Word != exact[i]) return false;
        return body[13].Op == A64Op.Bl && (body[13].Word & 0xFC000000U) == 0x94000000U &&
            markOnly(body[13].Target);
    }
}
