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
        yield return ("Readonly one-byte enum and sbyte collection expressions are read from bounded compiler data", () =>
        {
            var valid = Compile("""
                using System;
                public enum ClassId : byte { Sword = 0, Body = 1, Formation = 2 }
                public enum SignedKind : sbyte { Neg = -1, Zero = 0, Pos = 1 }
                public static class Example
                {
                    public static bool KeyFits(byte target)
                    {
                        foreach (var cls in (ReadOnlySpan<ClassId>)[ClassId.Sword, ClassId.Body, ClassId.Formation])
                            if ((byte)cls == target) return true;
                        return false;
                    }

                    public static ReadOnlySpan<SignedKind> SignedValues() => [SignedKind.Neg, SignedKind.Zero, SignedKind.Pos];

                    public static int SumOffsets()
                    {
                        ReadOnlySpan<sbyte> offsets = [-2, 0, 5];
                        int total = 0;
                        foreach (var offset in offsets) total += offset;
                        return total;
                    }

                    public static int CombineWithStackalloc(byte target)
                    {
                        Span<int> counts = stackalloc int[3];
                        int hits = 0;
                        foreach (var cls in (ReadOnlySpan<ClassId>)[ClassId.Sword, ClassId.Body, ClassId.Formation])
                            if ((byte)cls == target) { counts[(int)cls]++; hits++; }
                        return hits + counts[0];
                    }
                }
                """, typeof(object).Assembly.Location);
            // Both without and with verified runtime resolution (which also registers verified value-type span ctors in stackSpanWidths).
            Inspect(valid, new RecordingPolicy());
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(valid, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
                new RecordingPolicy(), [], true, true, System.Reflection.Assembly.Load);
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(valid, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
                new RecordingPolicy(), [], true, true, System.Reflection.Assembly.Load, [], relaxStructuralProofs: true);

            var sameEnumWithStackalloc = Compile("""
                using System;
                public enum ClassId : byte { Sword = 0, Body = 1, Formation = 2 }
                public static class Example
                {
                    public static bool CombineWithSameEnumStackalloc(byte target)
                    {
                        Span<ClassId> seen = stackalloc ClassId[3];
                        seen[0] = (ClassId)target;
                        foreach (var cls in (ReadOnlySpan<ClassId>)[ClassId.Sword, ClassId.Body, ClassId.Formation])
                            if (cls == seen[0]) return true;
                        return false;
                    }
                }
                """, typeof(object).Assembly.Location);
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(sameEnumWithStackalloc, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
                new RecordingPolicy(), [], true, true, System.Reflection.Assembly.Load);

            // External verified runtime one-byte enum requires verified runtime resolution.
            var runtimeFacade = Path.Combine(AppContext.BaseDirectory, "refs", "System.Runtime.dll");
            var runtimeEnum = Compile("""
                using System;
                using System.Reflection.Metadata;
                public static class Example
                {
                    public static bool HasRuntimeByteEnum(SignatureTypeCode code)
                    {
                        foreach (var candidate in (ReadOnlySpan<SignatureTypeCode>)[SignatureTypeCode.Byte, SignatureTypeCode.SByte])
                            if (candidate == code) return true;
                        return false;
                    }
                }
                """, runtimeFacade, typeof(System.Reflection.Metadata.SignatureTypeCode).Assembly.Location);
            Check.Throws<InvalidDataException>(() => Inspect(runtimeEnum, new RecordingPolicy()));
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(runtimeEnum, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
                new RecordingPolicy(), [], true, true, System.Reflection.Assembly.Load);

            // Arbitrary pointers, writable spans, and multi-byte enum pointer constructors remain rejected.
            foreach (var badSource in new[]
            {
                "using System; public enum ClassId : byte { A = 0 } public static class Bad { public static unsafe ReadOnlySpan<ClassId> FromPtr(ClassId* p) => new(p, 1); }",
                "using System; public enum ClassId : byte { A = 0 } public static class Bad { public static unsafe Span<ClassId> Writable(ClassId* p) => new(p, 1); }",
                "using System; public enum IntKind : int { A = 0 } public static class Bad { public static unsafe ReadOnlySpan<IntKind> Wide(IntKind* p) => new(p, 1); }",
                "using System; public static class Bad { public static unsafe ReadOnlySpan<sbyte> FromPtr(sbyte* p) => new(p, 1); }"
            })
            {
                var bad = CompileUnsafe(badSource, typeof(object).Assembly.Location);
                Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
                    bad, [], typeof(RuneCLR.IMapScript).Assembly.FullName!, new RecordingPolicy(), [], true, true, System.Reflection.Assembly.Load));
                Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
                    bad, [], typeof(RuneCLR.IMapScript).Assembly.FullName!, new RecordingPolicy(), [], true, true, System.Reflection.Assembly.Load, [], relaxStructuralProofs: true));
            }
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

    private static byte[] CompileUnsafe(string source, params string[] references)
    {
        var result = SourceCompiler.Compile("CompilerLoweringUnsafe", [new("Example.cs", source)], references, allowUnsafe: true);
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
