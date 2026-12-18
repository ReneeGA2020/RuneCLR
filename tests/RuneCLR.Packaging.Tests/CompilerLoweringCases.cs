using System.Collections;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class CompilerLoweringCases
{
    public static IEnumerable<(string, Action)> Cases()
    {
        yield return ("A readonly collection expression carries a confined compiler field token", () =>
        {
            var bytes = Compile("""
                using System;
                public static class Example
                {
                    public static int Read(int index)
                    {
                        ReadOnlySpan<int> table = [1, 3, 7, 11];
                        return table[index];
                    }
                }
                """, typeof(object).Assembly.Location);
            var policy = new RecordingPolicy();
            Inspect(bytes, policy);
            Check.Assert(policy.ProvenSpanInitializers > 0, "Expected a proven compiler initializer.");
            Check.Throws<InvalidDataException>(() => Inspect(bytes, new RecordingPolicy(denyInitializer: true)));
            Check.Throws<InvalidDataException>(() => Inspect(bytes, policy, typeTokens: false));
        });
        yield return ("A CreateSpan call without compiler data is rejected", () =>
        {
            var bytes = Compile("""
                using System;
                using System.Runtime.CompilerServices;
                public static class Example
                {
                    public static int Read() => RuntimeHelpers.CreateSpan<int>(default).Length;
                }
                """, typeof(object).Assembly.Location);
            var error = Check.Throws<InvalidDataException>(() => Inspect(bytes, new RecordingPolicy()));
            Check.Assert(error.Message.Contains("adjacent, aligned compiler data token"), error.Message);
        });
        yield return ("Readonly Boolean literals used by BitArray are read from bounded compiler data", () =>
        {
            var bytes = Compile("""
                using System;
                using System.Collections;
                public static class Example
                {
                    public static bool Read()
                    {
                        ReadOnlySpan<bool> data = [true, false, true];
                        return new BitArray(data)[2];
                    }
                }
                """, typeof(object).Assembly.Location, typeof(BitArray).Assembly.Location);
            Inspect(bytes, new RecordingPolicy());
        });
        yield return ("Environment reference markers distinguish the exact guarded members", () =>
        {
            var runtimeFacade = Path.Combine(AppContext.BaseDirectory, "refs", "System.Runtime.dll");
            var bytes = Compile("""
                using System;
                public static class Example
                {
                    public static string? ReadVariable(string name) => Environment.GetEnvironmentVariable(name);
                    public static string ReadMachine() => Environment.MachineName;
                    public static string ReadNewLine() => Environment.NewLine;
                    public static string? ReadOtherOverload(string name) =>
                        Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Process);
                }
                """, runtimeFacade);
            var policy = new RecordingPolicy();
            Inspect(bytes, policy);
            Check.Assert(policy.GuardedEnvironmentMembers.SetEquals(new[]
                {
                    ("GetEnvironmentVariable", 1),
                    ("get_MachineName", 0)
                }), "Unexpected environment marker results.");
        });
    }

    private static byte[] Compile(string source, params string[] references)
    {
        var result = SourceCompiler.Compile("CompilerLowering", [new("Example.cs", source)], references);
        Check.Assert(result.Succeeded, string.Join(", ", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }

    private static void Inspect(byte[] bytes, IApiAccessPolicy policy, bool typeTokens = true) =>
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(bytes, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
            policy, [], typeTokens, true);

    private sealed class RecordingPolicy(bool denyInitializer = false) : IApiAccessPolicy
    {
        internal int ProvenSpanInitializers { get; private set; }
        internal HashSet<(string Name, int Count)> GuardedEnvironmentMembers { get; } = [];

        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation)
        {
            if (target.IsEnvironmentReadV1 && target.MemberName is { } member && target.Signature is { } signature)
                GuardedEnvironmentMembers.Add((member, signature.ParameterTypes.Length));
            if (target.IsProvenStaticSpanInitializer && target.MemberName == "CreateSpan" && operation == ApiOperation.Reference)
            {
                ProvenSpanInitializers++;
                if (denyInitializer) return ApiDecision.Deny("Static span initialization denied.");
            }
            return ApiDecision.Allow;
        }
    }
}
