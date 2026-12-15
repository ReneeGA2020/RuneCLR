using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class InlineArrayCases
{
    private const string Source = """
        using System;
        public static class Example
        {
            static int Sample(int x) => x + 1;
            public static int Read()
            {
                ReadOnlySpan<int> values = [Sample(1), Sample(3), Sample(4)];
                return values[0] + values[1] + values[2];
            }
        }
        """;

    private sealed class Policy(bool deny = false) : IApiAccessPolicy
    {
        internal int Proven;
        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation)
        {
            if (target.TypeName is not ("System.Runtime.CompilerServices.Unsafe" or "System.Runtime.InteropServices.MemoryMarshal"))
                return ApiDecision.Allow;
            if (target.IsProvenInlineArrayAccess && operation == ApiOperation.Reference)
            {
                Proven++;
                if (!deny) return ApiDecision.Allow;
            }
            return ApiDecision.Deny("restricted intrinsic");
        }
    }

    private static byte[] Compile(string extra = "")
    {
        var result = SourceCompiler.Compile("InlineStorage", [new("Example.cs", Source + extra)], [typeof(object).Assembly.Location]);
        Check.Assert(result.Succeeded, string.Join(", ", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }

    private static void Inspect(byte[] bytes, Policy policy, bool verified = true) =>
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(bytes, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
            policy, [], true, true, requested => verified && requested.Name == typeof(object).Assembly.GetName().Name
                ? typeof(object).Assembly : null);

    public static IEnumerable<(string, Action)> Cases()
    {
        yield return ("Checked inline storage requires a verified runtime and policy consent", () =>
        {
            var bytes = Compile();
            var policy = new Policy();
            Inspect(bytes, policy);
            Check.Assert(policy.Proven > 0, "Expected checked inline array calls.");
            var denied = new Policy(true);
            var refusal = Check.Throws<InvalidDataException>(() => Inspect(bytes, denied));
            Check.Assert(denied.Proven > 0 && refusal.Message.Contains("restricted intrinsic"),
                "A host policy must still be able to refuse a proven reference.");
            var unverified = new Policy();
            var missing = Check.Throws<InvalidDataException>(() => Inspect(bytes, unverified, false));
            Check.Assert(unverified.Proven == 0 && missing.Message.Contains("restricted intrinsic"),
                "Missing runtime evidence must leave the intrinsic restricted.");
        });
        yield return ("Inline storage does not authorize a separate intrinsic call", () =>
        {
            foreach (var statement in new[] {
                "System.Runtime.CompilerServices.Unsafe.Add(ref x, 0) = 1;",
                "System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref x, 1);"
            })
            {
                var image = Compile("public class Extra { public void Use(ref int x) { " + statement + " } }");
                var error = Check.Throws<InvalidDataException>(() => Inspect(image, new Policy()));
                Check.Assert(error.Message.Contains("restricted intrinsic"), error.Message);
            }
        });
        yield return ("Inline storage checks the local, each bound, and the immediate use", () =>
        {
            var bytes = Compile();
            using var pe = new PEReader(new MemoryStream(bytes));
            var md = pe.GetMetadataReader();
            var run = md.MethodDefinitions.Select(md.GetMethodDefinition).Single(m => md.GetString(m.Name) == "Read");
            var il = pe.GetMethodBody(run.RelativeVirtualAddress).GetILBytes()!;
            var first = bytes.AsSpan().IndexOf(il);
            Check.Assert(first > 0 && bytes.AsSpan(first + 1).IndexOf(il) < 0, "Expected a unique method body.");
            var sites = Enumerable.Range(0, il.Length - 7).Where(i =>
                il[i] == 0x12 && il[i + 3] == 0x28 && il[i + 7] == 0x2b).ToArray();
            Check.Assert(sites.Length == 4, "Expected three element writes and one conversion.");
            void Reject(int offset, byte change)
            {
                var copy = bytes.ToArray();
                Check.Assert(offset >= 0 && copy[first + offset] != change, "Invalid test mutation.");
                copy[first + offset] = change;
                var error = Check.Throws<InvalidDataException>(() => Inspect(copy, new Policy()));
                Check.Assert(error.Message.Contains("restricted intrinsic"), error.Message);
            }
            Reject(sites[0], 0x11); // value instead of address
            Reject(sites[1] + 2, 0x19); // index equal to capacity
            Reject(sites[2] + 2, 0x15); // negative index
            Reject(sites[3] + 2, 0x1a); // excessive length
            Reject(sites[3] + 8, 0x26); // discard instead of storing the span
            Reject(Array.LastIndexOf(il, (byte)0x4a), 0x25); // duplicate rather than dereference
        });
    }
}
