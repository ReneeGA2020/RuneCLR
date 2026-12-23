using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class ReadonlyLengthCases
{
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Readonly value lengths prove all constructors, defaults and immutable span guards", Constructors);
        yield return ("Readonly length evidence requires the same author image batch", PeerImages);
    }

    private const string ValueSource = """
        using System;
        using System.Numerics;
        public readonly struct Gauge
        {
            private readonly int count;
            public int Count => count;
            public Gauge(ReadOnlySpan<Vector3> values)
            {
                if (values.Length > 4) throw new ArgumentOutOfRangeException(nameof(values));
                count = values.Length;
            }
            public Gauge() { count = 2; }
            public Gauge(int requested) { count = 1; }
            public int Read()
            {
                Span<Vector3> copy = stackalloc Vector3[Count];
                return copy.Length;
            }
        }
        public static class Entry
        {
            public static int Run() => new Gauge(new Vector3[3]).Read() + default(Gauge).Read() + new Gauge().Read();
        }
        """;

    private static readonly Assembly Vectors = typeof(System.Numerics.Vector3).Assembly;
    private static readonly string[] References = [typeof(object).Assembly.Location, Vectors.Location];
    private static readonly IApiAccessPolicy Allow = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
        [new ApiRule("no-author-unsafe", ApiRuleEffect.Exclude, TypeName: "System.Runtime.CompilerServices.Unsafe"),
         new ApiRule("no-author-memorymarshal", ApiRuleEffect.Exclude, TypeName: "System.Runtime.InteropServices.MemoryMarshal")]);
    private static Assembly? Resolve(AssemblyName name) => new[] { typeof(object).Assembly, Vectors }
        .FirstOrDefault(a => a.FullName == name.FullName);
    private static void Validate(byte[] image, IReadOnlyCollection<string>? identities = null, IReadOnlyCollection<ReadOnlyMemory<byte>>? images = null) =>
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, identities ?? [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
            Allow, [], true, false, Resolve, images ?? []);

    internal static byte[] Compile(string name, string source, bool debug = false, string[]? references = null)
    {
        if (!debug)
        {
            var result = SourceCompiler.Compile(name, [new("Value.cs", source)], references ?? References);
            Check.Assert(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
            return result.Assembly!;
        }
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)],
            (references ?? References).Select(p => MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));
        using var stream = new MemoryStream(); var emitted = compilation.Emit(stream);
        Check.Assert(emitted.Success, string.Join("; ", emitted.Diagnostics)); return stream.ToArray();
    }

    private static void Constructors()
    {
        foreach (var debug in new[] { false, true })
        {
            var valid = Compile("ReadonlyLengthValid", ValueSource, debug);
            Validate(valid);
            var context = new AssemblyLoadContext("owned-readonly-length-fixture", isCollectible: true);
            try
            {
                using var stream = new MemoryStream(valid);
                var assembly = context.LoadFromStream(stream);
                Check.Assert((int)assembly.GetType("Entry")!.GetMethod("Run")!.Invoke(null, null)! == 5,
                    "Expected constructed, default and explicit parameterless lengths.");
            }
            finally { context.Unload(); }
        }
        var invalid = new[]
        {
            ValueSource.Replace("readonly struct", "struct"),
            ValueSource.Replace("private readonly int", "public readonly int"),
            ValueSource.Replace("count = 1;", "count = requested;"),
            ValueSource.Replace("count = 1;", "count = -1;"),
            ValueSource.Replace("values.Length > 4", "values.Length > 800"),
            ValueSource.Replace("count = values.Length;", "count = values.Length + 1;"),
            ValueSource.Replace("values.Length > 4", "values.Length > 4 && values.Length < 10"),
            ValueSource.Replace("count = values.Length;", "values = new Vector3[800]; count = values.Length;"),
            ValueSource.Replace("count = values.Length;", "Replace(ref values); count = values.Length;")
                .Replace("public Gauge()", "static void Replace(ref ReadOnlySpan<Vector3> v) { v = new Vector3[800]; } public Gauge()"),
            ValueSource.Replace("Count => count;", "Count => count + 1;"),
            ValueSource.Replace("public Gauge()", "public static ref readonly int Escape(in Gauge value) => ref value.count; public Gauge()"),
            ValueSource.Replace("count = values.Length;", "count = values.Length; Observe(ref this);")
                .Replace("public Gauge()", "static void Observe(ref Gauge value) { } public Gauge()"),
            ValueSource.Replace("Span<Vector3> copy = stackalloc Vector3[Count];", "for (int i = 0; i < Count; ++i) { Span<Vector3> repeated = stackalloc Vector3[Count]; } Span<Vector3> copy = stackalloc Vector3[Count];")
        };
        foreach (var (source, index) in invalid.Select((source, index) => (source, index)))
        {
            var image = Compile("ReadonlyLengthRejected" + index, source);
            _ = Check.Throws<InvalidDataException>(() => Validate(image));
        }
        foreach (var escape in new[]
        {
            "System.Runtime.CompilerServices.Unsafe.SizeOf<Gauge>()",
            "System.Runtime.InteropServices.MemoryMarshal.AsBytes(new Gauge[1].AsSpan()).Length"
        })
        {
            var image = Compile("ReadonlyLengthUnsafe", ValueSource.Replace("public static int Run() =>", "public static int Forbidden() => " + escape + "; public static int Run() =>"));
            _ = Check.Throws<InvalidDataException>(() => Validate(image));
        }
    }

    private static void PeerImages()
    {
        using var directory = new TempDirectory();
        var peer = Compile("ReadonlyLengthPeer", ValueSource[..ValueSource.IndexOf("public static class Entry", StringComparison.Ordinal)]);
        var peerPath = Path.Combine(directory.Path, "ReadonlyLengthPeer.dll"); File.WriteAllBytes(peerPath, peer);
        var consumer = Compile("ReadonlyLengthConsumer", """
            using System;
            using System.Numerics;
            public static class Consumer
            {
                public static int Read(Gauge value)
                {
                    Span<Vector3> copy = stackalloc Vector3[value.Count];
                    return copy.Length;
                }
            }
            """, references: [.. References, peerPath]);
        var identity = ManagedAssemblyInspector.Inspect(peer).AssemblyName;
        Validate(consumer, [identity], [peer]);
        _ = Check.Throws<InvalidDataException>(() => Validate(consumer, [identity]));
        var unbounded = Compile("ReadonlyLengthPeer", ValueSource[..ValueSource.IndexOf("public static class Entry", StringComparison.Ordinal)]
            .Replace("count = 1;", "count = requested;"));
        _ = Check.Throws<InvalidDataException>(() => Validate(consumer, [identity], [unbounded]));
    }
}
