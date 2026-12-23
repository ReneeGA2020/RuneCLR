using System.Reflection;
using System.Runtime.Loader;
using RuneCLR.Packages;

internal static class PrivateSpanBoundCases
{
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Private span entries require an actual guard and all direct callers bounded", ProveEntries);
    }
    private const string Source = """
        using System;
        using System.Reflection;
        public delegate int Reader(string text, Span<int> values);
        public static class Entry
        {
            public static int Calls;
            private static int Read(string text, Span<int> values)
            {
                Calls++;
                Span<Range> ranges = stackalloc Range[values.Length];
                return text.AsSpan().Split(ranges, ',');
            }
            public static int Run()
            {
                Span<int> values = stackalloc int[4];
                return Read("1,2", values) + Read("1,2", values.Slice(0, 2));
            }
            public static int ReflectDelegate()
            {
                var method = typeof(Entry).GetMethod("Read", BindingFlags.NonPublic | BindingFlags.Static)!;
                try { method.CreateDelegate<Reader>(); return 0; }
                catch (NotSupportedException) { return 1; }
            }
            public static int ReflectInvoke()
            {
                var method = typeof(Entry).GetMethod("Read", BindingFlags.NonPublic | BindingFlags.Static)!;
                try { method.Invoke(null, new object?[] { "1,2", null }); return 0; }
                catch (Exception) { return 1; }
            }
        }
        """;
    private static void ProveEntries()
    {
        var image = ReadonlyLengthCases.Compile("ClosedSpanEntryFixture", Source);
        var policy = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow, []);
        void Validate(byte[] bytes) => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(bytes, [],
            typeof(RuneCLR.IMapScript).Assembly.FullName!, policy, [], true, false,
            name => name.Name?.StartsWith("System.", StringComparison.Ordinal) == true ? Assembly.Load(name) : null);
        _ = Check.Throws<InvalidDataException>(() => Validate(image));
        var requiredFactory = typeof(AssemblyLoadContext).GetMethod("RuneCLR_CreateInterpreterRequired", BindingFlags.Static | BindingFlags.NonPublic);
        if (requiredFactory is null)
        {
            Console.WriteLine("SKIP private span execution: matching private runtime absent; no-guard refusal verified");
            return;
        }
        var create = requiredFactory.CreateDelegate<Func<string, Func<AssemblyLoadContext, AssemblyName, Assembly?>, AssemblyLoadContext>>();
        foreach (var protectedJit in new[] { false, true })
        {
            var context = protectedJit ? RequiredAuthorReflection.TryCreateProtectedJit("closed-span-protected", static (_, _) => null)!
                : create("closed-span-required", static (_, _) => null);
            Check.Assert(context is not null, "Expected matching controlled context");
            using var guard = RequiredAuthorReflection.TryAttach(context!, policy) ?? throw new InvalidOperationException("Expected actual origin guard");
            try
            {
                Check.Assert(guard.TryEnableEnvironmentGuard() && guard.IsProtectedJit == protectedJit, "Actual guard mode differs");
                if (!protectedJit)
                {
                    var getPolicy = typeof(AssemblyLoadContext).GetMethod("RuneCLR_GetExecutionPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .CreateDelegate<Func<AssemblyLoadContext, int>>();
                    Check.Assert(getPolicy(context!) == 1, "Required interpreter policy was not acknowledged");
                }
                Validate(image);
                var competing = create("closed-span-other-owner", static (_, _) => null);
                try
                {
                    using var otherGuard = RequiredAuthorReflection.TryAttach(competing, policy) ?? throw new InvalidOperationException("Expected second guard");
                    _ = Check.Throws<InvalidDataException>(() => Validate(image));
                }
                finally { competing.Unload(); }
                Validate(image);
                foreach (var debug in new[] { false, true }) Validate(ReadonlyLengthCases.Compile("ClosedSpanEntryFixture", Source, debug));
                foreach (var invalid in new[]
                {
                    Source.Replace("private static int Read", "public static int Read"),
                    Source.Replace("Calls++;", "values = new int[5000]; Calls++;"),
                    Source.Replace("public static int Run()", "public static Reader Escape() => Read; public static int Run()"),
                    Source.Replace("public static int Run()", "public static int Other(int length) { Span<int> unbounded = new int[length]; return Read(\"x\", unbounded); } public static int Run()"),
                    Source.Replace("Span<int> values = stackalloc int[4];", "Span<int> values = stackalloc int[4]; Mutate(ref values);")
                        .Replace("public static int Run()", "static void Mutate(ref Span<int> span) { span = new int[5000]; } public static int Run()")
                })
                    _ = Check.Throws<InvalidDataException>(() => Validate(ReadonlyLengthCases.Compile("ClosedSpanEntryFixture", invalid)));

                // Only our independently authored fixture executes, never the
                // supplied project or its libraries. Both modes use the original
                // controlled load callback and reflection origin enforcement.
                var assembly = guard.LoadOwnedImage(image);
                var entry = assembly.GetType("Entry")!;
                var run = entry.GetMethod("Run")!.CreateDelegate<Func<int>>();
                var reflectDelegate = entry.GetMethod("ReflectDelegate")!.CreateDelegate<Func<int>>();
                var reflectInvoke = entry.GetMethod("ReflectInvoke")!.CreateDelegate<Func<int>>();
                Check.Assert(run() == 4 && (int)entry.GetField("Calls")!.GetValue(null)! == 2, "Expected two bounded direct entries");
                Check.Assert(reflectDelegate() == 1 && reflectInvoke() == 1 && (int)entry.GetField("Calls")!.GetValue(null)! == 2,
                    "Reflection reached a private span entry or its delegate");
                guard.Dispose();
                _ = Check.Throws<InvalidDataException>(() => Validate(image));
                Console.WriteLine($"PASS private span actual mode={(protectedJit ? "protected-jit" : "required")} direct=2 reflection=refused disposed=refused");
            }
            finally { context!.Unload(); }
        }
    }
}
