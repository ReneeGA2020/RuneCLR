using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace ReflectionSerialization;

// Link into the trusted harness, never the author image. The caller is
// responsible for admission, mode evidence, disposal and unload observation.
public static class Measure
{
    public static string[] Input() => Enumerable.Range(0, 48).Select(i =>
        "{\"Id\":" + i.ToString(CultureInfo.InvariantCulture) + ",\"Items\":[" +
        string.Join(",", Enumerable.Range(0, 8).Select(k =>
            FormattableString.Invariant($"{{\"Text\":\"item\",\"X\":{k},\"Y\":{i},\"Width\":32,\"Show\":true}}"))) +
        "]}").ToArray();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Run(Assembly admitted, string[] input, int depth, bool clone, int warmRounds,
        Action<int, double, long, int> report)
    {
        if (AssemblyLoadContext.GetLoadContext(admitted)?.IsCollectible != true)
            throw new InvalidOperationException("A collectible author is required.");
        foreach (var name in new[] { "RuneCLR.EnableReflectionPolicy", "RuneCLR.EnableReflectionPolicyOriginScan" })
            if (!AppContext.TryGetSwitch(name, out bool enabled) || !enabled)
                throw new InvalidOperationException("Missing switch " + name);

        var run = admitted.GetType("ReflectionWorkload.Entry", true)!.GetMethod("Run")!
            .CreateDelegate<Func<string[], int, bool, int>>();
        for (int round = 0; round <= warmRounds; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            int sum = run(input, depth, clone);
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (sum != 24192 + depth) throw new InvalidOperationException("Unexpected checksum.");
            report(round, ms, bytes, sum);
        }
    }
}
