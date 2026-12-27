using System.Buffers;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

internal static partial class ReflectionPolicyTests
{
    private interface ISharedPoolRunner
    {
        void Run(bool rentAndReturn);
    }

    private sealed class SharedPoolRunner<T> : ISharedPoolRunner
    {
        public void Run(bool rentAndReturn)
        {
            if (rentAndReturn)
            {
                T[] rented = ArrayPool<T>.Shared.Rent(16);
                ArrayPool<T>.Shared.Return(rented);
            }
            else
            {
                ArrayPool<T>.Shared.Return(Array.Empty<T>());
            }
        }
    }

    private static void ExerciseSharedArrayPoolUnload()
    {
        byte[] fixturePe = BuildSharedArrayPoolFixturePe();
        foreach (bool useStruct in new[] { false, true })
        {
            foreach (bool rentAndReturn in new[] { false, true })
            {
                (WeakReference alcLongWeak, WeakReference typeLongWeak) =
                    ExecuteSharedArrayPoolInCollectibleContext(fixturePe, useStruct, rentAndReturn);

                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                Assert(!typeLongWeak.IsAlive,
                    $"SharedArrayPool<T> Gen2GcCallback resurrected collectible LoaderAllocator on GC round 1 (useStruct={useStruct}, rentAndReturn={rentAndReturn}).");

                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                Assert(!alcLongWeak.IsAlive,
                    $"Collectible ALC did not unload in 1 round after SharedArrayPool<T>.Return (useStruct={useStruct}, rentAndReturn={rentAndReturn}).");
            }
        }
        Pass("SharedArrayPool<T> trim callback does not resurrect collectible class/struct LoaderAllocators");
    }

    private static byte[] BuildSharedArrayPoolFixturePe()
    {
        var ab = new PersistedAssemblyBuilder(
            new AssemblyName("ReflectionPolicy.SharedArrayPoolFixture"),
            typeof(object).Assembly);
        ModuleBuilder mb = ab.DefineDynamicModule("ReflectionPolicy.SharedArrayPoolFixture");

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
    private static (WeakReference AlcLongWeak, WeakReference TypeLongWeak) ExecuteSharedArrayPoolInCollectibleContext(
        byte[] fixturePe,
        bool useStruct,
        bool rentAndReturn)
    {
        var alc = new AssemblyLoadContext($"private-sap-{useStruct}-{rentAndReturn}", isCollectible: true);
        try
        {
            using var stream = new MemoryStream(fixturePe);
            Assembly assembly = alc.LoadFromStream(stream);
            Type elementType = assembly.GetType(useStruct ? "CollectibleStruct" : "CollectibleClass", throwOnError: true)!;
            var runner = (ISharedPoolRunner)Activator.CreateInstance(typeof(SharedPoolRunner<>).MakeGenericType(elementType))!;
            runner.Run(rentAndReturn);
            return (
                new WeakReference(alc, trackResurrection: true),
                new WeakReference(elementType, trackResurrection: true));
        }
        finally
        {
            alc.Unload();
        }
    }
}
