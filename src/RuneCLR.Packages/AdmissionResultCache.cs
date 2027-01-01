using System.Security.Cryptography;
using System.Text;

namespace RuneCLR.Packages;

/// <summary>
/// Scalar fingerprint describing a trusted provider's delegate evidence inputs for cache keying.
/// Retains no Assembly, Type, byte[] or AssemblyLoadContext references.
/// </summary>
public sealed record ProviderEvidenceFingerprint(
    string SimpleName,
    string AssemblyIdentity,
    string ImageSha256,
    bool IncludePublicDelegates,
    IReadOnlyList<string>? DeclaredDelegateNames = null);

/// <summary>
/// Bounded, thread-safe, scalar-only cache of clean static admission decisions.
/// Stores only 64-character lowercase SHA-256 composite keys (never Assembly, Type, byte[] or
/// AssemblyLoadContext references), so collectible contexts remain freely unloadable.
/// Optional disk persistence is atomic and fail-closed: any missing, corrupt, oversized or
/// unreadable file simply falls back to live admission without throwing.
/// </summary>
public sealed class AdmissionResultCache
{
    private const string Schema = "runeclr-admission-cache/v1";
    public const int DefaultMaxMemoryEntries = 512;
    public const int DefaultMaxDiskEntries = 256;
    private const long MaxDiskFileBytes = 256 * 1024;

    private readonly object gate = new();
    private readonly object diskWriteGate = new();
    private readonly Dictionary<string, LinkedListNode<string>> memory = new(StringComparer.Ordinal);
    private readonly LinkedList<string> order = new();
    private readonly int maxMemoryEntries;
    private readonly int maxDiskEntries;
    private readonly string? diskCachePath;
    private bool diskLoaded;

