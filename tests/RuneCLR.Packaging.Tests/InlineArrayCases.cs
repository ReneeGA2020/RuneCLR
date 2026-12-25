using System.Reflection;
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
        var result = SourceCompiler.Compile("InlineStorage", [new("Example.cs", Source + extra)],
            [typeof(object).Assembly.Location, typeof(System.Text.Json.Nodes.JsonNode).Assembly.Location]);
        Check.Assert(result.Succeeded, string.Join(", ", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }

    private static void Inspect(byte[] bytes, Policy policy, bool verified = true) =>
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(bytes, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
            policy, [], true, true, requested => verified
                ? new[] { typeof(object).Assembly, typeof(System.Text.Json.Nodes.JsonNode).Assembly }
                    .FirstOrDefault(assembly => requested.Name == assembly.GetName().Name)
                : null);

    private static void ScopedSpanAndFieldBorrows()
    {
        var policy = new Policy();
        var core = typeof(object).Assembly;
        var numerics = typeof(System.Numerics.Vector3).Assembly;
        var references = new[] { core.Location, numerics.Location }.Distinct().ToArray();
        Assembly? Resolve(AssemblyName name) => new[] { core, numerics }.FirstOrDefault(
            assembly => assembly.FullName == name.FullName);

        string SourceWith(string helper) => $$"""
            using System;
            using System.Numerics;
            public sealed class Entry
            {
                float result;

                public float Run(float x)
                {
                    Span<float> source = stackalloc float[2];
                    Span<float> alias = source;
                    alias[0] = 3;
                    Record([Point(x), Point(1)], alias);
                    return result;

                    Vector3 Point(float y)
                    {
                        {{helper}}
                        return new Vector3(x + y, 0, 0);
                    }
                }

                void Record(ReadOnlySpan<Vector3> positions, ReadOnlySpan<float> weights) =>
                    result = positions[0].X + weights[0];
            }
            """;
        void Validate(string helper)
        {
            var result = SourceCompiler.Compile("ScopedSpanAndFieldBorrows",
                [new("Entry.cs", SourceWith(helper))], references);
            Check.Assert(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(result.Assembly!, [],
                typeof(RuneCLR.IMapScript).Assembly.FullName!, policy, [], true, true, Resolve);
        }

        Validate("");
        Check.Assert(policy.Proven > 0, "Expected verified compiler inline-array operations.");
        var error = Check.Throws<InvalidDataException>(() => Validate("x += y;"));
        Check.Assert(error.Message.Contains("restricted intrinsic", StringComparison.Ordinal), error.Message);
    }



    private static void ProviderValueGetters()
    {
        var core = typeof(object).Assembly;
        var json = typeof(System.Text.Json.Nodes.JsonNode).Assembly;
        var runtime = Assembly.Load("System.Runtime");
        var references = new[] { core.Location, runtime.Location, json.Location };
        Assembly? Resolve(AssemblyName name) => new[] { core, runtime, json }.FirstOrDefault(
            assembly => assembly.FullName == name.FullName);

        byte[] Build(string name, string text, string[] refs)
        {
            var result = SourceCompiler.Compile(name, [new("Entry.cs", text)], refs);
            Check.Assert(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
            return result.Assembly!;
        }

        byte[] Provider(string dispatch) => Build("VerifiedMetrics", $$"""
            namespace Metrics;
            public readonly struct Extent
            {
                readonly float width;
                public Extent(float value) { width = value; }
                public float Width => width;
            }
            public class Meter
            {
                public {{dispatch}} Extent Current => new(7f);
            }
            """, references);
        var provider = Provider("");
        string path = Path.Combine(Path.GetTempPath(), "RuneCLR-Metrics-" + Guid.NewGuid() + ".dll");
        byte[] author;
        try
        {
            File.WriteAllBytes(path, provider);
            author = Build("MetricAuthor", """
                using System.Text.Json.Nodes;
                using Metrics;
                public sealed class Entry
                {
                    public JsonArray Read(Meter meter) => new JsonArray([meter.Current.Width, meter.Current.Width]);
                }
                """, [.. references, path]);
        }
        finally { File.Delete(path); }

        void Validate(Policy policy, byte[] image)
        {
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(author, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
                policy, [TrustedDelegateProvider.CreateReferenceOnly(image)], true, true, Resolve);
        }
        var allow = new Policy();
        Validate(allow, provider);
        Check.Assert(allow.Proven > 0, "Expected verified compiler inline-array operations.");
        var error = Check.Throws<InvalidDataException>(() => Validate(new Policy(), Provider("virtual")));
        Check.Assert(error.Message.Contains("restricted intrinsic", StringComparison.Ordinal), error.Message);
    }


    private static void PrivateFieldValueFlow()
    {
        var core = typeof(object).Assembly;
        var runtime = Assembly.Load("System.Runtime");
        var json = typeof(System.Text.Json.Nodes.JsonNode).Assembly;
        var numerics = typeof(System.Numerics.Vector2).Assembly;
        var framework = new[] { core, runtime, json, numerics }.Distinct().ToArray();
        var refs = framework.Select(a => a.Location).ToArray();
        Assembly? Resolve(AssemblyName name) => framework.FirstOrDefault(a => a.FullName == name.FullName);
        byte[] Build(string name, string source, string[] references)
        {
            var result = SourceCompiler.Compile(name, [new("Entry.cs", source)], references);
            Check.Assert(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
            return result.Assembly!;
        }
        byte[] Peer(string dispatch) => Build("PrivateState", $$"""
            using System.Numerics;
            public class State
            {
                private Vector2 position;
                public void Write(float x) => position.X = x;
                public {{dispatch}} Vector2 Position => position;
            }
            """, refs);
        var peer = Peer("");
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "PrivateState.dll");
        File.WriteAllBytes(path, peer);
        var author = Build("PrivateFieldAuthor", """
            using System.Text.Json.Nodes;
            public sealed class Entry
            {
                private readonly State state = new();
                public JsonArray Read()
                {
                    state.Write(7);
                    return new JsonArray([state.Position.X, state.Position.Y]);
                }
            }
            """, [.. refs, path]);

        var identity = AssemblyName.GetAssemblyName(path).FullName!;
        void Validate(Policy policy, byte[] image) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(author, [identity],
                typeof(RuneCLR.IMapScript).Assembly.FullName!, policy, [], true, true, Resolve, [image]);
        var allow = new Policy();
        Validate(allow, peer);
        Check.Assert(allow.Proven > 0, "Expected verified inline-array operations.");
        var denied = Check.Throws<InvalidDataException>(() => Validate(new Policy(), Peer("virtual")));
        Check.Assert(denied.Message.Contains("restricted intrinsic", StringComparison.Ordinal), denied.Message);
    }

    private static void IndexedCollections()
    {
        const string plot = """
        public readonly struct Point(float x) { public float X => x; }
        public sealed class Plot
        {
            float sum;
            System.Numerics.Vector4 tint = new(1);
            static Color Make(uint bits) => Color.FromArgb((int)bits);
            void Read(ReadOnlySpan<float> v, float scale, Color c)
            {
                for (int j = 0; j < v.Length / 2; j++) sum += v[2 * j + 1] * scale;
                sum += c.B;
            }
            public bool Check(Point p, float scale, int i)
            {
                var c = Make(1);
                var json = new JsonArray(c.B, tint.X, JsonValue.Create(scale), p.X);
                ReadOnlySpan<float> a = [p.X, scale, scale, p.X];
                Span<float> b = [scale, p.X, scale, p.X];
                Read(b, 2 * scale, Make(1));
                return sum == 9 && a[i + 1] == a[^1] && json.Count == 4;
            }
        }
        public static string Run() => new Plot().Check(new Point(2), 1, 2) ? "session=17" : "bad";
        """;
        const string format = """
        static string Render(int x) => string.Format("{0}{1}{2}{3}", "session", "=", x, 7);
        public static string Run() => Render(1);
        """;
        var assemblies = new[] { typeof(object).Assembly, typeof(System.Drawing.Color).Assembly,
            typeof(System.Text.Json.Nodes.JsonNode).Assembly, Assembly.Load("System.Runtime"), Assembly.Load("System.Numerics.Vectors") };
        void Validate(string body)
        {
            string source = "using System; using System.Drawing; using System.Text.Json.Nodes; public static class Entry {" + body + "}";
            var result = SourceCompiler.Compile("InlinePlot", [new("Entry.cs", source)], assemblies.Select(a => a.Location).ToArray());
            Check.Assert(result.Succeeded, string.Join(", ", result.Diagnostics.Select(d => d.Message)));
            var policy = new Policy();
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(result.Assembly!, [],
                typeof(RuneCLR.IMapScript).Assembly.FullName!, policy, [], true, true,
                name => assemblies.FirstOrDefault(a => a.FullName == name.FullName));
            Check.Assert(policy.Proven > 0, "Expected compiler-generated inline storage");
        }
        Validate(plot);
        Validate(format);
        Validate(plot.Replace("2 * j + 1", "j + j + 1").Replace("a[^1]", "a[3]"));
        foreach (var bad in new[] {
            plot.Replace("sum += c.B;", "Forward(v);").Replace("float sum;", "float sum; void Forward(ReadOnlySpan<float> v) => sum += v.Length;"),
            plot + "public static int Direct(ref int x) => System.Runtime.CompilerServices.Unsafe.Add(ref x, 0);",
            format + "public static int Direct(Span<int> x) => System.Runtime.InteropServices.MemoryMarshal.GetReference(x);" })
        {
            var error = Check.Throws<InvalidDataException>(() => Validate(bad));
            Check.Assert(error.Message.Contains("restricted intrinsic"), error.Message);
        }
    }

    public static IEnumerable<(string, Action)> Cases()
    {
        yield return ("Inline collection values, checked indexing and readonly conversion stay scoped", IndexedCollections);
        yield return ("Scoped Span conversion and captured value reads preserve borrow boundaries", ScopedSpanAndFieldBorrows);
        yield return ("Verified provider getters can supply inline elements without open dispatch", ProviderValueGetters);
        yield return ("Private author fields compose with same-batch value getters", PrivateFieldValueFlow);
        yield return ("Inline span readers bind plain value arguments and empty spans", () =>
        {
            var image = Compile("""
                public readonly struct Bias
                {
                    public readonly int Amount;
                    public Bias(int amount) => Amount = amount;
                }

                public static class ReadWithBias
                {
                    public static int Read(int value, Bias bias) => Sum([value, 2], bias, default, 1);

                    private static int Sum(ReadOnlySpan<int> input, Bias bias, ReadOnlySpan<float> empty, int extra)
                        => input[0] + bias.Amount + empty.Length + extra;
                }
                """);
            var policy = new Policy();
            Inspect(image, policy);
            Check.Assert(policy.Proven > 0, "Expected verified inline storage with value arguments.");
            Check.Throws<InvalidDataException>(() => Inspect(image, new Policy(deny: true)));
        });
        yield return ("Inline spans reach a typed reader through a readonly local merge", () =>
        {
            var image = Compile("""
                public static class SpanReader
                {
                    public static int Read(float value, bool choose)
                    {
                        ReadOnlySpan<float> first = [value, 2f];
                        ReadOnlySpan<float> second = [3f, value];
                        var selected = first;
                        if (choose) selected = second;
                        return Sum(1f, selected, first);
                    }

                    private static int Sum(float bias, ReadOnlySpan<float> first, ReadOnlySpan<float> second)
                    {
                        float result = bias;
                        for (int i = 0; i < first.Length; i++) result += first[i];
                        return (int)(result + second[0]);
                    }
                }
                """);
            var policy = new Policy();
            Inspect(image, policy);
            Check.Assert(policy.Proven > 0, "Expected verified readonly Span consumption.");
            Check.Throws<InvalidDataException>(() => Inspect(image, new Policy(deny: true)));
        });
        yield return ("Inline span copies require a proven writable destination", () =>
        {
            string Copy(string destination) => """
                public static class SpanCopy
                {
                    public static int Read(int value, int[] other)
                    {
                        ReadOnlySpan<int> source = [value, 3];
                        Span<int> target = DESTINATION;
                        source.CopyTo(target);
                        return target[0] + target[1];
                    }
                }
                """.Replace("DESTINATION", destination, StringComparison.Ordinal);
            Inspect(Compile(Copy("[value, 0, 1]")), new Policy());
            Check.Throws<InvalidDataException>(() => Inspect(Compile(Copy("other")), new Policy()));
        });
        yield return ("Inline buffers preserve typed layout for nested local values", () =>
        {
            var image = Compile("""
                public struct Pair
                {
                    public int X;
                    public int Y;
                    public Pair(int x, int y) { X = x; Y = y; }
                }
                public struct Box
                {
                    public Pair Pair;
                    public Box(Pair pair) { Pair = pair; }
                }
                public sealed class ExampleValues
                {
                    public Box Field;
                    public Box Value => Field;
                    static Box Pass(Box box) => box;
                    public int Read(Pair pair)
                    {
                        Box local = new Box(pair);
                        System.ReadOnlySpan<Box> values = [default, local, Pass(local), Field, Value, new Box(pair)];
                        int sum = 0;
                        foreach (var box in values) sum += box.Pair.X;
                        return sum;
                    }
                }
                """);
            var policy = new Policy();
            Inspect(image, policy);
            Check.Assert(policy.Proven > 0, "Expected verified value initialization.");
            Check.Throws<InvalidDataException>(() => Inspect(image, new Policy(deny: true)));
        });
        yield return ("Inline buffers admit verified numeric value constructors", () =>
        {
            var framework = new[] { typeof(object).Assembly, typeof(System.Numerics.Vector2).Assembly }.Distinct().ToArray();
            var result = SourceCompiler.Compile("InlineVectors", [new("Vectors.cs", """
                using System;
                using System.Numerics;
                public static class Vectors
                {
                    public static int Read(float x)
                    {
                        ReadOnlySpan<Vector2> points = [new(x, 4), new(5, 7)];
                        int sum = 0;
                        foreach (var point in points) sum += (int)point.Y;
                        return sum;
                    }
                }
                """)], framework.Select(assembly => assembly.Location).ToArray());
            Check.Assert(result.Succeeded, string.Join(", ", result.Diagnostics.Select(d => d.Message)));
            var policy = new Policy();
            void Validate(bool resolve, Policy access) =>
                GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(result.Assembly!, [],
                    typeof(RuneCLR.IMapScript).Assembly.FullName!, access, [], true, true,
                    requested => resolve ? framework.FirstOrDefault(a => requested.Name == a.GetName().Name) : null);
            Validate(true, policy);
            Check.Assert(policy.Proven > 0, "Expected verified value initialization.");
            Check.Throws<InvalidDataException>(() => Validate(false, new Policy()));
            Check.Throws<InvalidDataException>(() => Validate(true, new Policy(deny: true)));
        });
        yield return ("Inline buffers support JSON construction, boxed arguments and formatting in exception regions", () =>
        {
            var image = Compile("""
                public sealed class Diagnostics
                {
                    public enum Phase { Ready }
                    public float Scale;
                    public Phase Current;

                    public string Build(string label, (int Count, int Total) stats)
                    {
                        try
                        {
                            var nodes = new System.Text.Json.Nodes.JsonArray(label, "alpha", "beta", "gamma", "delta");
                            var text = new System.Text.StringBuilder();
                            text.AppendFormat("{0} {1} {2} {3} {4}", stats.Count, stats.Total, nodes.Count, 7, label);
                            return string.Concat(label, ":", Current.ToString(), ":", Scale.ToString("F2"));
                        }
                        finally { GC.KeepAlive(label); }
                    }

                    public static string Format(int n) => string.Format("{0} {1} {2} {3} {4}", n, 2, 3, 4, 5);
                }
                """);
            var policy = new Policy();
            Inspect(image, policy);
            Check.Assert(policy.Proven > 0, "Expected proven buffers for managed arguments.");
            Check.Throws<InvalidDataException>(() => Inspect(image, new Policy(deny: true)));
        });
        yield return ("Bounded inline arrays work inside try, catch, and finally", () =>
        {
            var image = Compile("""
                public static class ExceptionRegions
                {
                    public static int TryRead(int n)
                    {
                        try
                        {
                            ReadOnlySpan<int> values = [n, 2];
                            return values[0];
                        }
                        catch (Exception) { return 0; }
                    }

                    public static int CatchRead(int n)
                    {
                        try { throw new Exception(); }
                        catch (Exception)
                        {
                            ReadOnlySpan<int> values = [n, 3];
                            return values[0];
                        }
                    }

                    public static int FinallyRead(int n)
                    {
                        int result = 0;
                        try { result = n; }
                        finally
                        {
                            ReadOnlySpan<int> values = [n, 4];
                            result += values[0];
                        }
                        return result;
                    }
                }
                """);
            var policy = new Policy();
            Inspect(image, policy);
            Check.Assert(policy.Proven > 0, "Expected verified initialization within exception regions.");
            Check.Throws<InvalidDataException>(() => Inspect(image, new Policy(deny: true)));
        });
        yield return ("Writable collection expressions and explicit inline arrays preserve bounded local access", () =>
        {
            var image = Compile("""
                public static class LocalStorage
                {
                    [System.Runtime.CompilerServices.InlineArray(3)]
                    private struct Buffer { private int item; }

                    public static int Read(int value)
                    {
                        Span<int> values = [1, 2, value];
                        values[2] = value + 1;
                        return values[2];
                    }

                    public static int ReadBuffer()
                    {
                        Buffer buffer = default;
                        buffer[1] = 7;
                        return buffer[1];
                    }

                    public static int ReadParams() => Last(1, 2, 7);
                    private static int Last(params Span<int> values) => values[2];
                }
                """);
            var policy = new Policy();
            Inspect(image, policy);
            Check.Assert(policy.Proven > 0, "Expected verified local buffers.");
            Check.Throws<InvalidDataException>(() => Inspect(image, new Policy(deny: true)));
        });
        yield return ("An inline-array proof does not admit writable spans that escape their checked uses", () =>
        {
            var image = Compile("""
                public static class Escape
                {
                    public static int Read(int value)
                    {
                        Span<int> values = [1, 2, value];
                        return Borrow(values);
                    }

                    private static int Borrow(Span<int> values)
                    {
                        values[1] = 7;
                        return values[1];
                    }
                }
                """);
            Check.Throws<InvalidDataException>(() => Inspect(image, new Policy()));
        });
        yield return ("Inline values allow one conditional with two independent value arms", () =>
        {
            var image = Compile("""
                public static class Decisions
                {
                    static int Count;
                    static int Value(int n) { Count++; return n; }
                    public static int Choose(bool flag, int n)
                    {
                        ReadOnlySpan<int> values = [flag ? Value(1) : Value(2), n > 0 ? 3 : 4];
                        ref readonly int first = ref values[0];
                        return first + values[1];
                    }
                }
                """);
            var policy = new Policy();
            Inspect(image, policy);
            Check.Assert(policy.Proven > 0, "Expected verified initialization.");
            Check.Throws<InvalidDataException>(() => Inspect(image, new Policy(true)));
        });
        yield return ("An unproved nested conditional cannot inherit the single-join proof", () =>
        {
            var image = Compile("""
                public static class Nested
                {
                    public static int Select(int a, int b)
                    {
                        ReadOnlySpan<int> items = [a, a > 1 ? b > 0 ? 11 : 2 : 3];
                        return items[1];
                    }
                }
                """);
            var error = Check.Throws<InvalidDataException>(() => Inspect(image, new Policy()));
            Check.Assert(error.Message.Contains("restricted intrinsic"), error.Message);
        });
        yield return ("Inline initializers track local values, arithmetic and by-value calls", () =>
        {
            var image = Compile("""
                public static class Values
                {
                    static int Add(int a, int b) => a + b;
                    public static int Sum(int n, int k)
                    {
                        int offset = Add(n, k);
                        ReadOnlySpan<int> numbers = [offset, 7, n + 1, Add(n, k)];
                        int sum = 0;
                        foreach (var x in numbers) sum += x;
                        return sum;
                    }
                    public static long Select(long n)
                    {
                        ReadOnlySpan<long> values = [n, 9L, n + 2];
                        return values.Slice(1, 2)[0];
                    }
                    public static byte[] Copy(byte n)
                    {
                        ReadOnlySpan<byte> values = [n, 4];
                        return values.ToArray();
                    }
                }
                """);
            Inspect(image, new Policy());
        });
        yield return ("Inline strings support literal, getter, scalar formatting and verified consumers", () =>
        {
            var image = Compile("""
                public sealed class Labels
                {
                    public string Text => "word";
                    public int Size => 4;
                    public static string JoinValues(Labels item) =>
                        string.Join("-", "first", item.Text, item.Size.ToString(), item.Text, "last");
                    public static string Merge(string a, string b)
                    {
                        ReadOnlySpan<string> words = [a, b, "end"];
                        return string.Concat(words);
                    }
                    public static string Make(char value)
                    {
                        ReadOnlySpan<char> chars = [value, '!'];
                        return new string(chars);
                    }
                }
                """);
            var policy = new Policy();
            Inspect(image, policy);
            Check.Assert(policy.Proven > 0, "Expected verified string storage.");
            Check.Throws<InvalidDataException>(() => Inspect(image, new Policy(true)));
        });
        yield return ("A direct read and its optimized copy use the same by-value reader proof", () =>
        {
            const string reader = " static int Read(ReadOnlySpan<int> s) => s[0];";
            var copied = Compile("public class Receiver { public static int Run(int n) { ReadOnlySpan<int> s = [n, 3]; " +
                "var copy = s; return Read(copy); }" + reader + " }");
            var direct = Compile("public class Receiver { public static int Run(int n) { return Read([n, 3]); }" + reader + " }");
            // Optimizing compilers may eliminate the local copy altogether.
            // Both forms must be judged by the reader and its actual use.
            foreach (var image in new[] { copied, direct })
            {
                var policy = new Policy();
                Inspect(image, policy);
                Check.Assert(policy.Proven > 0, "Expected a verified by-value read.");
                Check.Throws<InvalidDataException>(() => Inspect(image, new Policy(true)));
                Check.Throws<InvalidDataException>(() => Inspect(image, new Policy(), false));
            }
        });
        yield return ("An unrelated consumer or a returned element reference cannot inherit inline proof", () =>
        {
            foreach (var code in new[]
            {
                "static string Join(string s, ReadOnlySpan<string> v) => s; " +
                "public static string Run(string s) => Join(s, [s, s, s]);",
                "static ref readonly int Other(ReadOnlySpan<int> s) => ref s[0]; " +
                "public static int Run(int n) => Other([n, 2, n + 3]);",
                "public static int Run(int n) => Read([n, 3]); " +
                "static int Read(ReadOnlySpan<int> s) => Forward(s); static int Forward(ReadOnlySpan<int> s) => s[0];",
                "public static int Run(int n) => Read([n, 3]); " +
                "static int calls; static int Read(ReadOnlySpan<int> s) { calls++; return s[0]; }",
                "public static int Run(int n) => Read([n, 3])[0]; " +
                "static ReadOnlySpan<int> Read(ReadOnlySpan<int> s) => s;",
                "public static int Run(int n) { ReadOnlySpan<int> s = [n, 3]; " +
                "var copy = s; return Read(copy); } static ref readonly int Read(ReadOnlySpan<int> s) => ref s[0];"
            })
            {
                var image = Compile("public class Receiver { " + code + " }");
                var error = Check.Throws<InvalidDataException>(() => Inspect(image, new Policy()));
                Check.Assert(error.Message.Contains("restricted intrinsic"), error.Message);
            }
        });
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
