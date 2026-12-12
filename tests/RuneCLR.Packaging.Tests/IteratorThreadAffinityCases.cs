using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class IteratorThreadAffinityCases
{
    private static readonly string CoreLib = typeof(object).Assembly.Location;
    private static readonly string Contract = typeof(RuneCLR.IMapScript).Assembly.FullName!;
    private const string IteratorSource = """
        using System.Collections.Generic;
        [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
        public static class Entry
        {
            public static IEnumerable<int> Iterate(int limit)
            {
                for (var i = 0; i < limit; i++) yield return i;
            }
        }
        """;

    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Compiler-generated iterator thread affinity is admitted without exposing the thread id", IteratorShape);
        yield return ("A direct author thread-id call still denies the shared getter reference", DirectThreadId);
        yield return ("An iterator plus a direct thread-id call denies the shared getter reference", IteratorPlusDirect);
    }

    private static void IteratorShape()
    {
        var image = Compile(IteratorSource);
        GameplayCapabilityPolicy.ValidateWithApiPolicy(image, [], Contract, new DenyThreadId());
    }

    private static void DirectThreadId()
    {
        var image = Compile("""
            [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
            public static class Entry
            {
                public static int Read() => System.Environment.CurrentManagedThreadId;
            }
            """);
        var error = Check.Throws<InvalidDataException>(() =>
            GameplayCapabilityPolicy.ValidateWithApiPolicy(image, [], Contract, new DenyThreadId()));
        Check.Assert(error.Message.Contains("thread-id-denied", StringComparison.Ordinal), error.Message);
    }

    private static void IteratorPlusDirect()
    {
        var image = Compile("""
            using System.Collections.Generic;
            [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
            public static class Entry
            {
                public static IEnumerable<int> Iterate(int limit)
                {
                    for (var i = 0; i < limit; i++) yield return i;
                }
                public static int Read() => System.Environment.CurrentManagedThreadId;
            }
            """);
        var error = Check.Throws<InvalidDataException>(() =>
            GameplayCapabilityPolicy.ValidateWithApiPolicy(image, [], Contract, new DenyThreadId()));
        Check.Assert(error.Message.Contains("thread-id-denied", StringComparison.Ordinal), error.Message);
    }

    private static byte[] Compile(string source)
    {
        var result = SourceCompiler.Compile("IteratorThreadAffinityAuthor", [new("Entry.cs", source)], [CoreLib]);
        Check.Assert(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }

    private sealed class DenyThreadId : IApiAccessPolicy
    {
        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation) =>
            target.TypeName == "System.Environment" && target.MemberName == "get_CurrentManagedThreadId"
                ? ApiDecision.Deny("thread-id-denied")
                : ApiDecision.Allow;
    }
}