    public AdmissionResultCache(
        int maxMemoryEntries = DefaultMaxMemoryEntries,
        int maxDiskEntries = DefaultMaxDiskEntries,
        string? diskCachePath = null)
    {
        if (maxMemoryEntries < 1)
            throw new ArgumentOutOfRangeException(nameof(maxMemoryEntries), "Capacity must be at least 1.");
        if (maxDiskEntries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxDiskEntries), "Disk capacity cannot be negative.");
        this.maxMemoryEntries = maxMemoryEntries;
        this.maxDiskEntries = maxDiskEntries;
        this.diskCachePath = string.IsNullOrWhiteSpace(diskCachePath) ? null : diskCachePath;
    }

    public int MemoryCount
    {
        get { lock (gate) return memory.Count; }
    }

    /// <summary>
    /// Computes a deterministic 64-hex SHA-256 key binding every input that can affect static
    /// admission, including the current RuneCLR.Packages module version ID so SDK upgrades
    /// automatically invalidate prior entries.
    /// </summary>
    public static string ComputeKey(
        string scope,
        string targetIdentity,
        string targetSha256,
        IReadOnlyCollection<(string Identity, string Sha256)> privateClosure,
        string contractIdentity,
        string policyFingerprint,
        IReadOnlyCollection<ProviderEvidenceFingerprint>? providerEvidence = null,
        string? additionalSalt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetSha256);
        ArgumentNullException.ThrowIfNull(privateClosure);
        ArgumentException.ThrowIfNullOrWhiteSpace(contractIdentity);
        ArgumentNullException.ThrowIfNull(policyFingerprint);

        var sb = new StringBuilder(512);
        sb.Append(Schema).Append('\n');
        sb.Append("scope=").Append(scope).Append('\n');
        sb.Append("sdk=").Append(typeof(GameplayCapabilityPolicy).Module.ModuleVersionId.ToString("N")).Append('\n');
        if (!string.IsNullOrEmpty(additionalSalt))
            sb.Append("salt=").Append(additionalSalt).Append('\n');
        sb.Append("target=").Append(targetIdentity).Append('|').Append(targetSha256.ToLowerInvariant()).Append('\n');
        sb.Append("contract=").Append(contractIdentity).Append('\n');
        sb.Append("policy=").Append(policyFingerprint).Append('\n');

        var sortedClosure = new List<(string Identity, string Sha256)>(privateClosure.Count);
        foreach (var item in privateClosure)
            sortedClosure.Add((item.Identity ?? "", (item.Sha256 ?? "").ToLowerInvariant()));
        sortedClosure.Sort(static (a, b) =>
        {
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Identity, b.Identity);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Sha256, b.Sha256);
        });
        sb.Append("closure=").Append(sortedClosure.Count).Append('\n');
        for (var i = 0; i < sortedClosure.Count; i++)
            sb.Append(sortedClosure[i].Identity).Append('|').Append(sortedClosure[i].Sha256).Append('\n');

        if (providerEvidence is { Count: > 0 })
        {
            var sortedProviders = new List<ProviderEvidenceFingerprint>(providerEvidence);
            sortedProviders.Sort(static (a, b) =>
            {
                var cmp = StringComparer.Ordinal.Compare(a.SimpleName, b.SimpleName);
                if (cmp != 0) return cmp;
                cmp = StringComparer.OrdinalIgnoreCase.Compare(a.AssemblyIdentity, b.AssemblyIdentity);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ImageSha256, b.ImageSha256);
            });
            sb.Append("providers=").Append(sortedProviders.Count).Append('\n');
            for (var i = 0; i < sortedProviders.Count; i++)
            {
                var p = sortedProviders[i];
                sb.Append(p.SimpleName).Append('|')
                  .Append(p.AssemblyIdentity).Append('|')
                  .Append(p.ImageSha256.ToLowerInvariant()).Append('|')
                  .Append(p.IncludePublicDelegates ? '1' : '0').Append('|');
                if (p.DeclaredDelegateNames is { Count: > 0 })
                {
                    var decls = p.DeclaredDelegateNames
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(static d => d, StringComparer.Ordinal);
                    sb.Append(string.Join(';', decls));
                }
                sb.Append('\n');
            }
        }
        else
        {
            sb.Append("providers=0\n");
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    public bool TryHit(string key)
    {
        if (!IsValidHexSha256(key)) return false;
        lock (gate)
        {
            EnsureDiskLoadedLocked();
            if (!memory.TryGetValue(key, out var node)) return false;
            if (node != order.Last)
            {
                order.Remove(node);
                order.AddLast(node);
            }
            return true;
        }
    }

    public void Record(string key)
    {
        if (!IsValidHexSha256(key)) return;
        string[]? snapshot = null;
        lock (gate)
        {
            EnsureDiskLoadedLocked();
            if (!AddBoundedLocked(key)) return;
            if (diskCachePath is not null && maxDiskEntries > 0)
                snapshot = TakeRecentForDiskLocked();
        }
        if (snapshot is not null && diskCachePath is not null)
            TryWriteDisk(diskCachePath, snapshot);
    }

    public void ClearMemory()
    {
        lock (gate)
        {
            memory.Clear();
            order.Clear();
            diskLoaded = false;
        }
    }

    private bool AddBoundedLocked(string key)
    {
        if (memory.TryGetValue(key, out var existing))
        {
            if (existing != order.Last)
            {
                order.Remove(existing);
                order.AddLast(existing);
            }
            return false;
        }
        var node = order.AddLast(key);
        memory.Add(key, node);
        while (order.Count > maxMemoryEntries)
        {
            var oldest = order.First!;
            order.RemoveFirst();
            memory.Remove(oldest.Value);
        }
        return true;
    }

    private string[] TakeRecentForDiskLocked()
    {
        var count = Math.Min(order.Count, maxDiskEntries);
        var result = new string[count];
        var node = order.Last;
        for (var i = count - 1; i >= 0 && node is not null; i--, node = node.Previous)
            result[i] = node.Value;
        return result;
    }

    private void EnsureDiskLoadedLocked()
    {
        if (diskLoaded) return;
        diskLoaded = true;
        if (diskCachePath is null || maxDiskEntries == 0) return;
        try
        {
            if (!File.Exists(diskCachePath)) return;
            var info = new FileInfo(diskCachePath);
            if (info.Length <= 0 || info.Length > MaxDiskFileBytes) return;
            var loaded = 0;
            foreach (var raw in File.ReadLines(diskCachePath, Encoding.UTF8))
            {
                if (loaded >= maxDiskEntries) break;
                var line = raw.Trim();
                if (!IsValidHexSha256(line)) continue;
                AddBoundedLocked(line);
                loaded++;
            }
        }
        catch
        {
            // Fail-closed: corrupt or unreadable cache falls back cleanly to live admission.
        }
    }

    private void TryWriteDisk(string path, string[] keys)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            lock (diskWriteGate)
            {
                var tmp = path + ".tmp." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId;
                File.WriteAllLines(tmp, keys, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch
        {
            // Persistence is best-effort; never block session admission.
        }
    }

    private static bool IsValidHexSha256(string value)
    {
        if (value is null || value.Length != 64) return false;
        for (var i = 0; i < 64; i++)
        {
            var c = value[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        }
        return true;
    }
}
