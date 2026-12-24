using System.Text.Json;
using Rewind.Analysis;
using Rewind.Model;

namespace Rewind.Output;

/// <summary>
/// Loads a previous recovery-evidence.jsonl ledger so incremental development runs
/// can skip methods previously marked "clean" whose native function bytes still match
/// by SHA-256. Never skips when the hash is missing, mismatched, or the previous run
/// was not clean.
/// </summary>
internal static class IncrementalRecovery
{
    internal sealed record PriorEntry(string Status, string? MappedBytesSha256);

    internal readonly record struct MethodKey(string Assembly, string MetadataToken, string DeclaringType, string MethodName);

    internal static Dictionary<MethodKey, PriorEntry> Load(string pathOrDirectory)
    {
        string path = Directory.Exists(pathOrDirectory)
            ? Path.Combine(pathOrDirectory, "recovery-evidence.jsonl")
            : pathOrDirectory;
        if (!File.Exists(path))
            throw new FileNotFoundException($"Incremental recovery evidence file not found: {path}", path);

        var entries = new Dictionary<MethodKey, PriorEntry>();
        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            string? assembly = root.TryGetProperty("assembly", out var pAsm) ? pAsm.GetString() : null;
            string? token = root.TryGetProperty("metadata_token", out var pTok) ? pTok.GetString() : null;
            string? declaringType = root.TryGetProperty("declaring_type", out var pDecl) ? pDecl.GetString() : null;
            string? methodName = root.TryGetProperty("method_name", out var pName) ? pName.GetString() : null;
            string? status = root.TryGetProperty("status", out var pStatus) ? pStatus.GetString() : null;
            if (assembly == null || token == null || declaringType == null || methodName == null || status == null)
                continue;

            string? sha256 = null;
            if (root.TryGetProperty("native_range", out var pRange) && pRange.ValueKind == JsonValueKind.Object &&
                pRange.TryGetProperty("mapped_bytes_sha256", out var pHash) && pHash.ValueKind == JsonValueKind.String)
            {
                sha256 = pHash.GetString();
            }

            entries[new MethodKey(assembly, token, declaringType, methodName)] = new PriorEntry(status, sha256);
        }
        return entries;
    }

    internal static bool CanSkipClean(
        Dictionary<MethodKey, PriorEntry> prior,
        Il2CppModel model,
        ProgramAnalysis program,
        MethodDef method,
        ulong bodyAddress)
    {
        if (bodyAddress == 0) return false;
        var key = new MethodKey(
            method.DeclaringType.Assembly.Name,
            $"0x{method.Token:X}",
            method.DeclaringType.ReflectionName,
            method.Name);
        if (!prior.TryGetValue(key, out PriorEntry? entry)) return false;
        if (!string.Equals(entry.Status, "clean", StringComparison.Ordinal)) return false;
        if (string.IsNullOrEmpty(entry.MappedBytesSha256)) return false;

        string? currentHash = RecoveryEvidence.ComputeRangeSha256(model, program, bodyAddress);
        return currentHash != null && string.Equals(currentHash, entry.MappedBytesSha256, StringComparison.OrdinalIgnoreCase);
    }
}
