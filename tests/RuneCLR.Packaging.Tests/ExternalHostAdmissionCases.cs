using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class ExternalHostAdmissionCases
{
    private static string Contract => typeof(RuneCLR.IMapScript).Assembly.FullName!;
    private static readonly RuleBasedApiAccessPolicy AllowAll = new(ApiPolicyDefault.Allow, []);

    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Reference denials identify bounded metadata without changing rule reasons", ReferenceDiagnostics);
        yield return ("Trusted host supports scoped readers and bounded stack spans", StackSpans);
        yield return ("Stack spans admit safe non-escaping byref parameters and report method diagnostics", StackSpanSafeByRefParametersAndDiagnostics);
        yield return ("Stack spans admit signed dual bounds, Math.Clamp, non-constant scalar initializers and try-finally outside handlers", StackSpanUgcPatterns);
        yield return ("Wide methods preserve bounds and inspect late parameters", WideMethods);
        yield return ("External public admission accepts method groups, closures and virtual BCL delegates", ManagedDelegates);
        yield return ("External delegate opt-in does not implicitly allow type tokens or reserved assembly names", IndependentOptions);
        yield return ("External default-deny delegate admission needs explicit framework dependencies", DefaultDeny);
        yield return ("External delegate target rules reopen one exact method and deny its sibling with rule diagnostics", TargetRules);
        yield return ("External policy can deny a standard delegate constructor despite the structural exception", ConstructorRules);
        yield return ("External admission rejects native signatures, custom delegates, PInvoke and InternalCall under default allow", NativeAndCustomShapes);
        yield return ("External admission rejects spoofed BCL identity and malformed known delegate constructors", SpoofedAndMalformedConstructors);
        yield return ("External static admission never loads images or runs author initializers or callbacks", MetadataOnly);
        yield return ("External intake and capability checks share an owned image snapshot", OwnedSnapshot);
    }

    private const string ActionSource = """
        namespace Author;
        public static class Entry
        {
            private static void Handler() { }
            public static System.Action Make() => Handler;
        }
        """;

    private static byte[] Compile(string name, string source, string[]? references = null, bool allowUnsafe = false)
    {
        var result = SourceCompiler.Compile(name, [new("Entry.cs", source)],
            references ?? CompilerFixture.ApprovedReferences(), allowUnsafe: allowUnsafe);
        Check.Assert(result.Succeeded, name + ": " + string.Join("; ", result.Diagnostics.Select(item => item.Message)));
        return result.Assembly!;
    }

    private static void Validate(byte[] image, IApiAccessPolicy? policy = null,
        bool allowReflectionTypeTokens = false, bool allowSessionAssemblyNames = false) =>
        GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(image, [], Contract, policy ?? AllowAll,
            allowReflectionTypeTokens, allowSessionAssemblyNames);

    private static void Denied(byte[] image, string reason, IApiAccessPolicy? policy = null)
    {
        var error = Check.Throws<InvalidDataException>(() => Validate(image, policy));
        Check.Assert(error.Message.Contains(reason, StringComparison.OrdinalIgnoreCase),
            "Expected rejection containing '" + reason + "': " + error.Message);
    }

    private static void StackSpans()
    {
        static void Admit(byte[] image) => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
            image, [], Contract, AllowAll, [], true, false, Assembly.Load);

        const string source = """
            using System;
            public readonly ref struct Reader
            {
                private readonly ReadOnlySpan<byte> data;
                public Reader(ReadOnlySpan<byte> data) { this.data = data; }
                public byte At(int n) => data[n];
            }
            public static class C
            {
                public static int Read()
                {
                    Span<byte> data = stackalloc byte[8];
                    data[1] = 7;
                    return new Reader(data).At(1);
                }
            }
            """;
        var image = Compile("StackReader", source);
        Admit(image);
        Admit(Compile("BoundedStack", """
            using System;
            public static class C
            {
                public static int Guard(int n)
                {
                    Span<byte> a = (uint)n <= 256 ? stackalloc byte[n] : new byte[1];
                    return a.Length;
                }
                public static int Mask(int n)
                {
                    Span<int> a = stackalloc int[n & 31];
                    return a.Length;
                }
            }
            """));
        Check.Throws<InvalidDataException>(() => Validate(image, allowReflectionTypeTokens: true));

        void Reject(string body) => Check.Throws<InvalidDataException>(() =>
            Admit(Compile("BadStack", "using System;public static class C { public static int Test(int n) {" + body + "} }")));
        Reject("Span<byte> a = stackalloc byte[4097]; return a.Length;");
        Reject("Span<int> a = stackalloc int[n]; return a[0];");
        Reject("Span<byte> a = n <= 256 ? stackalloc byte[n] : new byte[1]; return a.Length;");
        Reject("Span<byte> a = stackalloc byte[3000]; Span<int> b = stackalloc int[512]; return a.Length + b.Length;");
        Reject("int s=0; for(int i=0;i<n;i++){Span<byte> a=stackalloc byte[32]; s+=a[0];} return s;");
        var field = Compile("RefField", "public ref struct C { public ref int Value; }");
        Check.Throws<InvalidDataException>(() => Admit(field));

        // Alter the count after allocation while retaining the same BCL constructor.
        var wrongLength = (byte[])image.Clone();
        var site = wrongLength.AsSpan().IndexOf(new byte[] { 0x1e, 0xe0, 0xfe, 0x0f, 0x1e, 0x73 });
        Check.Assert(site >= 0, "Expected a byte span allocation.");
        wrongLength[site + 4] = 0x1d;
        Check.Throws<InvalidDataException>(() => Admit(wrongLength));
    }

    private static void StackSpanSafeByRefParametersAndDiagnostics()
    {
        Assembly? Resolve(AssemblyName name) =>
            AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(
                a => string.Equals(a.FullName, name.FullName, StringComparison.Ordinal))
            ?? (name.Name is "System.Runtime" or "System.Private.CoreLib" ? typeof(object).Assembly : null);

        void Admit(byte[] bytes) => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
            bytes, [], Contract, AllowAll, [], allowReflectionTypeTokens: true, allowSessionAssemblyNames: false,
            resolveVerifiedRuntime: Resolve);

        var allowed = Compile("SafeStackByRef", """
            using System;
            using System.Collections.Generic;
            namespace Author;
            public enum Mode { A, B }
            public struct Pair { public int X; public float Y; }
            public sealed class Box { public int Value; }
            public static class TabletLike
            {
                public static bool Lit(int i, out int touches, ref int counter, in int limit,
                    out bool ok, out byte b, out char ch, out short s, out long l, out float f, out double d)
                {
                    Span<int> counts = stackalloc int[12];
                    counts.Clear();
                    counts[i & 7] = limit;
                    touches = counts[0];
                    counter += touches;
                    ok = touches >= 0;
                    b = 1; ch = 'x'; s = 2; l = 3L; f = 1.5f; d = 2.5;
                    return ok;
                }

                public static int EnumsStructsAndRefs(out Mode mode, ref Mode modeRef, in Mode modeIn,
                    out DayOfWeek day, out Pair pair, ref Pair pairRef, in Pair pairIn,
                    out DateTime when, out decimal dec, out int? maybe,
                    out string text, ref string textRef, out object obj, out int[] arr, out Box box, ref List<int> list)
                {
                    Span<long> longs = stackalloc long[] { 1L, 2L };
                    Span<double> doubles = stackalloc double[] { 1.5, 2.5 };
                    mode = Mode.A; modeRef = Mode.B; day = DayOfWeek.Monday;
                    pair = new Pair { X = (int)longs[0], Y = (float)doubles[1] };
                    pairRef = pairIn;
                    when = DateTime.UnixEpoch; dec = 1m; maybe = 42;
                    text = "ok"; textRef = text; obj = text; arr = [1]; box = new Box { Value = 1 }; list = [1];
                    return modeIn == Mode.A ? pair.X : 0;
                }
            }
            """);
        Admit(allowed);

        void RejectWithMethod(string assemblyName, string typeName, string methodName, string source, string expectedMessage)
        {
            var bytes = Compile(assemblyName, source);
            var error = Check.Throws<InvalidDataException>(() => Admit(bytes));
            Check.Assert(error.Message.Contains(expectedMessage, StringComparison.Ordinal), error.Message);
            Check.Assert(error.Message.Contains($"[source={assemblyName} type={typeName} method={methodName} methodDef=0x", StringComparison.Ordinal), error.Message);
            var prefix = "Capability profile 'managed-il-gameplay-v1': ";
            Check.Assert(error.Message.IndexOf(prefix, StringComparison.Ordinal) == error.Message.LastIndexOf(prefix, StringComparison.Ordinal),
                "Duplicate profile prefix: " + error.Message);
        }

        RejectWithMethod("EscapeOutSpan", "Author.Bad", "OutSpan", """
            using System;
            namespace Author;
            public static class Bad
            {
                public static void OutSpan(out Span<int> s) { Span<int> local = stackalloc int[4]; s = default; _ = local.Length; }
            }
            """, "Unsupported localloc lifetime");

        RejectWithMethod("EscapeRefSpan", "Author.Bad", "RefSpan", """
            using System;
            namespace Author;
            public static class Bad
            {
                public static void RefSpan(ref Span<byte> s) { Span<byte> local = stackalloc byte[4]; s = default; _ = local.Length; }
            }
            """, "Unsupported localloc lifetime");

        RejectWithMethod("EscapeInRoSpan", "Author.Bad", "InSpan", """
            using System;
            namespace Author;
            public static class Bad
            {
                public static int InSpan(in ReadOnlySpan<byte> s) { Span<byte> local = stackalloc byte[4]; return local.Length + s.Length; }
            }
            """, "Unsupported localloc lifetime");

        RejectWithMethod("EscapeRefStruct", "Author.Bad", "RefAuthorStruct", """
            using System;
            namespace Author;
            public ref struct Holder { public Span<byte> Data; }
            public static class Bad
            {
                public static void RefAuthorStruct(ref Holder h) { Span<byte> local = stackalloc byte[4]; h = default; _ = local.Length; }
            }
            """, "Unsupported localloc lifetime");

        RejectWithMethod("EscapeGenericByRef", "Author.Bad", "GenericOut", """
            using System;
            namespace Author;
            public static class Bad
            {
                public static int GenericOut<T>(out T value) { Span<byte> local = stackalloc byte[4]; value = default!; return local.Length; }
            }
            """, "Unsupported localloc lifetime");

        RejectWithMethod("OverBudgetDiag", "Author.Oversize", "TooBig", """
            using System;
            namespace Author;
            public static class Oversize
            {
                public static int TooBig() { Span<byte> a = stackalloc byte[4097]; return a.Length; }
            }
            """, "byte budget");

        var refField = Compile("RefFieldDiag", "namespace Author; public ref struct BadHolder { public ref int Value; }");
        var refFieldError = Check.Throws<InvalidDataException>(() => Admit(refField));
        Check.Assert(refFieldError.Message.Contains("[source=RefFieldDiag type=Author.BadHolder typeDef=0x", StringComparison.Ordinal),
            refFieldError.Message);
    }

    private static void StackSpanUgcPatterns()
    {
        var vectors = typeof(System.Numerics.Vector3).Assembly;
        var core = typeof(object).Assembly;
        var vectorRefs = new[] { core.Location, vectors.Location }.Distinct().ToArray();
        Assembly? Resolve(AssemblyName name) =>
            AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(
                a => string.Equals(a.FullName, name.FullName, StringComparison.Ordinal))
            ?? (string.Equals(name.FullName, vectors.FullName, StringComparison.Ordinal) ? vectors : null)
            ?? (string.Equals(name.FullName, typeof(System.Drawing.RectangleF).Assembly.FullName, StringComparison.Ordinal) ? typeof(System.Drawing.RectangleF).Assembly : null)
            ?? (name.Name == "System.Private.CoreLib" ? core : name.Name?.StartsWith("System.", StringComparison.Ordinal) == true ? Assembly.Load(name) : null);

        void Admit(byte[] bytes) => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
            bytes, [], Contract, AllowAll, [], allowReflectionTypeTokens: true, allowSessionAssemblyNames: false,
            resolveVerifiedRuntime: Resolve);

        var valid = Compile("UgcStackPatterns", """
            using System;
            namespace Author;
            public static class Patterns
            {
                public static int GuardGeLe(int n)
                {
                    Span<byte> a = n >= 0 && n <= 256 ? stackalloc byte[n] : new byte[1];
                    return a.Length;
                }
                public static int GuardGtLt(int n)
                {
                    Span<int> a = n > 0 && n < 64 ? stackalloc int[n] : new int[1];
                    return a.Length;
                }
                public static int GuardReversed(int n)
                {
                    Span<byte> a = n <= 128 && n >= 0 ? stackalloc byte[n] : new byte[1];
                    return a.Length;
                }
                public static int GuardIf(int n)
                {
                    if (n >= 0 && n <= 128)
                    {
                        Span<byte> a = stackalloc byte[n];
                        return a.Length;
                    }
                    return 0;
                }
                public static int GuardClamp(int n)
                {
                    Span<int> a = stackalloc int[Math.Clamp(n, 0, 32)];
                    return a.Length;
                }
                public static int NonConstInt(int x, int y)
                {
                    Span<int> a = stackalloc int[] { 0, x, y + 1, x * y };
                    ReadOnlySpan<int> b = stackalloc int[] { x, y };
                    return a[2] + b[0];
                }
                public static long NonConstLong(long x, long y)
                {
                    Span<long> a = stackalloc long[] { 0L, x, y + 1L };
                    return a[2];
                }
                public static double NonConstDouble(double x, double y)
                {
                    Span<double> a = stackalloc double[] { 0.0, x, y + 1.0, x * y };
                    return a[2];
                }
                public static int NonConstSmall(byte bx, byte by, short sx, short sy)
                {
                    Span<byte> a = stackalloc byte[] { 1, bx, by };
                    Span<short> b = stackalloc short[] { 1, sx, sy };
                    return a[1] + b[1];
                }
            }
            """, vectorRefs);
        Admit(valid);

        void Reject(string name, string body, string expected)
        {
            var bytes = Compile(name, "using System; using System.Numerics; namespace Author; public static class Bad { " + body + " }", vectorRefs);
            var error = Check.Throws<InvalidDataException>(() => Admit(bytes));
            Check.Assert(error.Message.Contains(expected, StringComparison.OrdinalIgnoreCase), error.Message);
        }

        Reject("NegLowerBound", "public static int F(int n) { Span<byte> a = n >= -1 && n <= 256 ? stackalloc byte[n] : new byte[1]; return a.Length; }", "Unbounded");
        Reject("OverBudgetDual", "public static int F(int n) { Span<byte> a = n >= 0 && n <= 4097 ? stackalloc byte[n] : new byte[1]; return a.Length; }", "budget");
        Reject("NegClampMin", "public static int F(int n) { Span<int> a = stackalloc int[Math.Clamp(n, -1, 32)]; return a.Length; }", "Unbounded");
        Reject("OverBudgetClamp", "public static int F(int n) { Span<int> a = stackalloc int[Math.Clamp(n, 0, 2000)]; return a.Length; }", "budget");
        Reject("BranchInIntInit", "public static int F(int x, int y) { Span<int> a = stackalloc int[] { x, y > 0 ? x : 0 }; return a[1]; }", "initializer");

        bool verifiedAbi = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()
            ? System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            : OperatingSystem.IsMacOS()
                ? System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is
                    System.Runtime.InteropServices.Architecture.Arm64 or System.Runtime.InteropServices.Architecture.X64
                : (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) &&
                  System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64;
        if (verifiedAbi)
        {
            var withTryFinally = Compile("ValueStackWithTryFinally", """
                using System;
                using System.Numerics;
                namespace Author;
                public static class WithEh
                {
                    public static float Run(int n)
                    {
                        int touched = 0;
                        Span<Vector3> a = stackalloc Vector3[2];
                        try
                        {
                            a[0] = new Vector3(1f, 2f, 3f);
                            Span<Vector3> b = stackalloc Vector3[2];
                            Vector3 v = a[0];
                            b[1] = v;
                            Vector3 r = b[1];
                            return r.X + touched;
                        }
                        finally
                        {
                            touched = n;
                        }
                    }
                }
                """, vectorRefs);
            Admit(withTryFinally);

            Reject("ValueStackInLoopWithTry", """
                public static float Run(int n)
                {
                    float r = 0f;
                    try
                    {
                        for (int i = 0; i < n; i++)
                        {
                            Span<Vector3> a = stackalloc Vector3[2];
                            r += a.Length;
                        }
                        return r;
                    }
                    finally { r += 1f; }
                }
                """, "handler localloc");
        }

        // Private readonly array field length on a sealed nested-private type whose every
        // construction supplies a constant bounded array length (e.g. DescriptionLayout).
        var privateReadonlyArrayOk = Compile("PrivateReadonlyArrayOk", """
            using System;
            namespace Author;
            public static class HostView
            {
                public static float Measure()
                {
                    var rows = new int[4];
                    var layout = new Layout(rows);
                    return layout.Run();
                }

                private sealed class Layout
                {
                    private readonly int[] rows;
                    public Layout(int[] rows) { this.rows = rows; }
                    public float Run()
                    {
                        Span<float> heights = stackalloc float[this.rows.Length];
                        for (int i = 0; i < heights.Length; i++) heights[i] = i;
                        return heights.Length;
                    }
                }
            }
            """);
        Admit(privateReadonlyArrayOk);

        // Reject when the constructor is called with an unbounded array parameter or exceeds budget.
        var privateReadonlyArrayUnbounded = Compile("PrivateReadonlyArrayUnbounded", """
            using System;
            namespace Author;
            public static class HostView
            {
                public static float Measure(int[] rows) => new Layout(rows).Run();

                private sealed class Layout
                {
                    private readonly int[] rows;
                    public Layout(int[] rows) { this.rows = rows; }
                    public float Run()
                    {
                        Span<float> heights = stackalloc float[this.rows.Length];
                        return heights.Length;
                    }
                }
            }
            """);
        Check.Throws<InvalidDataException>(() => Admit(privateReadonlyArrayUnbounded));

        var privateReadonlyArrayTooBig = Compile("PrivateReadonlyArrayTooBig", """
            using System;
            namespace Author;
            public static class HostView
            {
                public static float Measure() => new Layout(new int[1025]).Run();

                private sealed class Layout
                {
                    private readonly int[] rows;
                    public Layout(int[] rows) { this.rows = rows; }
                    public float Run()
                    {
                        Span<float> heights = stackalloc float[this.rows.Length];
                        return heights.Length;
                    }
                }
            }
            """);
        Check.Throws<InvalidDataException>(() => Admit(privateReadonlyArrayTooBig));

        // Static readonly array fields initialized in .cctor (both stelem.ref and InitializeArray).
        var staticReadonlyArrayOk = Compile("StaticReadonlyArrayOk", """
            using System;
            namespace Author;
            public static class Tables
            {
                private static readonly string[] QualityColumns = ["white", "green", "blue", "purple", "orange"];
                public static readonly int[] AffixKinds = [1, 2, 3, 4, 5, 6, 7, 8];
                public static int Roll(bool high)
                {
                    Span<double> weights = stackalloc double[QualityColumns.Length];
                    Span<int> candidates = stackalloc int[AffixKinds.Length];
                    int half = high ? 13 : 4;
                    Span<float> sweep = stackalloc float[2 * half + 1];
                    return weights.Length + candidates.Length + sweep.Length;
                }
            }
            """);
        Admit(staticReadonlyArrayOk);

        // Mutable static array (not readonly) must still be rejected.
        var mutableStaticArray = Compile("MutableStaticArray", """
            using System;
            namespace Author;
            public static class Tables
            {
                public static int[] Mutable = [1, 2, 3, 4];
                public static int Roll()
                {
                    Span<int> buf = stackalloc int[Mutable.Length];
                    return buf.Length;
                }
            }
            """);
        Check.Throws<InvalidDataException>(() => Admit(mutableStaticArray));

        // Multi-dimensional array of standard delegate must not crash delegate collection.
        var multiDimDelegateArray = Compile("MultiDimDelegateArray", """
            using System;
            namespace Author;
            public static class Grid
            {
                public static Action[,] Create() => new Action[2, 2];
            }
            """);
        Admit(multiDimDelegateArray);

        // Verified value stack span: ternary index, ternary value with conv.r4,
        // runtime value method call, and non-escaping same-assembly helper.
        var valueSpanPatternsOk = ReadonlyLengthCases.Compile("ValueSpanPatternsOk", """
            using System;
            using System.Numerics;
            namespace Author;
            public struct DropPlan { public int Id; public float Weight; }
            public static class ValueSpanPatterns
            {
                public static int Run(bool alt)
                {
                    Span<DropPlan> drops = stackalloc DropPlan[8];
                    drops[0] = default;
                    int n = alt ? 3 : 2;
                    Fill(drops, n);
                    int sum = Read(drops, n);
                    Span<Vector2> pts = stackalloc Vector2[4];
                    for (int i = 0; i < pts.Length; i++)
                        pts[i] = i > 0 ? Vector2.Normalize(new Vector2(i / 3f, 1f)) : Vector2.Zero;
                    int idx = alt ? 0 : 1;
                    float lenSq = pts[idx < 0 ? 0 : idx].LengthSquared();
                    return sum + (lenSq > 0 ? 1 : 0);
                }
                private static void Fill(Span<DropPlan> dst, int count)
                {
                    for (int i = 0; i < count; i++) dst[i] = new DropPlan { Id = i, Weight = i * 1.5f };
                }
                private static int Read(ReadOnlySpan<DropPlan> src, int count)
                {
                    int total = 0;
                    for (int i = 0; i < count; i++) total += src[i].Id;
                    return total;
                }
            }
            """);
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(valueSpanPatternsOk, [], Contract, AllowAll, [], true, false, name => name.Name?.StartsWith("System.", StringComparison.Ordinal) == true ? Assembly.Load(name) : null);

        // Escaping value stack span via a Span-returning callee must still be rejected.
        var valueSpanEscape = Compile("ValueSpanEscape", """
            using System;
            namespace Author;
            public struct DropPlan { public int Id; }
            public static class Escape
            {
                public static int Bad()
                {
                    Span<DropPlan> drops = stackalloc DropPlan[4];
                    var leaked = Forward(drops);
                    return leaked.Length;
                }
                private static Span<DropPlan> Forward(Span<DropPlan> s) => s;
            }
            """);
        Check.Throws<InvalidDataException>(() => Admit(valueSpanEscape));

        // Roslyn InlineArray collection expression with indexed ToString() and Nullable<OwnedStruct>.
        var tupleSliceOk = ReadonlyLengthCases.Compile("TupleSliceOk", """
            using System;
            namespace Author;
            public struct Vertex { public float X; public float Y; public Vertex(float x, float y) { X = x; Y = y; } }
            public static class TupleAndSlice
            {
                public static float Run(float left, float right)
                {
                    ReadOnlySpan<(float, float, float, float)> cols = stackalloc (float, float, float, float)[]
                    {
                        (0f, left, left, 1f),
                        (left - 1f, 1f, left + 2f, 2f),
                        (left, right, right - left, 3f),
                    };
                    float sum = cols.Length;
                    foreach (var c in cols) sum += c.Item1 + c.Item4;

                    Span<Vertex> verts = stackalloc Vertex[8];
                    verts.Clear();
                    verts[0] = new Vertex(sum, 1f);
                    var sub = verts.Slice(0, 2);
                    return sub[0].X;
                }
            }
            """);
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(tupleSliceOk, [], Contract, AllowAll, [], true, false,
            name => name.Name?.StartsWith("System.", StringComparison.Ordinal) == true ? Assembly.Load(name) : null);

        var sliceEscapeBad = ReadonlyLengthCases.Compile("SliceEscapeBad", """
            using System;
            namespace Author;
            public struct Vertex { public float X; public float Y; public Vertex(float x, float y) { X = x; Y = y; } }
            public static class BadSlice
            {
                public static float Run()
                {
                    Span<Vertex> verts = stackalloc Vertex[4];
                    verts[0] = new Vertex(1f, 2f);
                    return Leak(verts.Slice(0, 2))[0].X;
                }
                private static Span<Vertex> Leak(Span<Vertex> s) => s;
            }
            """);
        Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(sliceEscapeBad, [], Contract, AllowAll, [], true, false,
            name => name.Name?.StartsWith("System.", StringComparison.Ordinal) == true ? Assembly.Load(name) : null));

        var inlinePatternsOk = Compile("InlinePatternsOk", """
            using System;
            namespace Author;
            public readonly struct GearPiece { public int Element { get; init; } }
            public static class InlinePatterns
            {
                public static string Run(GearPiece? armor, GearPiece? jewel, int weapon)
                {
                    ReadOnlySpan<int> elems = [armor?.Element ?? -1, jewel?.Element ?? -1, weapon];
                    string s = "";
                    for (int i = 0; i < elems.Length; i++)
                        s += elems[i].ToString();
                    return s;
                }
            }
            """);
        void AdmitWith(byte[] bytes, IApiAccessPolicy policy) => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
            bytes, [], Contract, policy, [], allowReflectionTypeTokens: true, allowSessionAssemblyNames: false,
            resolveVerifiedRuntime: Resolve);

        AdmitWith(inlinePatternsOk, new ProvenInlineOnlyPolicy());

        // [GeneratedRegex] AppContext.GetData("REGEX_DEFAULT_MATCH_TIMEOUT") proof (positive & negative).
        var regexTimeoutOk = Compile("RegexTimeoutOk", """
            using System;
            namespace Author;
            public static class RegexHelper
            {
                public static object? Read() => AppContext.GetData("REGEX_DEFAULT_MATCH_TIMEOUT");
            }
            """);
        AdmitWith(regexTimeoutOk, new ProvenCompilerApiPolicy());

        var regexTimeoutBad = Compile("RegexTimeoutBad", """
            using System;
            namespace Author;
            public static class RegexHelper
            {
                public static object? Read() => AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY");
            }
            """);
        Check.Throws<InvalidDataException>(() => AdmitWith(regexTimeoutBad, new ProvenCompilerApiPolicy()));

        // Own-assembly AssemblyMetadataAttribute read proof (positive & negative).
        var ownMetaOk = Compile("OwnMetaOk", """
            using System.Reflection;
            namespace Author;
            public static class VersionInfo
            {
                public static int Count()
                {
                    int n = 0;
                    foreach (var _ in typeof(VersionInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()) n++;
                    return n;
                }
            }
            """);
        AdmitWith(ownMetaOk, new ProvenCompilerApiPolicy());

        var foreignMetaBad = Compile("ForeignMetaBad", """
            using System.Reflection;
            namespace Author;
            public static class VersionInfo
            {
                public static int Count()
                {
                    int n = 0;
                    foreach (var _ in typeof(object).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()) n++;
                    return n;
                }
            }
            """);
        Check.Throws<InvalidDataException>(() => AdmitWith(foreignMetaBad, new ProvenCompilerApiPolicy()));

        // 6. Relaxed structural proof mode: downgrades unbounded stackalloc & closed-static receiver proofs
        //    to warning callbacks while keeping API denials (File, direct Unsafe) strictly enforced.
        var unboundedStack = Compile("RelaxedUnboundedStack", """
            using System;
            namespace Author;
            public static class Unbounded
            {
                public static double Run(int n)
                {
                    Span<double> buf = stackalloc double[n];
                    buf[0] = 1.0;
                    return buf[0];
                }
            }
            """);
        Check.Throws<InvalidDataException>(() => Admit(unboundedStack));
        var relaxedWarnings = new List<string>();
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(unboundedStack, [], Contract, AllowAll, [],
            true, false, Resolve, [], relaxStructuralProofs: true, onRelaxedProof: relaxedWarnings.Add);
        Check.Assert(relaxedWarnings.Any(w => w.Contains("stackalloc", StringComparison.Ordinal)),
            "Expected relaxed-proof warning for unbounded stackalloc.");

        var directUnsafe = Compile("RelaxedDirectUnsafe", """
            using System.Runtime.CompilerServices;
            namespace Author;
            public static class BadUnsafe
            {
                public static int Run(int x) => Unsafe.As<int, int>(ref x);
            }
            """);
        Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
            directUnsafe, [], Contract, new ProvenInlineOnlyPolicy(), [], true, false, Resolve, [], relaxStructuralProofs: true));

        var directFile = Compile("RelaxedDirectFile", """
            using System.IO;
            namespace Author;
            public static class BadFile
            {
                public static bool Run(string p) => File.Exists(p);
            }
            """);
        var noFilePolicy = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new ApiRule("no-file", ApiRuleEffect.Exclude, TypeName: "System.IO.File")]);
        Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
            directFile, [], Contract, noFilePolicy, [], true, false, Resolve, [], relaxStructuralProofs: true));

        // Own-assembly GetTypes() proof: admit typeof(OwnType).Assembly.GetTypes(), reject foreign/parameter/mixed.
        var ownGetTypes = Compile("OwnAssemblyGetTypes", """
            using System;
            namespace Author;
            public class Box<T> {}
            public static class Entry
            {
                public static int Run() => typeof(Entry).Assembly.GetTypes().Length + typeof(Box<int>).Assembly.GetTypes().Length;
            }
            """);
        var compilerPolicy = new ProvenCompilerApiPolicy();
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
            ownGetTypes, [], Contract, compilerPolicy, [], true, false, Resolve, []);
        foreach (var badBody in new[]
        {
            "public static Type[] Run() => typeof(object).Assembly.GetTypes();",
            "public static Type[] Run(Type t) => t.Assembly.GetTypes();",
            "public static Type[] Run(System.Reflection.Assembly a) => a.GetTypes();",
            "public static Type[] Run() => typeof(Entry).Assembly.GetTypes(); public static Type[] Bad(Type t) => t.Assembly.GetTypes();",
            "public static Type[] Run(bool b) => (b ? typeof(Entry).Assembly : typeof(object).Assembly).GetTypes();"
        })
        {
            var badImg = Compile("BadAssemblyGetTypes",
                "using System; namespace Author; public static class Entry { " + badBody + " }");
            Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
                badImg, [], Contract, compilerPolicy, [], true, false, Resolve, []));
        }
    }

    private sealed class ProvenInlineOnlyPolicy : IApiAccessPolicy
    {
        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation) =>
            target.TypeName is "System.Runtime.CompilerServices.Unsafe" or "System.Runtime.InteropServices.MemoryMarshal"
                ? (target.IsProvenInlineArrayAccess ? ApiDecision.Allow : ApiDecision.Deny("unproven inline"))
                : ApiDecision.Allow;
    }

    private sealed class ProvenCompilerApiPolicy : IApiAccessPolicy
    {
        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation) =>
            target.TypeName == "System.AppContext"
                ? (target.IsProvenGeneratedRegexTimeoutRead ? ApiDecision.Allow : ApiDecision.Deny("unproven appcontext"))
                : target.TypeName == "System.Reflection.CustomAttributeExtensions"
                ? (target.IsProvenOwnAssemblyMetadataRead ? ApiDecision.Allow : ApiDecision.Deny("unproven metadata"))
                : target.TypeName == "System.Reflection.Assembly" && target.MemberName == "GetTypes"
                ? (target.IsProvenOwnAssemblyTypeEnumeration ? ApiDecision.Allow : ApiDecision.Deny("unproven own assembly gettypes"))
                : ApiDecision.Allow;
    }

    private static void WideMethods()
    {
        var fields = string.Join(",", Enumerable.Range(0, 200).Select(i => $"Cell V{i}"));
        var bytes = Compile("WideRecord", $"public record struct Cell(int X); public record Data({fields});");
        using var pe = new PEReader(new MemoryStream(bytes));
        var metadata = pe.GetMetadataReader();
        var wide = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition)
            .Single(m => metadata.StringComparer.Equals(m.Name, "Deconstruct") && metadata.GetBlobReader(m.Signature).Length > 512);
        Validate(bytes, allowReflectionTypeTokens: true);
        var parameters = string.Join(",", Enumerable.Range(0, 200).Select(i => $"ref Cell p{i}"));
        Denied(Compile("WideNative", $"public struct Cell {{}} public class C {{ public void F({parameters}, System.IntPtr bad) {{}} }}"),
            "IntPtr");

        // Preserve the blob length. A shortened declared count leaves a trailing
        // parameter, and an oversized compressed count must fail before allocation.
        var start = pe.PEHeaders.MetadataStartOffset + metadata.GetHeapMetadataOffset(HeapIndex.Blob)
            + MetadataTokens.GetHeapOffset(wide.Signature);
        Check.Assert((bytes[start] & 0xc0) == 0x80 && bytes[start + 2] == 0x20, "expected instance method and two-byte blob size");
        var trailing = (byte[])bytes.Clone();
        trailing[start + 4]--;
        var trailingError = Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithApiPolicy(trailing, [], Contract, AllowAll, allowReflectionTypeTokens: true));
        Check.Assert(trailingError.ToString().Contains("trailing", StringComparison.OrdinalIgnoreCase), trailingError.ToString());
        var count = (byte[])bytes.Clone();
        count.AsSpan(start + 3, 4).Fill(0xff);
        count[start + 3] = 0xdf;
        var countError = Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithApiPolicy(count, [], Contract, AllowAll, allowReflectionTypeTokens: true));
        Check.Assert(countError.ToString().Contains("Signature count", StringComparison.OrdinalIgnoreCase), countError.ToString());
    }

    private static void ManagedDelegates()
    {
        var image = Compile("ExternalManagedDelegates", """
            namespace Author;
            public class Entry
            {
                public static System.Action Static() => new System.Action(Handler);
                private static void Handler() { }
                public System.Action Instance() => new System.Action(Run);
                public virtual void Run() { }
                public System.Action<int> Generic() => new System.Action<int>(Consume);
                public void Consume(int value) { }
                public static System.Func<string, int> Convert() => new System.Func<string, int>(Length);
                private static int Length(string value) => value.Length;
                public static System.Action Closure(int value) => () => ConsumeStatic(value);
                private static void ConsumeStatic(int value) { }
                public static System.EventHandler Event() => new System.EventHandler(OnEvent);
                private static void OnEvent(object sender, System.EventArgs args) { }
            }
            """);
        Validate(image);
        var identity = ManagedAssemblyInspector.Inspect(image).AssemblyName;
        var strict = Check.Throws<InvalidDataException>(() =>
            GameplayCapabilityPolicy.ValidateWithApiPolicy(image, [identity], Contract, AllowAll));
        Check.Assert(strict.Message.Contains("IntPtr", StringComparison.Ordinal),
            "The existing policy entry must retain its native-int rejection.");
        Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.Validate(image, [identity], Contract));
    }

    private static void IndependentOptions()
    {
        var typeToken = Compile("ExternalTypeToken", """
            namespace Author;
            public static class Entry { public static object Token() => typeof(Entry); }
            """);
        Denied(typeToken, "ldtoken");
        Validate(typeToken, allowReflectionTypeTokens: true);
        var reserved = Compile("RuneCLR.ExternalName", ActionSource);
        Denied(reserved, "spoofs");
        Validate(reserved, allowSessionAssemblyNames: true);
    }

    private static void DefaultDeny()
    {
        var image = Compile("ExternalDefaultDeny", ActionSource);
        Denied(image, "configured default", new RuleBasedApiAccessPolicy(ApiPolicyDefault.Deny, []));
        Validate(image, new RuleBasedApiAccessPolicy(ApiPolicyDefault.Deny,
            [new("framework", ApiRuleEffect.Include, AssemblyName: "System.Runtime")]));
    }

    private static void WithHostApi(Action<string[]> run)
    {
        using var directory = new TempDirectory();
        var api = Compile("ExternalHostApi", """
            namespace Host.Api;
            public static class Events
            {
                public static int Calls;
                public static void Allowed() { Calls++; }
                public static void Sibling() { Calls += 100; }
            }
            """);
        var path = Path.Combine(directory.Path, "ExternalHostApi.dll");
        File.WriteAllBytes(path, api);
        run(CompilerFixture.ApprovedReferences().Append(path).ToArray());
    }

    private sealed class RejectHostReference(ApiTargetKind kind) : IApiAccessPolicy
    {
        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation) =>
            operation == ApiOperation.Reference && target.Kind == kind && target.TypeName == "Host.Api.Events"
                ? ApiDecision.Deny("Host reference rejected.")
                : ApiDecision.Allow;
    }

    private static void ReferenceDiagnostics()
    {
        WithHostApi(references =>
        {
            var image = Compile("ReferenceProbe", """
                public static class Entry
                {
                    public static int Run() { Host.Api.Events.Sibling(); return Host.Api.Events.Calls; }
                }
                """, references);
            string Reject(byte[] bytes, ApiTargetKind kind)
            {
                var policy = new RejectHostReference(kind);
                var message = Check.Throws<InvalidDataException>(() => Validate(bytes, policy)).Message;
                Check.Assert(message.Contains("Host reference rejected.")
                    && message.Contains($"source=ReferenceProbe reference={kind} target=ExternalHostApi")
                    && message.Length <= 2048 && !message.Any(char.IsControl), message);
                return message;
            }
            Check.Assert(Reject(image, ApiTargetKind.Type).Contains("type=Host.Api.Events]"), "type");
            Check.Assert(Reject(image, ApiTargetKind.Method).Contains("type=Host.Api.Events member=Sibling]"), "method");
            Check.Assert(Reject(image, ApiTargetKind.Field).Contains("type=Host.Api.Events member=Calls]"), "field");
            var offset = image.AsSpan().IndexOf("Sibling\0"u8);
            Check.Assert(offset >= 0, "method metadata");
            "A\r\nB] C"u8.CopyTo(image.AsSpan(offset));
            Check.Assert(Reject(image, ApiTargetKind.Method).Contains(@"member=A\u000D\u000AB\u005D\u0020C]"), "escaped");
            "C:/file"u8.CopyTo(image.AsSpan(offset));
            Check.Assert(Reject(image, ApiTargetKind.Method).Contains("member=<redacted>]"), "path");
        });
    }

    private static void TargetRules()
    {
        WithHostApi(references =>
        {
            var allowed = Compile("ExternalAllowed", """
                namespace Author;
                public static class Entry { public static System.Action Make() => Host.Api.Events.Allowed; }
                """, references);
            var sibling = Compile("ExternalSibling", """
                namespace Author;
                public static class Entry { public static System.Action Make() => Host.Api.Events.Sibling; }
                """, references);
            foreach (var defaultDecision in new[] { ApiPolicyDefault.Allow, ApiPolicyDefault.Deny })
            {
                ApiRule[] rules =
                [
                    new("framework", ApiRuleEffect.Include, AssemblyName: "System.Runtime"),
                    new("deny-host-type", ApiRuleEffect.Exclude, AssemblyName: "ExternalHostApi", TypeName: "Host.Api.Events"),
                    new("include-handler", ApiRuleEffect.Include, AssemblyName: "ExternalHostApi", TypeName: "Host.Api.Events",
                        MemberKind: ApiTargetKind.Method, MemberName: "Allowed",
                        Signature: new("System.Void", [], 0, false))
                ];
                var policy = new RuleBasedApiAccessPolicy(defaultDecision, rules);
                Validate(allowed, policy);
                Denied(sibling, "deny-host-type", policy);
                Denied(allowed, "deny-allowed", new RuleBasedApiAccessPolicy(defaultDecision,
                    rules.Append(new("deny-allowed", ApiRuleEffect.Exclude,
                        AssemblyName: "ExternalHostApi", TypeName: "Host.Api.Events",
                        MemberKind: ApiTargetKind.Method, MemberName: "Allowed",
                        Signature: new("System.Void", [], 0, false)))));
            }
        });
    }

    private static void ConstructorRules()
    {
        var image = Compile("ExternalCtorPolicy", ActionSource);
        var deny = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
        [new("deny-action-ctor", ApiRuleEffect.Exclude, TypeName: "System.Action", MemberKind: ApiTargetKind.Method,
            MemberName: ".ctor", Signature: new("System.Void", ["System.Object", "System.IntPtr"], 0, true))]);
        Denied(image, "deny-action-ctor", deny);
    }

    private static void NativeAndCustomShapes()
    {
        string[] sources =
        [
            "public static class Entry { public static System.IntPtr Echo(System.IntPtr value) => value; }",
            "public static class Entry { public static System.UIntPtr Value; }",
            "public static class Entry { public static unsafe void* Echo(void* value) => value; }",
            "public static class Entry { public static unsafe delegate*<void> Pointer; }",
            "public delegate void Custom(); public static class Entry { public static Custom Make() => Target; static void Target() {} }",
            "public class Fake { public Fake(object target, System.IntPtr pointer) {} }",
            "public static class Entry { public static System.Action<System.IntPtr> Value; }"
        ];
        foreach (var source in sources)
            Check.Throws<InvalidDataException>(() => Validate(Compile("ExternalUnsafeShape", source, allowUnsafe: true)));

        // CoreLib contains the real interop attributes; the tiny reference fixture does not.
        string[] references = [typeof(object).Assembly.Location];
        var pinvoke = Compile("ExternalPInvoke", """
            public static class Entry
            {
                [System.Runtime.InteropServices.DllImport("must-never-be-loaded")]
                public static extern int Native();
            }
            """, references);
        Denied(pinvoke, "P/Invoke");
        var internalCall = Compile("ExternalInternalCall", """
            public static class Entry
            {
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
                public static extern int Native();
            }
            """, references);
        Denied(internalCall, "InternalCall");
    }

    private static void SpoofedAndMalformedConstructors()
    {
        var image = Compile("ExternalMalformedCtor", ActionSource);
        Validate(image);
        using var pe = new PEReader(new MemoryStream(image, writable: false));
        var metadata = pe.GetMetadataReader();
        var constructor = metadata.MemberReferences.Select(metadata.GetMemberReference)
            .Single(member => metadata.GetString(member.Name) == ".ctor" &&
                member.Parent.Kind == HandleKind.TypeReference &&
                metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)member.Parent).Name) == "Action");
        var signature = BlobOffset(pe, metadata, constructor.Signature);
        Check.Assert(image.AsSpan(signature, 5).SequenceEqual(new byte[] { 0x20, 0x02, 0x01, 0x1C, 0x18 }),
            "The control must start with the canonical Action(object, native int) MemberRef signature.");
        foreach (var (index, value) in new[] { (0, (byte)0x00), (1, (byte)0x01), (4, (byte)0x08) })
        {
            var copy = (byte[])image.Clone();
            copy[signature + index] = value; // static ctor, missing native-int slot, or int32 slot
            Denied(copy, "delegate constructor");
        }
        var reference = metadata.AssemblyReferences.Select(metadata.GetAssemblyReference)
            .Single(item => metadata.GetString(item.Name) == "System.Runtime");
        var tokenOffset = BlobOffset(pe, metadata, reference.PublicKeyOrToken);
        var spoof = (byte[])image.Clone();
        spoof[tokenOffset] ^= 0x01; // same BCL simple/type name, wrong public key token
        Denied(spoof, "IntPtr");
    }

    private static int BlobOffset(PEReader pe, MetadataReader metadata, BlobHandle handle)
    {
        var offset = pe.PEHeaders.MetadataStartOffset + metadata.GetHeapMetadataOffset(HeapIndex.Blob) +
            MetadataTokens.GetHeapOffset(handle);
        var prefixSize = (pe.GetMetadataReader().GetBlobBytes(handle).Length < 0x80) ? 1 : 2;
        return offset + prefixSize; // all fixture blobs are short
    }

    private static void MetadataOnly()
    {
        var marker = "RUNECLR_EXTERNAL_ADMISSION_" + Guid.NewGuid().ToString("N");
        var name = "ExternalNoLoad" + Guid.NewGuid().ToString("N");
        var image = Compile(name, $$"""
            namespace Author;
            public static class Entry
            {
                static Entry() { System.Environment.SetEnvironmentVariable("{{marker}}", "initializer"); }
                public static System.Action Make() => Handler;
                private static void Handler() { System.Environment.SetEnvironmentVariable("{{marker}}", "callback"); }
            }
            """, [typeof(object).Assembly.Location]);
        var loaded = new List<string>();
        AssemblyLoadEventHandler onLoad = (_, args) => loaded.Add(args.LoadedAssembly.GetName().Name!);
        AppDomain.CurrentDomain.AssemblyLoad += onLoad;
        try
        {
            Validate(image);
            Denied(image, "deny-handler", new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
                [new("deny-handler", ApiRuleEffect.Exclude, TypeName: "System.Environment", MemberName: "SetEnvironmentVariable")]));
            Check.Assert(!loaded.Contains(name) && !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == name),
                "Validation must not load the author image into any context.");
            Check.Assert(Environment.GetEnvironmentVariable(marker) is null,
                "Neither the author initializer nor callback may run during admission.");
        }
        finally { AppDomain.CurrentDomain.AssemblyLoad -= onLoad; }
    }

    private static void OwnedSnapshot()
    {
        var image = Compile("ExternalSnapshot", ActionSource);
        using var pe = new PEReader(new MemoryStream(image, writable: false));
        var metadata = pe.GetMetadataReader();
        var handle = metadata.MethodDefinitions.First(item => metadata.GetString(metadata.GetMethodDefinition(item).Name) == "Make");
        var flagsOffset = pe.PEHeaders.MetadataStartOffset + metadata.GetTableMetadataOffset(TableIndex.MethodDef) +
            (MetadataTokens.GetRowNumber(handle) - 1) * metadata.GetTableRowSize(TableIndex.MethodDef) + 6;
        var policy = new MutatingPolicy(() => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(flagsOffset, 2),
            (ushort)(metadata.GetMethodDefinition(handle).Attributes | MethodAttributes.PinvokeImpl)));
        Validate(image, policy);
        Check.Assert(policy.Mutated, "The callback must mutate the caller-owned image during evaluation.");
        Denied(image, "P/Invoke"); // the caller's altered bytes are unsafe, the inspected snapshot was not
    }

    private sealed class MutatingPolicy(Action mutate) : IApiAccessPolicy
    {
        public bool Mutated { get; private set; }
        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation)
        {
            if (!Mutated) { mutate(); Mutated = true; }
            return ApiDecision.Allow;
        }
    }
}
