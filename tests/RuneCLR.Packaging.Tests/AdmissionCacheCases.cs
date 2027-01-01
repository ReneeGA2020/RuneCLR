using RuneCLR.Packages;

internal static class AdmissionCacheCases
{
    public static IEnumerable<(string, Action)> Cases()
    {
        yield return ("AdmissionResultCache composite keys react to every admission input and ignore order", CompositeKeySensitivity);
        yield return ("AdmissionResultCache enforces bounded LRU eviction, atomic disk persistence, fail-closed reload, and thread safety", LruDiskAndConcurrency);
    }

    private static void CompositeKeySensitivity()
    {
        var closureA = new[] { ("Author.A, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", new string('a', 64)),
                               ("Author.B, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", new string('b', 64)) };
        var closureReordered = new[] { closureA[1], closureA[0] };
        var prov1 = new ProviderEvidenceFingerprint("GameCore", "GameCore, Version=1.0.0.0", new string('1', 64), true, ["Foo.Beta", "Foo.Alpha"]);
        var prov1Reordered = prov1 with { DeclaredDelegateNames = ["Foo.Alpha", "Foo.Beta", "Foo.Alpha"] };
        var prov2 = prov1 with { ImageSha256 = new string('2', 64) };

        var kBase = AdmissionResultCache.ComputeKey("client", closureA[0].Item1, closureA[0].Item2, closureA, "Contract, Version=1.0.0.0", "p1", [prov1], "s1");
        Check.Assert(kBase.Length == 64, "Composite key must be a 64-hex SHA-256 string.");

        var kSame = AdmissionResultCache.ComputeKey("client", closureA[0].Item1, closureA[0].Item2, closureReordered, "Contract, Version=1.0.0.0", "p1", [prov1Reordered], "s1");
        Check.Assert(kBase == kSame, "Reordered closure/provider inputs must produce the same key.");

        Check.Assert(kBase != AdmissionResultCache.ComputeKey("server", closureA[0].Item1, closureA[0].Item2, closureA, "Contract, Version=1.0.0.0", "p1", [prov1], "s1"), "Scope must affect key.");
        Check.Assert(kBase != AdmissionResultCache.ComputeKey("client", closureA[0].Item1, new string('c', 64), closureA, "Contract, Version=1.0.0.0", "p1", [prov1], "s1"), "Target hash must affect key.");
        Check.Assert(kBase != AdmissionResultCache.ComputeKey("client", closureA[0].Item1, closureA[0].Item2, [closureA[0]], "Contract, Version=1.0.0.0", "p1", [prov1], "s1"), "Closure must affect key.");
        Check.Assert(kBase != AdmissionResultCache.ComputeKey("client", closureA[0].Item1, closureA[0].Item2, closureA, "Contract, Version=2.0.0.0", "p1", [prov1], "s1"), "Contract must affect key.");
        Check.Assert(kBase != AdmissionResultCache.ComputeKey("client", closureA[0].Item1, closureA[0].Item2, closureA, "Contract, Version=1.0.0.0", "p2", [prov1], "s1"), "Policy fingerprint must affect key.");
        Check.Assert(kBase != AdmissionResultCache.ComputeKey("client", closureA[0].Item1, closureA[0].Item2, closureA, "Contract, Version=1.0.0.0", "p1", [prov2], "s1"), "Provider evidence hash must affect key.");
        Check.Assert(kBase != AdmissionResultCache.ComputeKey("client", closureA[0].Item1, closureA[0].Item2, closureA, "Contract, Version=1.0.0.0", "p1", [prov1], "s2"), "Additional salt must affect key.");
    }

    private static void LruDiskAndConcurrency()
    {
        using var dir = new TempDirectory();
        var diskPath = Path.Combine(dir.Path, "admission-cache.txt");
        var cache = new AdmissionResultCache(maxMemoryEntries: 8, maxDiskEntries: 6, diskCachePath: diskPath);

        var hot = AdmissionResultCache.ComputeKey("client", "Hot", new string('f', 64), [], "Contract", "p");
        Check.Assert(!cache.TryHit(hot), "Cold key must miss.");
        cache.Record(hot);
        Check.Assert(cache.TryHit(hot), "Recorded key must hit.");

        var keys = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            if (i == 6) Check.Assert(cache.TryHit(hot), "Touching hot key promotes it in LRU.");
            var k = AdmissionResultCache.ComputeKey("client", "Item" + i, i.ToString("x").PadLeft(64, '0'), [], "Contract", "p");
            keys.Add(k);
            cache.Record(k);
        }
        Check.Assert(cache.MemoryCount == 8, "Memory cache must stay bounded at maxMemoryEntries.");
        Check.Assert(cache.TryHit(hot), "Recently touched hot key must survive LRU eviction.");
        Check.Assert(!cache.TryHit(keys[0]), "Oldest key must be evicted.");
        Check.Assert(cache.TryHit(keys[^1]), "Newest key must remain resident.");

        // Append corrupt/invalid lines and reload into a brand new cache instance (simulating process restart).
        File.AppendAllText(diskPath, "not-a-valid-sha256\nUPPERCASE_INVALID\n");
        var reloaded = new AdmissionResultCache(maxMemoryEntries: 8, maxDiskEntries: 6, diskCachePath: diskPath);
        Check.Assert(!reloaded.TryHit("not-a-valid-sha256"), "Malformed disk entries must be ignored fail-closed.");
        Check.Assert(reloaded.TryHit(keys[^1]), "Most recent persisted entries must survive reload.");
        Check.Assert(reloaded.TryHit(keys[^2]), "Recent persisted entries must survive reload.");

        // Concurrent Record & TryHit must be thread-safe.
        var concurrentPath = Path.Combine(dir.Path, "concurrent-cache.txt");
        var concurrent = new AdmissionResultCache(maxMemoryEntries: 128, maxDiskEntries: 64, diskCachePath: concurrentPath);
        var concurrentKeys = Enumerable.Range(0, 48)
            .Select(i => AdmissionResultCache.ComputeKey("client", "C" + i, i.ToString("x").PadLeft(64, '1'), [], "Contract", "p"))
            .ToArray();
        Parallel.For(0, concurrentKeys.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            concurrent.Record(concurrentKeys[i]);
            Check.Assert(concurrent.TryHit(concurrentKeys[i]), "Concurrent recorded key must hit.");
        });
        var reloadedConcurrent = new AdmissionResultCache(maxMemoryEntries: 128, maxDiskEntries: 64, diskCachePath: concurrentPath);
        var hits = concurrentKeys.Count(k => reloadedConcurrent.TryHit(k));
        Check.Assert(hits == concurrentKeys.Length, $"Expected all {concurrentKeys.Length} concurrent keys persisted, got {hits}.");
    }
}
