using System.Buffers;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

internal static class SharedArrayPoolUnloadTests
{
    private const int MaxExtraRounds = 10;

    private static readonly string[] Modes =
    [
        "class:noop",
        "class:rent-only",
        "class:return-empty",
        "class:rent-return",
        "struct:noop",
        "struct:rent-only",
        "struct:return-empty",
        "struct:rent-return",
    ];

    internal static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Collectible types returned to ArrayPool<T>.Shared unload cleanly", CollectibleArrayPoolUnloadsCleanly);
    }

    private static void CollectibleArrayPoolUnloadsCleanly()
    {
        byte[] fixturePe = BuildCollectibleFixtureAssembly();
        foreach (string mode in Modes)
        {
            Observation observation = ObserveMode(fixturePe, mode);
            if (observation.PermanentLeak)
            {
                throw new InvalidOperationException(
                    $"Collectible AssemblyLoadContext did not unload for ArrayPool<T>.Shared mode '{mode}' " +
                    $"(typeResurrectedAfterGc1={observation.TypeResurrectedAfterGc1}, " +
                    $"alcAliveAfter1Round={observation.AlcAliveAfter1Round}, " +
                    $"extraRounds={observation.ExtraRoundsToUnload}).");
            }
        }
    }

    internal static int Probe()
    {
        bool hasNonGenericTrim =
            typeof(ArrayPool<>).Assembly.GetType("System.Buffers.ISharedArrayPoolTrimmable") is not null;
        Console.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"CoreLib: {typeof(object).Assembly.Location}");
        Console.WriteLine($"CoreLibHasNonGenericTrimCallback: {hasNonGenericTrim}");

        byte[] fixturePe = BuildCollectibleFixtureAssembly();
        int failures = 0;

        foreach (string mode in Modes)
        {
            Observation obs = ObserveMode(fixturePe, mode);
            bool strictPass = !obs.TypeResurrectedAfterGc1 && !obs.AlcAliveAfter1Round && !obs.PermanentLeak;
            if (!strictPass)
                failures++;

            Console.WriteLine(
                $"[{(strictPass ? "PASS" : "FAIL")}] {mode,-20} | " +
                $"typeResurrectedAfterGc1={obs.TypeResurrectedAfterGc1,-5} | " +
                $"alcAliveAfter1Round={obs.AlcAliveAfter1Round,-5} | " +
                $"extraRoundsToUnload={obs.ExtraRoundsToUnload} | " +
                $"permanentLeak={obs.PermanentLeak}");
        }

        Console.WriteLine($"SHARED_ARRAY_POOL_PROBE {(failures == 0 ? "PASS" : "FAIL")} strict={Modes.Length - failures}/{Modes.Length}");
        return failures == 0 ? 0 : 1;
    }

    private static Observation ObserveMode(byte[] fixturePe, string mode)
    {
        (WeakReference alcLongWeak, WeakReference typeLongWeak) = ExecuteInCollectibleContext(fixturePe, mode);

        // 1st aggressive Gen2 GC: Gen2GcCallback must not resurrect the collectible LoaderAllocator.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        bool typeResurrectedAfterGc1 = typeLongWeak.IsAlive;

        // Wait for LoaderAllocatorScout finalizer, then 2nd Gen2 GC to collect the ALC itself.
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        bool alcAliveAfter1Round = alcLongWeak.IsAlive;

        int extraRounds = 0;
        while (alcLongWeak.IsAlive && extraRounds < MaxExtraRounds)
        {
            extraRounds++;
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }

        return new Observation(
            typeResurrectedAfterGc1,
            alcAliveAfter1Round,
            extraRounds,
            alcLongWeak.IsAlive);
    }

    private static byte[] BuildCollectibleFixtureAssembly()
    {
        var ab = new PersistedAssemblyBuilder(
            new AssemblyName("RuneCLR.SharedArrayPoolUnloadFixture"),
            typeof(object).Assembly);
        ModuleBuilder mb = ab.DefineDynamicModule("RuneCLR.SharedArrayPoolUnloadFixture");

        TypeBuilder classType = mb.DefineType(
            "CollectibleClass",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        classType.DefineField("Id", typeof(int), FieldAttributes.Public);
        classType.CreateType();

        TypeBuilder structType = mb.DefineType(
            "CollectibleStruct",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout,
            typeof(ValueType));
        structType.DefineField("A", typeof(int), FieldAttributes.Public);
        structType.DefineField("B", typeof(long), FieldAttributes.Public);
        structType.CreateType();

        using var stream = new MemoryStream();
        ab.Save(stream);
        return stream.ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference AlcLongWeak, WeakReference TypeLongWeak) ExecuteInCollectibleContext(
        byte[] fixturePe,
        string mode)
    {
        var alc = new AssemblyLoadContext($"shared-array-pool-{mode}", isCollectible: true);
        try
        {
            using var stream = new MemoryStream(fixturePe);
            Assembly assembly = alc.LoadFromStream(stream);
            bool useStruct = mode.StartsWith("struct:", StringComparison.Ordinal);
            string op = mode[(mode.IndexOf(':') + 1)..];
            Type elementType = assembly.GetType(useStruct ? "CollectibleStruct" : "CollectibleClass", throwOnError: true)!;

            // Dispatch via a non-generic interface so reflection invoker caches cannot perturb GC observations.
            var runner = (IPoolRunner)Activator.CreateInstance(typeof(PoolRunner<>).MakeGenericType(elementType))!;
            runner.Run(op);

            return (
                new WeakReference(alc, trackResurrection: true),
                new WeakReference(elementType, trackResurrection: true));
        }
        finally
        {
            alc.Unload();
        }
    }

    private interface IPoolRunner
    {
        void Run(string op);
    }

    private sealed class PoolRunner<T> : IPoolRunner
    {
        public void Run(string op)
        {
            switch (op)
            {
                case "noop":
                    _ = default(T);
                    break;
                case "rent-only":
                    _ = ArrayPool<T>.Shared.Rent(16).Length;
                    break;
                case "return-empty":
                    ArrayPool<T>.Shared.Return(Array.Empty<T>());
                    break;
                case "rent-return":
                    T[] rented = ArrayPool<T>.Shared.Rent(16);
                    ArrayPool<T>.Shared.Return(rented);
                    break;
                default:
                    throw new ArgumentException($"Unknown mode operation: {op}", nameof(op));
            }
        }
    }

    private readonly record struct Observation(
        bool TypeResurrectedAfterGc1,
        bool AlcAliveAfter1Round,
        int ExtraRoundsToUnload,
        bool PermanentLeak);
}
