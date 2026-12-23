using System.Reflection;
using System.Runtime.Loader;
using RuneCLR.Packages;

internal static class ValueCopyLoweringCases
{
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Value record updates and constructors copy stack elements without ref escape", RecordCopies);
        yield return ("Inline value collections prove computed prefixes and closed instance copying consumers", InlineCopies);
    }

    private sealed class Policy : IApiAccessPolicy
    {
        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation) => target.TypeName is
            "System.Runtime.CompilerServices.Unsafe" or "System.Runtime.InteropServices.MemoryMarshal"
                ? target.IsProvenInlineArrayAccess && operation == ApiOperation.Reference ? ApiDecision.Allow : ApiDecision.Deny("unproven intrinsic")
                : ApiDecision.Allow;
    }
    private static void Validate(byte[] image) => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [],
        typeof(RuneCLR.IMapScript).Assembly.FullName!, new Policy(), [], true, false,
        name => name.Name?.StartsWith("System.", StringComparison.Ordinal) == true ? Assembly.Load(name) : null);
    private static int Run(byte[] image)
    {
        var context = new AssemblyLoadContext("owned-value-copy-fixture", isCollectible: true);
        try
        {
            using var stream = new MemoryStream(image); var assembly = context.LoadFromStream(stream);
            var entry = assembly.GetType("Entry")!; return (int)entry.GetMethod("Run")!.Invoke(Activator.CreateInstance(entry), null)!;
        }
        finally { context.Unload(); }
    }

    private static void RecordCopies()
    {
        const string source = """
            using System;
            using System.Numerics;
            public readonly record struct Sample(Vector3 Point);
            public readonly struct Batch
            {
                readonly Sample first;
                public int Count { get; }
                public Batch(ReadOnlySpan<Sample> source)
                {
                    if (source.Length > 4) throw new ArgumentOutOfRangeException(nameof(source));
                    Count = source.Length;
                    first = source.Length == 0 ? default : source[0];
                }
                public Batch Copy()
                {
                    Span<Sample> destination = stackalloc Sample[Count];
                    for (int i = 0; i < Count; i++)
                    {
                        Sample value = first;
                        destination[i] = value with { Point = -value.Point };
                    }
                    return new Batch(destination);
                }
            }
            public sealed class Entry
            {
                public int Run() => new Batch(new Sample[] { new Sample(Vector3.One) }).Copy().Count;
            }
            """;
        foreach (var debug in new[] { false, true })
        {
            var image = ReadonlyLengthCases.Compile("ValueRecordCopies", source, debug);
            Validate(image); Check.Assert(Run(image) == 1, "Expected a copied record value");
        }
        var forwarded = source.Replace("first = source.Length == 0 ? default : source[0];", "Observe(source); first = default;")
            .Replace("public Batch Copy()", "static void Observe(ReadOnlySpan<Sample> value) { } public Batch Copy()");
        _ = Check.Throws<InvalidDataException>(() => Validate(ReadonlyLengthCases.Compile("ForwardedStackView", forwarded)));
    }

    private static void InlineCopies()
    {
        const string source = """
            using System;
            using System.Numerics;
            using System.Collections.Generic;
            public enum Kind : byte { First, Second }
            public readonly record struct Key(int Value);
            public readonly record struct Sample(Key Key, Vector3 Point, Kind Kind)
            {
                public static Sample Make(Key key, Vector3 point, Kind kind) => new(key, point, kind);
            }
            public sealed class Actor { public Key Key { get; } = new(3); }
            public sealed class Receiver
            {
                public Sample[] Values = Array.Empty<Sample>();
                public void Set(Key key, ReadOnlySpan<Sample> values)
                {
                    if (values.IsEmpty) { Values = Array.Empty<Sample>(); return; }
                    var copy = new Sample[values.Length];
                    for (int i = 0; i < values.Length; i++)
                    {
                        if (values[i].Key != key) throw new ArgumentException();
                        copy[i] = values[i];
                    }
                    Values = copy;
                }
            }
            public sealed class Entry
            {
                readonly List<Actor> actors = new() { new Actor() };
                readonly Receiver receiver = new();
                public int Run()
                {
                    receiver.Set(actors[0].Key,
                        [Sample.Make(actors[0].Key, new Vector3(1, 2, 3), Kind.First),
                         Sample.Make(actors[0].Key, new Vector3(3, 2, 1), Kind.Second)]);
                    return receiver.Values.Length;
                }
            }
            """;
        var references = new[] { typeof(object).Assembly.Location, typeof(System.Numerics.Vector3).Assembly.Location,
            Assembly.Load("System.Collections").Location };
        foreach (var debug in new[] { false, true })
        {
            var image = ReadonlyLengthCases.Compile("InlineValueCopies", source, debug, references);
            Validate(image); Check.Assert(Run(image) == 2, "Expected independent copied elements");
        }
        foreach (var invalid in new[]
        {
            source.Replace("sealed class Receiver", "class Receiver").Replace("public void Set", "public virtual void Set"),
            source.Replace("if (values.IsEmpty)", "Observe(values); if (values.IsEmpty)")
                .Replace("public void Set", "static void Observe(ReadOnlySpan<Sample> value) { } public void Set"),
            source + " public static class Escape { public static ref int Address(ref int value) => ref System.Runtime.CompilerServices.Unsafe.Add(ref value, 0); }"
        })
            _ = Check.Throws<InvalidDataException>(() => Validate(ReadonlyLengthCases.Compile("RejectedInlineValueCopy", invalid, references: references)));
    }
}
