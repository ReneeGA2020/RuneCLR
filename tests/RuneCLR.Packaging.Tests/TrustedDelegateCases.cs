using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class TrustedDelegateCases
{
    private static readonly string CoreLib = typeof(object).Assembly.Location;
    private static readonly string Contract = typeof(RuneCLR.IMapScript).Assembly.FullName!;
    private const string DelegateName = "Trusted.Callbacks.Callback`1";
    private static readonly RuleBasedApiAccessPolicy Allow = new(ApiPolicyDefault.Allow, []);
    private const string ProviderSource = """
        using System.Threading.Tasks;
        [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
        namespace Trusted.Callbacks
        {
            public delegate Task<bool> Callback<T>(object sender, T value);
            public delegate int Plain(int value);
            public static class Host
            {
                public static Task<bool> Handle(object sender, object value) => Task.FromResult(true);
                public static Task<bool> Sibling(object sender, object value) => Task.FromResult(false);
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
                public static extern int TrustedNative();
            }
            public sealed class Fake { public Fake(object target, System.IntPtr pointer) { } }
        }
        """;
    private const string AuthorSource = """
        using System.Threading.Tasks;
        public static class Entry
        {
            static Task<bool> Handle(object sender, object value) => Task.FromResult(true);
            public static Trusted.Callbacks.Callback<object> Make() => Handle;
            public static Task<bool> Run(Trusted.Callbacks.Callback<object> callback) => callback(null, null);
        }
        """;

    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Trusted delegate provider cache serialization round-trips and fails closed on mismatch or corruption", CacheSerializationRoundTrip);
        yield return ("Parallel intra-assembly method validation admits large valid assemblies and preserves first-failure diagnostics", ParallelMethodValidationLargeAssembly);
        yield return ("Fixed float stack initializers require exact stores and bounded lengths", FloatStackInitializers);
        yield return ("Trusted provider definitions admit generic Task<bool> delegates without loading provider or author", GenericTaskDelegate);
        yield return ("Trusted metadata supports closed generic methods and instance managed handlers", GenericAndInstanceHandlers);
        yield return ("Compiler zero-based rectangular array signatures are admitted", RectangularArrayDelegateMetadata);
        yield return ("Standard delegates bind method parameters at each constructing method", StandardDelegateMethodParameters);
        yield return ("Closed static delegates check the bound receiver and remaining signature", ClosedStaticMethodGroups);
        yield return ("Closed static delegates prove a vector local through its nullable join", ClosedStaticVectorLocal);
        yield return ("Multidimensional array members keep normal API policy on the trusted delegate route", MultidimensionalArrays);
        yield return ("Compiler array initialization keeps field handles confined to the real intrinsic", StaticArrayInitializers);
        yield return ("Compiler rectangular array initialization preserves the intrinsic policy", RectangularArrayInitializers);
        yield return ("Fixed value stack spans preserve layout, scope and total budget", FixedValueStackSpans);
        yield return ("Computed vector and verified RVA span arguments preserve the admission boundary", ComputedSpanArguments);
        yield return ("Generated locals have a separate bounded signature budget", GeneratedLocalSignatures);
        yield return ("UTF-8 literals get readonly spans sourced from compiler data", StaticByteLiterals);
        yield return ("Managed in, out and ref declarations and calls preserve type and member policy", ManagedByRefSignatures);
        yield return ("System.Timers.ElapsedEventHandler is admitted by exact BCL identity and other delegates stay rejected", ElapsedHandler);
        yield return ("Trusted provider evidence snapshots bytes and exposes full identity and hash", EvidenceSnapshot);
        yield return ("Trusted evidence rejects nondelegate types, missing names and conflicting provider identities", InvalidEvidence);
        yield return ("Trusted provider cannot be reclassified as author private or impersonated by author", AuthorOwnership);
        yield return ("Trusted delegate signature and generic arguments must match actual provider metadata", MismatchedSignatures);
        yield return ("Trusted delegate signature types follow verified framework forwards", RuntimeForwardedSignature);
        yield return ("Trusted delegate handlers support proven managed reference conversions", ReferenceConversions);
        yield return ("Trusted delegate rejects mismatched handler signatures and unsafe construction IL", InvalidHandlerAndIl);
        yield return ("Trusted delegate default-deny and exact include exceptions preserve policy diagnostics", PolicyRules);
        yield return ("Trusted delegate constructor, Invoke and signature dependency excludes remain effective", DependencyRules);
        yield return ("Trusted delegate route admits ordinary owned delegate definitions and construction", OwnedDelegates);
        yield return ("Trusted delegate route keeps unrelated runtime and native implementations rejected", UnsafeAuthor);
        yield return ("Trusted delegate metadata does not enable independent type-token options", IndependentOptions);
        yield return ("Retained provider evidence and scalar policy do not root retired provider or author contexts", EvidenceRetirement);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory directory = new();
        public byte[] Provider { get; } = Compile("TrustedCallbackProvider", ProviderSource, [CoreLib]);
        public TrustedDelegateProvider Evidence { get; }
        public string ProviderPath { get; }
        public Fixture()
        {
            ProviderPath = Path.Combine(directory.Path, "TrustedCallbackProvider.dll");
            File.WriteAllBytes(ProviderPath, Provider);
            Evidence = TrustedDelegateProvider.Create(Provider, DelegateName, "Trusted.Callbacks.Plain");
        }
        public byte[] Author(string source = AuthorSource, bool allowUnsafe = false) =>
            Compile("TrustedDelegateAuthor", source, [CoreLib, ProviderPath], allowUnsafe);
        public void Validate(byte[] image, IApiAccessPolicy? policy = null, bool typeTokens = false) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], Contract, policy ?? Allow,
                [Evidence], allowReflectionTypeTokens: typeTokens);
        public void Dispose() => directory.Dispose();
    }
    private static byte[] Compile(string name, string source, string[] references, bool allowUnsafe = false)
    {
        var result = SourceCompiler.Compile(name, [new("Entry.cs", source)], references, allowUnsafe);
        Check.Assert(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }
    private static void Reject(Action action, string contains = "")
    {
        var error = Check.Throws<InvalidDataException>(action);
        Check.Assert(error.Message.Contains(contains, StringComparison.OrdinalIgnoreCase), error.Message);
    }
    private static void FloatStackInitializers()
    {
        static byte[] Make(string body) => Compile("FloatStorage", $$"""
            using System;
            public static class Entry
            {
                public static float Read(float x, int count) { {{body}} }
            }
            """, [CoreLib]);
        static void Inspect(byte[] image) => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
            image, [], Contract, Allow, [], true, true, name => name.Name == typeof(object).Assembly.GetName().Name
                ? typeof(object).Assembly : null);
        const string init = "Span<float> a = stackalloc float[] { 0, x, x - 2, x * x };";
        var image = Make(init + "return a[2];");
        Inspect(image);
        Inspect(Make("Span<float> a = stackalloc float[] { x, x + x, 3 }; return a[0];"));
        Inspect(Make(init + "Span<float> b = stackalloc float[1020]; return a[1] + b[0];"));
        Reject(() => Inspect(Make(init + "Span<float> b = stackalloc float[1021]; return a[1] + b[0];")), "budget");
        Reject(() => Inspect(Make("Span<float> a = stackalloc float[count]; return a.Length;")), "Unbounded");
        Reject(() => Inspect(Make("Span<float> a = stackalloc float[] { x, count > 0 ? x : 0 }; return a[1];")));

        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        int rva = reader.GetMethodDefinition(reader.MethodDefinitions.Single(h =>
            reader.GetString(reader.GetMethodDefinition(h).Name) == "Read")).RelativeVirtualAddress;
        var il = pe.GetMethodBody(rva).GetILBytes()!;
        int start = image.AsSpan().IndexOf(il);
        void RejectChange(byte[] pattern, int position, byte replacement)
        {
            int offset = il.AsSpan().IndexOf(pattern);
            Check.Assert(start >= 0 && offset >= 0, "Expected compiler stack initializer");
            var changed = (byte[])image.Clone();
            changed[start + offset + position] = replacement;
            Reject(() => Inspect(changed));
        }
        RejectChange([0x25, 0x1a, 0x58], 1, 0x19); // misaligned second store
        RejectChange([0x19, 0xd3, 0x1a, 0x5a, 0x58], 0, 0x1a); // past last slot
        RejectChange([0x56, 0x1a, 0x73], 1, 0x1b); // wrong constructor length
        RejectChange([0x56, 0x1a, 0x73], 0, 0x57); // wider store
        RejectChange([0x25, 0x1a, 0x58], 0, 0x00); // missing destination duplicate
    }

    private static void StandardDelegateMethodParameters()
    {
        var author = Compile("GenericStandardDelegateAuthor", """
            using System;
            public static class Entry
            {
                private static void Ignore<T>(T[] value) { }
                public static Action<T[]> First<T>() => Ignore<T>;
                public static Action<T[]> Second<T, U>() => Ignore<T>;
                public static Func<T, T> Identity<T>() => static value => value;
                public static T Run<T>(T value) => Identity<T>()(value);
            }
            """, [CoreLib]);
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(author, [], Contract, Allow, [],
            allowReflectionTypeTokens: true, allowSessionAssemblyNames: false,
            resolveVerifiedRuntime: static name => name.Name == typeof(object).Assembly.GetName().Name
                ? typeof(object).Assembly : null);
    }

    private static void ClosedStaticMethodGroups()
    {
        string[] refs = CompilerFixture.ApprovedReferences().ToArray();
        var image = Compile("ClosedStaticAuthor", """
            using System;
            using System.Collections.Generic;
            using System.Linq;

            public sealed class Receiver
            {
                public int Add(int n) => n + 1;
            }

            public static class Extensions
            {
                public static int Apply(this Receiver value, int n) => value.Add(n);
                public static int LengthPlus(this string value, int n) => value.Length + n;
                public static T Echo<T>(this Receiver value, T item) => item;
            }

            public static class Entry
            {
                public static Func<int, bool> Linq() => ((IEnumerable<int>)new int[] {1, 7}).Contains;
                public static Func<int, int> NewReceiver() => new Receiver().Apply;
                public static Func<int, int> CheckedParameter(object receiver) => ((Receiver)receiver).Apply;
                public static Func<int, int> Literal() => "t".LengthPlus;
                public static Func<T, T> MethodGeneric<T>() => new Receiver().Echo<T>;
                public static Func<int, int> Instance(Receiver receiver) => receiver.Add;
                public static Func<Receiver, int, int> Open() => Extensions.Apply;
                public static Func<int, int> Capture(int n) => x => x + n;
            }
            """, refs);

        void Validate(byte[] bytes, IApiAccessPolicy policy) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(bytes, [], Contract, policy, [],
                allowReflectionTypeTokens: false, allowSessionAssemblyNames: false,
                resolveVerifiedRuntime: static name => AssemblyLoadContext.Default.LoadFromAssemblyName(name));

        Validate(image, Allow);
        Reject(() => Validate(image, new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow, [
            new ApiRule("deny-closed-handler", ApiRuleEffect.Exclude, TypeName: "Extensions", MemberName: "Apply"),
        ])), "deny-closed-handler");

        // Both forms compile. Static admission rejects receivers that cannot be
        // checked at the binding site without following values across methods.
        var unprovenParameter = Compile("ClosedStaticUnprovenParameter", """
            using System;
            public sealed class Receiver {}
            public static class Extensions
            {
                public static int Apply(this Receiver value, int n) => n;
                public static Func<int, int> Make(Receiver value) => value.Apply;
            }
            """, refs);
        Reject(() => Validate(unprovenParameter, Allow), "expected 1 parameters, found 2");

        var unprovenLocal = Compile("ClosedStaticUnprovenLocal", """
            using System;
            public sealed class Receiver {}
            public static class Extensions
            {
                public static int Apply(this Receiver value, int n) => n;
                static Receiver Create() => new Receiver();
                public static Func<int, int> Make()
                {
                    Receiver value = Create();
                    return value.Apply;
                }
            }
            """, refs);
        Reject(() => Validate(unprovenLocal, Allow), "expected 1 parameters, found 2");
    }

    private static void ClosedStaticVectorLocal()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            public static class Entry
            {
                static (string, int)[] Make(IEnumerable<(string, int)> input) => input.ToArray();
                static void Assign(ref (string, int)[] values) => values = null;
                public static bool Read(IEnumerable<(string, int)> source, (string, int) item)
                {
                    var values = source?.ToArray();
                    if (values == null || values.Length == 0) return false;
                    Func<(string, int), bool> contains = values.Contains;
                    return contains(item);
                }
            }
            """;
        var refs = CompilerFixture.ApprovedReferences().ToArray();
        void Validate(string code) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
                Compile("ClosedStaticVectorLocal", code, refs), [], Contract, Allow, [],
                allowReflectionTypeTokens: false, allowSessionAssemblyNames: false,
                resolveVerifiedRuntime: static name => AssemblyLoadContext.Default.LoadFromAssemblyName(name));

        Validate(source);
        Reject(() => Validate(source.Replace("source?.ToArray()", "source == null ? null : Make(source)")),
            "expected 1 parameters, found 2");
        Reject(() => Validate(source.Replace("if (values == null", "Assign(ref values); if (values == null")),
            "expected 1 parameters, found 2");
        Validate(source.Replace("if (values == null", "if (item.Item2 < 0) values = Array.Empty<(string, int)>(); if (values == null")
            .Replace("= values.Contains;", "= ((IEnumerable<(string, int)>)values).Contains;"));
        Validate(source.Replace("= values.Contains;", "= source.ToArray().Contains;"));
        Reject(() => Validate(source.Replace("if (values == null", "if (item.Item2 < 0) values = Make(source); if (values == null")),
            "expected 1 parameters, found 2");
    }

    private static void ElapsedHandler()
    {
        var author = Compile("ElapsedAuthor", """
            using System.Timers;
            public static class Entry
            {
                static void Handle(object? sender, ElapsedEventArgs e) { }
                public static ElapsedEventHandler Make() => new ElapsedEventHandler(Handle);
            }
            """, [CoreLib, typeof(System.Timers.ElapsedEventHandler).Assembly.Location, Assembly.Load("System.Runtime").Location]);
        GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(author, [], Contract, Allow);
        var timerCallback = Compile("TimerCallbackAuthor", """
            using System.Threading;
            public static class Entry
            {
                static void Handle(object? state) { }
                public static TimerCallback Make() => new TimerCallback(Handle);
            }
            """, [CoreLib]);
        Reject(() => GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(timerCallback, [], Contract, Allow), "IntPtr");
        var lookalike = Compile("LookalikeAuthor", """
            public delegate void ElapsedEventHandler(object sender, System.EventArgs e);
            public static class Entry
            {
                static void Handle(object sender, System.EventArgs e) { }
                public static ElapsedEventHandler Make() => new ElapsedEventHandler(Handle);
            }
            """, [CoreLib]);
        Reject(() => GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(lookalike, [], Contract, Allow), "IntPtr");
    }

    private static void GenericTaskDelegate()
    {
        using var f = new Fixture();
        var author = f.Author();
        var loaded = new List<string>();
        AssemblyLoadEventHandler onLoad = (_, e) => loaded.Add(e.LoadedAssembly.GetName().Name!);
        AppDomain.CurrentDomain.AssemblyLoad += onLoad;
        try
        {
            // Recreate evidence under the observer too: selected provider runtime delegate methods
            // and unrelated InternalCall are metadata, never author-loaded or subjected to author intake.
            var evidence = TrustedDelegateProvider.Create(f.Provider, DelegateName);
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(author, [], Contract, Allow, [evidence]);
            Check.Assert(!loaded.Contains("TrustedCallbackProvider") && !loaded.Contains("TrustedDelegateAuthor") &&
                !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is "TrustedCallbackProvider" or "TrustedDelegateAuthor"),
                "Neither provider evidence nor author validation may load code.");
        }
        finally { AppDomain.CurrentDomain.AssemblyLoad -= onLoad; }
        Reject(() => GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(author, [], Contract, Allow), "IntPtr");
        Reject(() => GameplayCapabilityPolicy.ValidateWithApiPolicy(author, [], Contract, Allow), "IntPtr");
    }
    private static void GenericAndInstanceHandlers()
    {
        using var f = new Fixture();
        f.Validate(f.Author("""
            using System.Threading.Tasks;
            public class Entry
            {
                public virtual Task<bool> Handle(object sender, string value) => Task.FromResult(true);
                static Task<bool> Generic<T>(object sender, T value) => Task.FromResult(true);
                public Trusted.Callbacks.Callback<string> Instance() => Handle;
                public static Trusted.Callbacks.Callback<int> ClosedGeneric() => Generic<int>;
                private static int Number(int value) => value;
                public static Trusted.Callbacks.Plain NonGeneric() => Number;
                public static System.Action Standard() => () => { };
            }
            """));
    }
    private static void EvidenceSnapshot()
    {
        using var f = new Fixture();
        var before = f.Evidence.ImageSha256;
        Check.Assert(before == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f.Provider)).ToLowerInvariant(), "Evidence hash binds bytes.");
        Check.Assert(f.Evidence.AssemblyIdentity == "TrustedCallbackProvider, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", "Full provider identity.");
        var author = f.Author();
        Array.Fill(f.Provider, (byte)0);
        f.Validate(author);
        Check.Assert(f.Evidence.ImageSha256 == before, "Mutable input bytes must not change the evidence.");
    }
    private static void InvalidEvidence()
    {
        using var f = new Fixture();
        Reject(() => TrustedDelegateProvider.Create(f.Provider, "Trusted.Callbacks.Fake"), "delegate");
        Reject(() => TrustedDelegateProvider.Create(f.Provider, "Missing"), "not found");
        Check.Throws<ArgumentException>(() => TrustedDelegateProvider.Create(f.Provider, DelegateName, DelegateName));
        Check.Throws<ArgumentException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(f.Author(), [], Contract, Allow, [f.Evidence, f.Evidence]));
        var other = Compile("TrustedCallbackProvider", ProviderSource.Replace("Task<bool>", "Task<int>").Replace("FromResult(true)", "FromResult(1)").Replace("FromResult(false)", "FromResult(2)"), [CoreLib]);
        var conflict = TrustedDelegateProvider.Create(other, DelegateName);
        Check.Throws<ArgumentException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(f.Author(), [], Contract, Allow, [f.Evidence, conflict]));
        var malformed = PatchCtor(f.Provider, definition: true, (bytes, offset) => bytes[offset + 4] = 0x08);
        Reject(() => TrustedDelegateProvider.Create(malformed, DelegateName), "constructor");
        var unsafeProvider = Compile("UnsafeProvider", "public delegate System.IntPtr Native(object value);", [CoreLib]);
        Reject(() => TrustedDelegateProvider.Create(unsafeProvider, "Native"), "Unsafe");
    }
    private static void AuthorOwnership()
    {
        using var f = new Fixture();
        Reject(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(f.Author(), [f.Evidence.AssemblyIdentity], Contract, Allow, [f.Evidence]), "author/private");
        // A valid local definition cannot claim the same assembly name as a trusted provider.
        var fake = Compile("TrustedCallbackProvider", "public delegate int Local(int value);", [CoreLib]);
        Reject(() => f.Validate(fake), "author/private");
        // Identity mismatch is not resolved by a matching type name.
        var wrong = Compile("DifferentProvider", ProviderSource, [CoreLib]);
        var evidence = TrustedDelegateProvider.Create(wrong, DelegateName);
        Reject(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(f.Author(), [], Contract, Allow, [evidence]), "IntPtr");
    }
    private static void MismatchedSignatures()
    {
        using var f = new Fixture();
        var author = f.Author();
        var wrongProvider = Compile("TrustedCallbackProvider", ProviderSource.Replace("Task<bool>", "Task<int>").Replace("FromResult(true)", "FromResult(1)").Replace("FromResult(false)", "FromResult(2)"), [CoreLib]);
        var evidence = TrustedDelegateProvider.Create(wrongProvider, DelegateName);
        var mismatch = Check.Throws<InvalidDataException>(() =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(author, [], Contract, Allow, [evidence]));
        Check.Assert(mismatch.Message.Contains("Entry::Make IL_", StringComparison.Ordinal) &&
            mismatch.Message.Contains("return type expected System.Int32", StringComparison.Ordinal) &&
            mismatch.Message.Contains("found System.Boolean", StringComparison.Ordinal), mismatch.Message);
        Reject(() => f.Validate(PatchCtor(author, false, (bytes, offset) => bytes[offset + 4] = 0x08)), "signature");
        Reject(() => f.Validate(f.Author("""
            public static class Entry { public static Trusted.Callbacks.Callback<System.IntPtr> Value; }
            """)), "IntPtr");
    }
    private static void RuntimeForwardedSignature()
    {
        using var directory = new TempDirectory();
        var runtimeReference = Path.Combine(AppContext.BaseDirectory, "refs", "System.Runtime.dll");
        var provider = Compile("TimingProvider", "public delegate System.TimeSpan Callback();", [runtimeReference]);
        var providerPath = Path.Combine(directory.Path, "TimingProvider.dll");
        File.WriteAllBytes(providerPath, provider);
        const string source = """
            public static class Entry
            {
                static System.TimeSpan Handle() => default;
                public static Callback Make() => Handle;
            }
            """;
        var author = Compile("TimingAuthor", source, [runtimeReference, providerPath]);
        var facade = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("System.Runtime"));
        Check.Assert(facade.GetType("System.TimeSpan") == typeof(TimeSpan), "The actual runtime facade forwards TimeSpan.");
        var version = facade.GetName().Version!;
        var earlier = ChangeRuntimeReferenceVersion(author, new Version(version.Major - 1, 0, 0, 0));
        var later = ChangeRuntimeReferenceVersion(author, new Version(version.Major + 1, 0, 0, 0));
        var evidence = TrustedDelegateProvider.Create(provider, "Callback");
        void Validate(byte[] image, Func<AssemblyName, Assembly?>? resolve) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], Contract, Allow,
                [evidence], false, false, resolve);

        Validate(earlier, _ => facade);
        Reject(() => Validate(earlier, null), "handler signature");
        Reject(() => Validate(earlier, _ => typeof(object).Assembly), "handler signature");
        Reject(() => Validate(later, _ => facade), "handler signature");

        var distinctProvider = Compile("TimingProvider",
            "namespace System { public struct TimeSpan { } } public delegate System.TimeSpan Callback();",
            [runtimeReference]);
        Reject(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(author, [], Contract, Allow,
            [TrustedDelegateProvider.Create(distinctProvider, "Callback")], false, false, _ => facade), "handler signature");
    }

    private static byte[] ChangeRuntimeReferenceVersion(byte[] image, Version version)
    {
        var copy = (byte[])image.Clone();
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        var handle = reader.AssemblyReferences.Single(h => reader.GetString(reader.GetAssemblyReference(h).Name) == "System.Runtime");
        var offset = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.AssemblyRef) +
            (MetadataTokens.GetRowNumber(handle) - 1) * reader.GetTableRowSize(TableIndex.AssemblyRef);
        BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(offset), (ushort)version.Major);
        return copy;
    }

    private static void ReferenceConversions()
    {
        using var directory = new TempDirectory();
        const string provider = """
            public interface IRoot { }
            public interface ILeaf : IRoot { }
            public sealed class Effect : ILeaf { }
            public sealed class Other : IRoot { }
            public delegate IRoot Callback(Effect value);
            """;
        const string author = """
            public static class Entry
            {
                static Effect Handle(IRoot value) => (Effect)value;
                public static Callback Make() => Handle;
                public static bool Run() => Make()(new Effect()) is Effect;
            }
            """;
        var providerBytes = Compile("VarianceProvider", provider, [CoreLib]);
        var providerPath = Path.Combine(directory.Path, "VarianceProvider.dll");
        File.WriteAllBytes(providerPath, providerBytes);
        var authorBytes = Compile("VarianceAuthor", author, [CoreLib, providerPath]);
        var evidence = TrustedDelegateProvider.Create(providerBytes, "Callback");
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(authorBytes, [], Contract, Allow, [evidence]);

        var different = Compile("VarianceProvider", provider.Replace("class Effect : ILeaf", "class Effect"),
            [CoreLib]);
        Reject(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(authorBytes, [], Contract, Allow,
            [TrustedDelegateProvider.Create(different, "Callback")]), "handler signature");
        var denied = Policy(ApiPolicyDefault.Allow, new ApiRule("deny-handler", ApiRuleEffect.Exclude, MemberName: "Handle", TypeName: "Entry"));
        Reject(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(authorBytes, [], Contract, denied, [evidence]), "deny-handler");
    }

    private static void InvalidHandlerAndIl()
    {
        using var f = new Fixture();
        var image = f.Author();
        using var pe = new PEReader(new MemoryStream(image));
        var r = pe.GetMetadataReader();
        var method = r.GetMethodDefinition(r.MethodDefinitions.First(h => r.GetString(r.GetMethodDefinition(h).Name) == "Make"));
        var body = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
        var ctorToken = r.MemberReferences.First(h => r.GetString(r.GetMemberReference(h).Name) == ".ctor" &&
            r.GetMemberReference(h).Parent.Kind == HandleKind.TypeSpecification);
        var tokenBytes = BitConverter.GetBytes(MetadataTokens.GetToken(ctorToken));
        var newobj = Enumerable.Range(0, body.Length - 4).First(i => body[i] == 0x73 && body.AsSpan(i + 1, 4).SequenceEqual(tokenBytes));
        var section = pe.PEHeaders.SectionHeaders.First(s => method.RelativeVirtualAddress >= s.VirtualAddress && method.RelativeVirtualAddress < s.VirtualAddress + s.SizeOfRawData);
        var start = section.PointerToRawData + method.RelativeVirtualAddress - section.VirtualAddress;
        var ilStart = start + ((image[start] & 3) == 2 ? 1 : (image[start + 1] >> 4) * 4);
        var badCall = (byte[])image.Clone();
        badCall[ilStart + newobj] = 0x28;
        Reject(() => f.Validate(badCall), "only newobj");
        var badProducer = (byte[])image.Clone();
        Array.Fill(badProducer, (byte)0, ilStart + newobj - 6, 6);
        Reject(() => f.Validate(badProducer), "ldftn");
        var badHandler = (byte[])image.Clone();
        // Existing Run returns Task<bool> but its parameter is the delegate, unlike Invoke(object,object).
        var run = r.MethodDefinitions.First(h => r.GetString(r.GetMethodDefinition(h).Name) == "Run");
        BinaryPrimitives.WriteInt32LittleEndian(badHandler.AsSpan(ilStart + newobj - 4, 4), MetadataTokens.GetToken(run));
        Reject(() => f.Validate(badHandler), "handler signature");
    }
    private static RuleBasedApiAccessPolicy Policy(ApiPolicyDefault decision, params ApiRule[] rules) => new(decision, rules);
    private static void PolicyRules()
    {
        using var f = new Fixture();
        var allowed = f.Author("""
            public static class Entry { public static Trusted.Callbacks.Callback<object> Make() => Trusted.Callbacks.Host.Handle; }
            """);
        var sibling = f.Author("""
            public static class Entry { public static Trusted.Callbacks.Callback<object> Make() => Trusted.Callbacks.Host.Sibling; }
            """);
        foreach (var decision in new[] { ApiPolicyDefault.Allow, ApiPolicyDefault.Deny })
        {
            ApiRule[] rules = [
                new("bcl", ApiRuleEffect.Include, AssemblyName: "System.Private.CoreLib"),
                new("provider", ApiRuleEffect.Include, AssemblyName: "TrustedCallbackProvider"),
                new("deny-host", ApiRuleEffect.Exclude, TypeName: "Trusted.Callbacks.Host"),
                new("include-handler", ApiRuleEffect.Include, TypeName: "Trusted.Callbacks.Host", MemberName: "Handle",
                    Signature: new("System.Threading.Tasks.Task`1<System.Boolean>", ["System.Object", "System.Object"], 0, false))];
            var policy = Policy(decision, rules);
            f.Validate(allowed, policy);
            Reject(() => f.Validate(sibling, policy), "deny-host");
            Reject(() => f.Validate(allowed, new RuleBasedApiAccessPolicy(decision, rules.Append(rules[^1] with { Id = "equal-deny", Effect = ApiRuleEffect.Exclude }))), "equal-deny");
        }
        Reject(() => f.Validate(allowed, Policy(ApiPolicyDefault.Deny)), "default");
        // A private handler MethodDef must be checked too, not only external MemberRefs.
        Reject(() => f.Validate(f.Author(), Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-author-handler", ApiRuleEffect.Exclude, TypeName: "Entry", MemberName: "Handle"))), "deny-author-handler");
    }
    private static void DependencyRules()
    {
        using var f = new Fixture();
        foreach (var name in new[] { ".ctor", "Invoke" })
            Reject(() => f.Validate(f.Author(), Policy(ApiPolicyDefault.Allow,
                new ApiRule("deny-member", ApiRuleEffect.Exclude, TypeName: DelegateName, MemberName: name))), "deny-member");
        Reject(() => f.Validate(f.Author(), Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-task", ApiRuleEffect.Exclude, TypeName: "System.Threading.Tasks.Task`1"))), "deny-task");
        Reject(() => f.Validate(f.Author(), Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-delegate", ApiRuleEffect.Exclude, TypeName: DelegateName))), "deny-delegate");
    }

    private static void MultidimensionalArrays()
    {
        using var f = new Fixture();
        var author = f.Author("""
            public static class Entry
            {
                public static int Run(int index)
                {
                    var grid = new int[2, 3];
                    grid[index, 0] = index;
                    return grid[index, 0];
                }
            }
            """);
        f.Validate(author);
        foreach (var member in new[] { ".ctor", "Get", "Set" })
            Reject(() => f.Validate(author, Policy(ApiPolicyDefault.Allow,
                new ApiRule("deny-array-member", ApiRuleEffect.Exclude, TypeName: "System.Array", MemberName: member))),
                "deny-array-member");
    }

    private static void RectangularArrayDelegateMetadata()
    {
        var provider = Compile("RectangularArrayProvider", """
            public delegate int RectangularCallback(int[,] values);
            public delegate int VectorCallback(int[] values);
            """, [CoreLib]);

        var rectangular = TrustedDelegateProvider.Create(provider, "RectangularCallback");
        var vector = TrustedDelegateProvider.Create(provider, "VectorCallback");
        Check.Assert(rectangular.AssemblyIdentity.StartsWith("RectangularArrayProvider,", StringComparison.Ordinal),
            "Rectangular array signatures retain their provider identity.");
        Check.Assert(vector.AssemblyIdentity.StartsWith("RectangularArrayProvider,", StringComparison.Ordinal),
            "Single-dimensional array signatures remain supported.");
    }

    private static void StaticArrayInitializers()
    {
        using var f = new Fixture();
        var image = f.Author("""
            public static class Entry
            {
                public static int OrdinaryField;
                public static int Run(int index)
                {
                    uint[] indices = { 0, 1, 2, 3, 4, 5 };
                    byte[] bytes = { 17, 19, 23, 29, 31, 37, 41, 43 };
                    return (int)indices[index] + bytes[index] + OrdinaryField + int.MaxValue;
                }
            }
            """);
        Reject(() => f.Validate(image), "ldtoken");
        f.Validate(image, typeTokens: true);
        Reject(() => f.Validate(image, Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-initialize-array", ApiRuleEffect.Exclude,
                TypeName: "System.Runtime.CompilerServices.RuntimeHelpers", MemberName: "InitializeArray")), typeTokens: true),
            "deny-initialize-array");

        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        var run = reader.MethodDefinitions.Single(h => reader.GetString(reader.GetMethodDefinition(h).Name) == "Run");
        var ordinary = reader.FieldDefinitions.Single(h => reader.GetString(reader.GetFieldDefinition(h).Name) == "OrdinaryField");
        var rva = reader.GetMethodDefinition(run).RelativeVirtualAddress;
        var il = pe.GetMethodBody(rva).GetILBytes()!;
        var tokenOffset = Array.IndexOf(il, (byte)0xd0);
        Check.Assert(tokenOffset >= 0 && il[tokenOffset + 5] == 0x28, "Expected Roslyn's array initializer");
        var section = pe.PEHeaders.SectionHeaders.Single(s => rva >= s.VirtualAddress && rva < s.VirtualAddress + s.SizeOfRawData);
        var body = section.PointerToRawData + rva - section.VirtualAddress;
        var code = body + ((image[body] & 3) == 2 ? 1 : ((image[body + 1] >> 4) * 4));
        foreach (var replacement in new[] { MetadataTokens.GetToken(ordinary), MetadataTokens.GetToken(run) })
        {
            var altered = image.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(altered.AsSpan(code + tokenOffset + 1, 4), replacement);
            Reject(() => f.Validate(altered, typeTokens: true), "Unsupported metadata token");
        }
        var separated = image.ToArray();
        separated[code + tokenOffset - 1] = 0x00;
        Reject(() => f.Validate(separated, typeTokens: true), "Unsupported metadata token");
    }

    private static void RectangularArrayInitializers()
    {
        using var f = new Fixture();
        var image = f.Author("""
            public static class Entry
            {
                public static int OrdinaryField;
                public static double Run(int row, int column)
                {
                    double[,] rates = { {0.1, 0.2, 0.3}, {0.4, 0.5, 0.6} };
                    return rates[row, column] + OrdinaryField;
                }
            }
            """);
        Reject(() => f.Validate(image), "ldtoken");
        f.Validate(image, typeTokens: true);
        Reject(() => f.Validate(image, Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-initialize-array", ApiRuleEffect.Exclude,
                TypeName: "System.Runtime.CompilerServices.RuntimeHelpers", MemberName: "InitializeArray")), typeTokens: true),
            "deny-initialize-array");

        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        var run = reader.MethodDefinitions.Single(h => reader.GetString(reader.GetMethodDefinition(h).Name) == "Run");
        var ordinary = reader.FieldDefinitions.Single(h => reader.GetString(reader.GetFieldDefinition(h).Name) == "OrdinaryField");
        var rva = reader.GetMethodDefinition(run).RelativeVirtualAddress;
        var il = pe.GetMethodBody(rva).GetILBytes()!;
        var tokenOffset = Array.IndexOf(il, (byte)0xd0);
        Check.Assert(tokenOffset >= 6 && il[tokenOffset - 6] == 0x73 && il[tokenOffset + 5] == 0x28,
            "Expected Roslyn's rectangular array initializer");
        var section = pe.PEHeaders.SectionHeaders.Single(s => rva >= s.VirtualAddress && rva < s.VirtualAddress + s.SizeOfRawData);
        var body = section.PointerToRawData + rva - section.VirtualAddress;
        var code = body + ((image[body] & 3) == 2 ? 1 : ((image[body + 1] >> 4) * 4));
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(code + tokenOffset + 1, 4), MetadataTokens.GetToken(ordinary));
        Reject(() => f.Validate(image, typeTokens: true), "Unsupported metadata token");
    }

    private static void FixedValueStackSpans()
    {
        var runtime = typeof(System.Numerics.Vector3).Assembly;
        var references = new[] { CoreLib, runtime.Location }.Distinct().ToArray();
        var allow = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow, []);
        Assembly? Resolve(AssemblyName name) =>
            new[] { typeof(object).Assembly, runtime }.FirstOrDefault(
                assembly => string.Equals(assembly.FullName, name.FullName, StringComparison.Ordinal));

        void Validate(byte[] image, Func<AssemblyName, Assembly?>? resolver) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], Contract, allow, [],
                true, false, resolver);

        const string template = """
            using System;
            using System.Numerics;
            public struct Sample { public Vector3 Point; public double Weight; }
            public static class Entry
            {
                static double ReadValue(Sample value) => value.Weight;
                public static double Read(int rounds)
                {
                    Sample value = new() { Weight = rounds };
                    double result = 0;
                    BEFORE_LOOP
                    for (int i = 0; i < rounds; ++i)
                    {
                        IN_LOOP
                        values[i] = value;
                        result += ReadValue(values[i]);
                    }
                    return result;
                }
            }
            """;

        byte[] Make(string before, string inside = "") =>
            Compile("FixedValueStackSpansCase",
                template.Replace("BEFORE_LOOP", before).Replace("IN_LOOP", inside), references);

        bool supported = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()
            ? System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture ==
              System.Runtime.InteropServices.Architecture.Arm64
            : OperatingSystem.IsMacOS()
                ? System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is
                  System.Runtime.InteropServices.Architecture.Arm64 or
                  System.Runtime.InteropServices.Architecture.X64
                : (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) &&
                  System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture ==
                  System.Runtime.InteropServices.Architecture.X64;
        var valid = Make("Span<Sample> values = stackalloc Sample[2];");
        if (supported)
            Validate(valid, Resolve);
        else
            Reject(() => Validate(valid, Resolve), "localloc");

        Reject(() => Validate(valid, null), "localloc");
        Reject(() => Validate(Make("", "Span<Sample> values = stackalloc Sample[2];"), Resolve), "localloc");
        Reject(() => Validate(Make("Span<Sample> values = stackalloc Sample[400];"), Resolve));

        byte[] MakeCopy(string extent, int threshold = 16) => Compile("GuardedSpanCopy", $$"""
            using System;
            using System.Numerics;
            public static class SpanCopy
            {
                public static Vector3 Copy(ReadOnlySpan<Vector3> source, int requested)
                {
                    int n = {{extent}};
                    Span<Vector3> destination = n <= {{threshold}} ? stackalloc Vector3[n] : new Vector3[n];
                    source.CopyTo(destination);
                    Vector3 value = destination[0];
                    destination[requested + 1] = value;
                    return value;
                }
            }
            """, references);

        if (supported)
        {
            Validate(MakeCopy("source.Length"), Resolve);
            Reject(() => Validate(MakeCopy("requested"), Resolve), "stack span length");
            Reject(() => Validate(MakeCopy("source.Length", 400), Resolve), "byte budget");
        }
    }

    private static void ComputedSpanArguments()
    {
        var runtime = typeof(System.Numerics.Vector3).Assembly;
        var core = typeof(object).Assembly;
        var references = new[] { CoreLib, runtime.Location }.Distinct().ToArray();
        Assembly? Resolve(AssemblyName name) => new[] { core, runtime }.FirstOrDefault(
            assembly => string.Equals(assembly.FullName, name.FullName, StringComparison.Ordinal));
        byte[] Make() => Compile("ComputedSpanArguments", """
            using System;
            using System.Numerics;
            public sealed class Entry
            {
                struct Direction { public Vector3 Axis; }
                float recorded;
                public float Run(Vector3[] values, int index)
                {
                    ReadOnlySpan<float> weights = [1f, 2f, 3f, 4f];
                    Direction direction = new() { Axis = Vector3.UnitZ };
                    Vector3 scale = values[index];
                    Record([values[index], values[index + 1]], -direction.Axis * scale.Length(), weights);
                    return recorded;
                }

                void Record(ReadOnlySpan<Vector3> points, Vector3 axis, ReadOnlySpan<float> weights)
                {
                    recorded = points[0].X + axis.Z + weights[0];
                }
            }
            """, references);
        void Validate(byte[] image, IApiAccessPolicy policy) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], Contract, policy, [],
                true, false, Resolve);

        var valid = Make();
        Validate(valid, Allow);
        Reject(() => Validate(valid, Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-vector", ApiRuleEffect.Exclude, TypeName: "System.Numerics.Vector3",
                MemberName: "get_UnitZ"))), "deny-vector");
    }

    private static void GeneratedLocalSignatures()
    {
        using var f = new Fixture();
        byte[] AuthorWithLocals(int count) => f.Author(
            "public static class Entry { static int Read(out int x) => x = 1; public static int Run() { " +
            string.Concat(Enumerable.Range(0, count).Select(i => $"Read(out var x{i});")) +
            "return " + string.Join("+", Enumerable.Range(0, count).Select(i => $"x{i}")) + "; } }");
        var large = AuthorWithLocals(2100);
        using var pe = new PEReader(new MemoryStream(large));
        var md = pe.GetMetadataReader();
        var run = md.MethodDefinitions.Single(h => md.GetString(md.GetMethodDefinition(h).Name) == "Run");
        var locals = pe.GetMethodBody(md.GetMethodDefinition(run).RelativeVirtualAddress).LocalSignature;
        Check.Assert(md.GetBlobReader(md.GetStandaloneSignature(locals).Signature).Length > 2048,
            "Expected a compiler-generated local signature above the former local byte limit");
        f.Validate(large);
        Reject(() => f.Validate(AuthorWithLocals(4100)), "Signature count");
    }

    private static void StaticByteLiterals()
    {
        using var f = new Fixture();
        var literals = f.Author("""
            using System;
            public static class Entry
            {
                static ReadOnlySpan<byte> Message => "星火\0!"u8;
                public static int Run() { var prefix = "test"u8; return prefix[0] + Message.Length; }
            }
            """);
        Reject(() => f.Validate(literals), "Pointer signatures");
        f.Validate(literals, typeTokens: true);
        Reject(() => f.Validate(literals, Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-span", ApiRuleEffect.Exclude, TypeName: "System.ReadOnlySpan`1", MemberName: ".ctor")),
            typeTokens: true), "deny-span");

        var pointer = f.Author("""
            using System;
            public static class Entry
            {
                public static unsafe ReadOnlySpan<byte> FromPointer(byte* p) => new(p, 1);
            }
            """, allowUnsafe: true);
        Reject(() => f.Validate(pointer, typeTokens: true), "Pointer signatures");
    }
    private static void OwnedDelegates()
    {
        using var f = new Fixture();
        var image = f.Author("""
            public delegate int Transform(int value);
            public delegate T GenericTransform<T>(T value);
            public static class Entry
            {
                private static int Increment(int value) => value + 1;
                private static T Echo<T>(T value) => value;
                private static int Add(ref int value) => ++value;
                public static int Run()
                {
                    Transform transform = Increment;
                    GenericTransform<int> generic = Echo<int>;
                    var inferred = Add;
                    var count = 4;
                    return transform(2) + generic(3) + inferred(ref count);
                }
            }
            """);
        _ = ManagedAssemblyInspector.Inspect(image);
        f.Validate(image);
        Reject(() => f.Validate(image, Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-handler", ApiRuleEffect.Exclude, TypeName: "Entry", MemberName: "Increment"))), "deny-handler");
        Reject(() => f.Validate(image, Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-invoke", ApiRuleEffect.Exclude, TypeName: "Transform", MemberName: "Invoke"))), "deny-invoke");
        Reject(() => GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(image, [], Contract, Allow), "IntPtr");
        var context = new AssemblyLoadContext("owned-delegate-test", isCollectible: true);
        try
        {
            using var stream = new MemoryStream(image);
            var entry = context.LoadFromStream(stream).GetType("Entry", throwOnError: true)!;
            Check.Assert((int)entry.GetMethod("Run")!.Invoke(null, null)! == 11,
                "Expected named, generic and compiler-inferred delegates to execute.");
        }
        finally { context.Unload(); }
    }

    private static void UnsafeAuthor()
    {
        using var f = new Fixture();
        var native = f.Author("""
            public static class Entry { public static System.IntPtr Echo(System.IntPtr p) => p; }
            """);
        Reject(() => f.Validate(native), "IntPtr");
        var pinvoke = f.Author("""
            public static class Entry { [System.Runtime.InteropServices.DllImport("never-load")] public static extern int Native(); }
            """);
        Reject(() => f.Validate(pinvoke), "P/Invoke");
        var nativeDelegate = f.Author("public delegate System.IntPtr Callback(System.IntPtr value);");
        Reject(() => f.Validate(nativeDelegate), "Unsafe");
        foreach (var flags in new[] { MethodImplAttributes.Runtime,
            MethodImplAttributes.Runtime | MethodImplAttributes.Unmanaged, MethodImplAttributes.ForwardRef })
        {
            var builder = new System.Reflection.Emit.PersistedAssemblyBuilder(
                new AssemblyName("OrdinaryRuntimeMethod"), typeof(object).Assembly);
            var type = builder.DefineDynamicModule("OrdinaryRuntimeMethod").DefineType("Entry", TypeAttributes.Public);
            var method = type.DefineMethod("Ordinary", MethodAttributes.Public | MethodAttributes.Static, typeof(void), []);
            method.SetImplementationFlags(flags);
            if (flags == MethodImplAttributes.ForwardRef)
                method.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
            type.CreateType();
            using var stream = new MemoryStream();
            builder.Save(stream);
            Reject(() => f.Validate(stream.ToArray()), "non-IL");
        }
    }

    private static void ManagedByRefSignatures()
    {
        using var f = new Fixture();
        using var directory = new TempDirectory();
        const string declaration = """
            using System;
            public interface IContract
            {
                int Read(in DateTime date, out int day, ref int count);
            }
            """;
        const string implementation = """
            using System;
            public sealed class Entry : IContract
            {
                public int Read(in DateTime date, out int day, ref int count)
                {
                    day = date.Day;
                    return day + ++count;
                }
                public static int Run(IContract contract, DateTime date)
                {
                    int count = 0;
                    return contract.Read(in date, out var day, ref count) + day + count;
                }
            """;
        var contract = Compile("ByRefContract", declaration, [CoreLib]);
        var contractPath = Path.Combine(directory.Path, "ByRefContract.dll");
        File.WriteAllBytes(contractPath, contract);
        byte[] Author(string extraMember = "", bool allowUnsafe = false) =>
            Compile("ByRefAuthor", implementation + "\n" + extraMember + "\n}", [CoreLib, contractPath], allowUnsafe);
        var policy = Policy(ApiPolicyDefault.Allow, new ApiRule("deny-interop", ApiRuleEffect.Exclude,
            Namespace: "System.Runtime.InteropServices"));
        f.Validate(contract, policy);
        f.Validate(Author(), policy);
        Reject(() => f.Validate(contract, Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-element", ApiRuleEffect.Exclude, TypeName: "System.DateTime"))), "deny-element");
        Reject(() => f.Validate(Author(), Policy(ApiPolicyDefault.Allow,
            new ApiRule("deny-method", ApiRuleEffect.Exclude, TypeName: "IContract", MemberName: "Read"))), "deny-method");
        Reject(() => f.Validate(Author("public static bool IsIn(object value) => value is System.Runtime.InteropServices.InAttribute;"),
            policy), "deny-interop");
        Reject(() => f.Validate(Author("public static unsafe void Native(ref int* value) { }", allowUnsafe: true),
            policy), "Pointer signatures");
        Reject(() => f.Validate(Author("""
            [System.Runtime.InteropServices.DllImport("never-load")]
            public static extern void Native(in int input, out int output, ref int value);
            """)), "P/Invoke");
    }
    private static void IndependentOptions()
    {
        using var f = new Fixture();
        var image = f.Author(AuthorSource.Replace("public static class Entry", "public static class Entry").Replace("Make() => Handle;", "Make() => Handle; public static object Token() => typeof(Entry);"));
        Reject(() => f.Validate(image), "ldtoken");
        f.Validate(image, typeTokens: true);
    }

    private static void EvidenceRetirement()
    {
        var (provider, author, providerBytes, authorBytes, evidence, policy) = RetireSyntheticGroup();
        for (var attempt = 0; attempt < 15 && (provider.IsAlive || author.IsAlive || providerBytes.IsAlive || authorBytes.IsAlive); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Check.Assert(!provider.IsAlive && !author.IsAlive, "Evidence or policy retained a collectible context after the execution stack returned.");
        Check.Assert(!providerBytes.IsAlive && !authorBytes.IsAlive, "Evidence or validation retained an input image buffer.");
        GC.KeepAlive(evidence);
        GC.KeepAlive(policy);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Provider, WeakReference Author, WeakReference ProviderBytes, WeakReference AuthorBytes,
        TrustedDelegateProvider Evidence, IApiAccessPolicy Policy) RetireSyntheticGroup()
    {
        using var fixture = new Fixture();
        var image = fixture.Author();
        IApiAccessPolicy policy = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow, []);
        fixture.Validate(image, policy);
        var providerContext = new AssemblyLoadContext("delegate-evidence-provider", isCollectible: true);
        var authorContext = new AssemblyLoadContext("delegate-evidence-author", isCollectible: true);
        using var providerStream = new MemoryStream(fixture.Provider, writable: false);
        var providerAssembly = providerContext.LoadFromStream(providerStream);
        authorContext.Resolving += (_, name) => name.Name == "TrustedCallbackProvider" ? providerAssembly : null;
        try
        {
            using var authorStream = new MemoryStream(image, writable: false);
            var authorAssembly = authorContext.LoadFromStream(authorStream);
            var callback = (Delegate)authorAssembly.GetType("Entry")!.GetMethod("Make")!.Invoke(null, null)!;
            var result = (Task<bool>)callback.DynamicInvoke(null, new object())!;
            Check.Assert(result.GetAwaiter().GetResult(), "The synthetic ordinary managed callback must execute before retirement.");
            return (new(providerContext), new(authorContext), new(fixture.Provider), new(image), fixture.Evidence, policy);
        }
        finally
        {
            authorContext.Unload();
            providerContext.Unload();
        }
    }

    private static byte[] PatchCtor(byte[] image, bool definition, Action<byte[], int> edit)
    {
        using var pe = new PEReader(new MemoryStream(image));
        var r = pe.GetMetadataReader();
        BlobHandle blob;
        if (definition)
        {
            var type = r.TypeDefinitions.First(h => r.GetString(r.GetTypeDefinition(h).Name) == "Callback`1");
            blob = r.GetTypeDefinition(type).GetMethods().Select(r.GetMethodDefinition).First(m => r.GetString(m.Name) == ".ctor").Signature;
        }
        else blob = r.MemberReferences.Select(r.GetMemberReference).First(m => r.GetString(m.Name) == ".ctor" && m.Parent.Kind == HandleKind.TypeSpecification).Signature;
        Check.Assert(r.GetBlobBytes(blob).Length == 5, "Canonical short ctor fixture.");
        var offset = pe.PEHeaders.MetadataStartOffset + r.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(blob) + 1;
        var copy = (byte[])image.Clone();
        edit(copy, offset);
        return copy;
    }

    private static void CacheSerializationRoundTrip()
    {
        using var fixture = new Fixture();
        var original = fixture.Evidence;
        var bytes = original.SerializeCache();
        Check.Assert(bytes.Length > 32, "Serialized cache payload should be nonempty.");

        Check.Assert(TrustedDelegateProvider.TryDeserializeCache(bytes, original.AssemblyIdentity, original.ImageSha256, out var restored)
            && restored is not null, "Cache deserialization must succeed on matching identity and SHA-256.");
        Check.Assert(restored!.AssemblyIdentity == original.AssemblyIdentity, "AssemblyIdentity mismatch after round-trip.");
        Check.Assert(restored.ImageSha256 == original.ImageSha256, "ImageSha256 mismatch after round-trip.");
        Check.Assert(restored.DelegateTypeNames.SequenceEqual(original.DelegateTypeNames), "DelegateTypeNames mismatch after round-trip.");

        // Validate an author assembly using the deserialized evidence directly.
        var author = fixture.Author();
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(author, [], Contract, Allow, [restored]);

        // Fail closed on identity or SHA-256 mismatch.
        Check.Assert(!TrustedDelegateProvider.TryDeserializeCache(bytes, original.AssemblyIdentity, new string('0', 64), out _),
            "Mismatched SHA-256 must be rejected.");
        Check.Assert(!TrustedDelegateProvider.TryDeserializeCache(bytes, "Other, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", original.ImageSha256, out _),
            "Mismatched identity must be rejected.");

        // Fail closed on truncation and corruption.
        Check.Assert(!TrustedDelegateProvider.TryDeserializeCache(bytes.AsSpan(0, bytes.Length / 2), original.AssemblyIdentity, original.ImageSha256, out _),
            "Truncated payload must be rejected.");
        var corrupted = (byte[])bytes.Clone();
        corrupted[0] ^= 0xFF;
        Check.Assert(!TrustedDelegateProvider.TryDeserializeCache(corrupted, original.AssemblyIdentity, original.ImageSha256, out _),
            "Corrupted magic header must be rejected.");
    }

    private static void ParallelMethodValidationLargeAssembly()
    {
        using var fixture = new Fixture();
        // Build an assembly with >300 methods to trigger intra-assembly parallel validation (>=256 threshold),
        // mixing ordinary methods, locals, exception regions, and trusted delegate construction.
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("public static class LargeEntry {");
        sb.AppendLine("    static Task<bool> Handle(object sender, object value) => Task.FromResult(true);");
        sb.AppendLine("    public static Trusted.Callbacks.Callback<object> Make() => Handle;");
        for (int i = 0; i < 320; i++)
        {
            sb.AppendLine($"    public static int M{i}(int x) {{ var list = new List<int>(); try {{ for (int k = 0; k < x; k++) list.Add(k + {i}); }} catch (InvalidOperationException) {{ return -1; }} return list.Count; }}");
        }
        sb.AppendLine("}");
        var validImage = fixture.Author(sb.ToString());
        fixture.Validate(validImage, Allow);
        // Also verify ValidateWithPreparedDelegateClosure against the prebuilt closure.
        using var pe = new PEReader(new MemoryStream(validImage, writable: false));
        var validId = pe.GetMetadataReader().GetAssemblyDefinition().GetAssemblyName().FullName!;
        var closure = GameplayCapabilityPolicy.PrepareDelegateClosure([validId], [fixture.Evidence], [validImage]);
        GameplayCapabilityPolicy.ValidateWithPreparedDelegateClosure(validImage, [validId], Contract, Allow, closure, allowReflectionTypeTokens: true);

        // Now add two disallowed methods in known order (first at M001_Bad, second at M300_Bad)
        // using System.IntPtr in signature (rejected during method signature validation) and verify
        // that the FIRST failing method in metadata order is reported deterministically.
        var badSb = new System.Text.StringBuilder();
        badSb.AppendLine("using System;");
        badSb.AppendLine("public static class LargeBadEntry {");
        for (int i = 0; i < 320; i++)
        {
            if (i == 12)
                badSb.AppendLine("    public static IntPtr FirstBad(int x) => IntPtr.Zero;");
            else if (i == 290)
                badSb.AppendLine("    public static IntPtr SecondBad(int x) => IntPtr.Zero;");
            else
                badSb.AppendLine($"    public static int Ok{i}(int x) => x + {i};");
        }
        badSb.AppendLine("}");
        var badImage = fixture.Author(badSb.ToString());
        var ex = Check.Throws<InvalidDataException>(() => fixture.Validate(badImage, Allow));
        Check.Assert(ex.Message.Contains("method=FirstBad", StringComparison.Ordinal),
            "Expected first failing method in metadata order (FirstBad), got: " + ex.Message);
    }

}
