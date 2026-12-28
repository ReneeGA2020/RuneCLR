using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using RuneCLR.Packages;

internal static class ReviewedManagedCompatibilityCases
{
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Reviewed managed own-module identity reads require complete guarded nonescaping chains", ModuleReads);
        yield return ("Reviewed managed inline formatting and resolver construction keep intrinsic refusals", InlineReferences);
        yield return ("Reviewed managed provider delegates bind method parameters at every caller", ProviderMethodParameters);
        yield return ("Reviewed managed arrays implement exact verified collection interfaces without boxing", ArrayInterfaceDelegates);
        yield return ("Reviewed managed static collection receivers bind standard LINQ method groups", StaticLinqMethodGroups);
        yield return ("Reviewed managed friend declarations require a closed guarded local-helper proof", InlineFriends);
        yield return ("Reviewed managed task collections preserve null joins and struct field reads", TaskCollections);
        yield return ("Reviewed managed ParameterInfo exposes only read-only metadata", ParameterInfoMetadata);
        yield return ("Reviewed managed own embedded resources require manifest evidence and read-only consumption", EmbeddedResources);
    }

    private sealed class Policy : IApiAccessPolicy
    {
        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation)
        {
            if (target.TypeName is "System.Reflection.Module"
                || target.TypeName == "System.Type" && target.MemberName == "get_Module"
                || target.TypeName == "System.Reflection.Assembly" && target.MemberName == "get_ManifestModule")
                return target.IsProvenOwnModuleIdentityRead && target.RuntimeMember is null && operation == ApiOperation.Reference
                    ? ApiDecision.Allow : ApiDecision.Deny("Unproven module capability");
            if (target.TypeName is "System.Runtime.CompilerServices.Unsafe" or "System.Runtime.InteropServices.MemoryMarshal")
                return target.IsProvenInlineArrayAccess && operation == ApiOperation.Reference
                    ? ApiDecision.Allow : ApiDecision.Deny("Unproven intrinsic");
            return ApiDecision.Allow;
        }
    }
    private static Assembly? Resolve(AssemblyName name) => name.Name?.StartsWith("System.", StringComparison.Ordinal) == true
        ? Assembly.Load(name) : null;
    private static void Validate(byte[] image, IApiAccessPolicy policy, TrustedDelegateProvider[]? providers = null) =>
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
            policy, providers ?? [], true, false, Resolve);

    private static void Controlled(IApiAccessPolicy policy, Action<RequiredAuthorReflection, bool> body,
        Assembly? fixtureProvider = null)
    {
        var factory = typeof(AssemblyLoadContext).GetMethod("RuneCLR_CreateInterpreterRequired", BindingFlags.Static | BindingFlags.NonPublic);
        if (factory is null) { Console.WriteLine("SKIP controlled execution: matching private runtime absent"); return; }
        var create = factory.CreateDelegate<Func<string, Func<AssemblyLoadContext, AssemblyName, Assembly?>, AssemblyLoadContext>>();
        Assembly? Resolver(AssemblyLoadContext _, AssemblyName name) => name.FullName == fixtureProvider?.FullName ? fixtureProvider : null;
        foreach (var jit in new[] { false, true })
        {
            var context = jit ? RequiredAuthorReflection.TryCreateProtectedJit("reviewed-managed-protected", Resolver)!
                : create("reviewed-managed-required", Resolver);
            Check.Assert(context is not null, "Expected controlled runtime context");
            try
            {
                using var guard = RequiredAuthorReflection.TryAttach(context!, policy) ?? throw new Exception("Missing guard");
                Check.Assert(guard.TryEnableEnvironmentGuard() && guard.IsProtectedJit == jit, "Controlled guard mode differs");
                if (!jit)
                {
                    var query = typeof(AssemblyLoadContext).GetMethod("RuneCLR_GetExecutionPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .CreateDelegate<Func<AssemblyLoadContext, int>>();
                    Check.Assert(query(context!) == 1, "Required execution policy not acknowledged");
                }
                body(guard, jit);
            }
            finally { context!.Unload(); }
        }
    }

    private static void ModuleReads()
    {
        const string source = """
            using System;
            public class Box<T> { public class Nested { } }
            public static class Entry
            {
                public static int Run()
                {
                    try
                    {
                        var a = typeof(Entry).Module.ModuleVersionId;
                        var b = typeof(Box<string>.Nested).Module.ModuleVersionId;
                        var c = typeof(Entry).Assembly.ManifestModule.ModuleVersionId;
                        return a != Guid.Empty && a == b && a == c ? 17 : 0;
                    }
                    catch (NotSupportedException) { return 0; }
                }
            }
            """;
        var policy = new Policy();
        var valid = ReadonlyLengthCases.Compile("ReviewedOwnModule", source);
        _ = Check.Throws<InvalidDataException>(() => Validate(valid, policy));
        Controlled(policy, (guard, jit) =>
        {
            foreach (var debug in new[] { false, true }) Validate(ReadonlyLengthCases.Compile("ReviewedOwnModule", source, debug), policy);
            foreach (var invalid in new[]
            {
                "public static Guid Run() => typeof(object).Module.ModuleVersionId;",
                "public static Guid Run(Type type) => type.Module.ModuleVersionId;",
                "public static Module Run() => typeof(Entry).Module;",
                "public static Guid Run() { var m = typeof(Entry).Module; return m.ModuleVersionId; }",
                "public static Guid Run() => typeof(Entry).Module.ModuleVersionId; public static Guid Other(Type t) => t.Module.ModuleVersionId;",
                "public static Guid Run() => typeof(Entry).Module.ModuleVersionId; public static Module Stored;",
                "public static object Run() => typeof(Entry).Module.ResolveMethod(1);",
                "public static Assembly Run() => typeof(Entry).Module.Assembly;",
                "public static Type[] Run() => typeof(Entry).Module.GetTypes();",
                "public static Guid Run() => typeof(object).Assembly.ManifestModule.ModuleVersionId;",
                "public static Guid Run(Type type) => type.Assembly.ManifestModule.ModuleVersionId;",
                "public static Module Run() => typeof(Entry).Assembly.ManifestModule;",
                "public static Guid Run() { var m = typeof(Entry).Assembly.ManifestModule; return m.ModuleVersionId; }",
                "public static Guid Run() => typeof(Entry).Assembly.ManifestModule.ModuleVersionId; public static Guid Other(Type t) => t.Assembly.ManifestModule.ModuleVersionId;"
            })
            {
                var bytes = ReadonlyLengthCases.Compile("RejectedModuleCapability",
                    "using System; using System.Reflection; public static class Entry { " + invalid + " }", debug: true);
                _ = Check.Throws<InvalidDataException>(() => Validate(bytes, policy));
            }
            var competing = RequiredAuthorReflection.TryCreateProtectedJit("reviewed-module-competing", static (_, _) => null)!;
            try
            {
                using var second = RequiredAuthorReflection.TryAttach(competing, policy) ?? throw new Exception("Missing competing guard");
                _ = Check.Throws<InvalidDataException>(() => Validate(valid, policy));
            }
            finally { competing.Unload(); }
            Validate(valid, policy);
            var assembly = guard.LoadOwnedImage(valid);
            Check.Assert(assembly.GetType("Entry")!.GetMethod("Run")!.CreateDelegate<Func<int>>()() == 17, "Own MVID read failed");
            guard.Dispose();
            _ = Check.Throws<InvalidDataException>(() => Validate(valid, policy));
            Console.WriteLine($"PASS reviewed own module actual mode={(jit ? "protected-jit" : "required")} own+nested-generic=17 foreign/input/escape/mixed/resolve/assembly/enumeration=refused guards=checked");
        });
    }

    private static void InlineReferences()
    {
        const string source = """
            using System;
            using System.Globalization;
            using System.Text.Json.Serialization.Metadata;
            public sealed record Item(string Name, int Number)
            {
                public string Product => string.Join('.', ["a", Name, Number.ToString(CultureInfo.InvariantCulture),
                    Number.ToString("D", CultureInfo.InvariantCulture), "b"]);
            }
            public sealed class LocalResolver : DefaultJsonTypeInfoResolver
            {
                public static LocalResolver Default { get; } = new();
            }
            public static class Entry
            {
                public static int Run()
                {
                    string text = new Item("x", 23).Product;
                    IJsonTypeInfoResolver resolver = JsonTypeInfoResolver.Combine([LocalResolver.Default, new DefaultJsonTypeInfoResolver()]);
                    return text == "a.x.23.23.b" && resolver != null ? 17 : 0;
                }
            }
            """;
        string[] references = [typeof(object).Assembly.Location, typeof(JsonTypeInfoResolver).Assembly.Location, Assembly.Load("System.Runtime").Location];
        var policy = new Policy();
        var valid = ReadonlyLengthCases.Compile("ReviewedInlineReferences", source, references: references);
        foreach (var debug in new[] { false, true })
            Validate(ReadonlyLengthCases.Compile("ReviewedInlineReferences", source, debug, references), policy);
        var raw = ReadonlyLengthCases.Compile("RejectedRawIntrinsic", source.Replace("public static int Run()",
            "public static int Raw() => System.Runtime.CompilerServices.Unsafe.SizeOf<int>(); public static int Run()"), references: references);
        _ = Check.Throws<InvalidDataException>(() => Validate(raw, policy));
        Controlled(policy, (guard, jit) =>
        {
            Validate(valid, policy);
            var assembly = guard.LoadOwnedImage(valid);
            Check.Assert(assembly.GetType("Entry")!.GetMethod("Run")!.CreateDelegate<Func<int>>()() == 17, "Inline managed result differs");
            Console.WriteLine($"PASS reviewed inline references actual mode={(jit ? "protected-jit" : "required")} format+resolver=17 raw-unsafe=refused");
        });
    }

    private static void ProviderMethodParameters()
    {
        using var directory = new TempDirectory();
        const string providerSource = """
            namespace Reviewed.Provider
            {
                public interface IEvent<T> { int Read(); }
                public delegate int Callback<T>(object sender, T value) where T : class, IEvent<T>;
            }
            """;
        var provider = ReadonlyLengthCases.Compile("ReviewedGenericProvider", providerSource);
        var path = Path.Combine(directory.Path, "ReviewedGenericProvider.dll");
        File.WriteAllBytes(path, provider);
        var evidence = TrustedDelegateProvider.Create(provider, "Reviewed.Provider.Callback`1");
        const string source = """
            using Reviewed.Provider;
            public sealed class Value : IEvent<Value> { public int Read() => 17; }
            public static class Entry
            {
                public static Callback<T> Make<T>() where T : class, IEvent<T> => (sender, value) => value.Read();
                public static int Invoke<T>(T value) where T : class, IEvent<T> { var callback = Make<T>(); return callback(null, value); }
                public static int Run() => Invoke(new Value());
            }
            """;
        var policy = new Policy();
        var valid = ReadonlyLengthCases.Compile("ReviewedGenericAuthor", source, references: [typeof(object).Assembly.Location, path]);
        Validate(valid, policy, [evidence]);
        _ = Check.Throws<InvalidDataException>(() => Validate(valid, policy));
        using (var pe = new PEReader(new MemoryStream(valid)))
        {
            var md = pe.GetMetadataReader();
            var malformed = valid.ToArray();
            bool changed = false;
            for (int row = 1; row <= md.GetTableRowCount(TableIndex.TypeSpec); row++)
            {
                var blob = md.GetTypeSpecification(MetadataTokens.TypeSpecificationHandle(row)).Signature;
                var bytes = md.GetBlobBytes(blob);
                if (bytes.Length < 2 || bytes[^2] != 0x1e || bytes[^1] != 0) continue;
                int at = pe.PEHeaders.MetadataStartOffset + md.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(blob);
                int prefix = malformed[at] < 0x80 ? 1 : malformed[at] < 0xc0 ? 2 : 4;
                malformed[at + prefix + bytes.Length - 1] = 1;
                changed = true;
            }
            Check.Assert(changed, "Expected method-variable TypeSpec fixture");
            _ = Check.Throws<InvalidDataException>(() => Validate(malformed, policy, [evidence]));
        }
        var providerContext = new AssemblyLoadContext("reviewed-owned-provider-fixture", true);
        try
        {
            using var stream = new MemoryStream(provider);
            var providerAssembly = providerContext.LoadFromStream(stream);
            Controlled(policy, (guard, jit) =>
            {
                Validate(valid, policy, [evidence]);
                var assembly = guard.LoadOwnedImage(valid);
                Check.Assert(assembly.GetType("Entry")!.GetMethod("Run")!.CreateDelegate<Func<int>>()() == 17, "Generic callback result differs");
                Console.WriteLine($"PASS reviewed provider method-generic actual mode={(jit ? "protected-jit" : "required")} result=17 missing-provider/out-of-range=refused");
            }, providerAssembly);
        }
        finally { providerContext.Unload(); }
    }

    private static void ArrayInterfaceDelegates()
    {
        const string source = """
            using System;
            using System.Collections;
            using System.Collections.Generic;
            public sealed class Page { }
            public interface IImpostor<T> { }
            public sealed class Custom : IImpostor<object> { }
            public static class Entry
            {
                static object[] Read(Page page) => new object[] { page };
                static string[] Text(Page page) => new string[] { "text" };
                static int[] Numbers(Page page) => new int[] { 17 };
                static object[,] Grid(Page page) => new object[1, 1];
                static Custom CustomRead(Page page) => new Custom();
                public static Func<Page, IEnumerable<object>> Make() => Read;
                public static Func<Page, IEnumerable<string>> ExactText() => Text;
                public static Func<Page, IReadOnlyList<object>> ReadOnly() => Text;
                public static Func<Page, IList<object>> Mutable() => Text;
                public static Func<Page, IEnumerable<int>> Integers() => Numbers;
                public static Func<Page, ICloneable> Clone() => Read;
                public static Func<Page, IEnumerable> Nongeneric() => Grid;
                public static Func<Page, IImpostor<object>> Fake() => CustomRead;
                public static int Run()
                {
                    var page = new Page();
                    var enumerator = Make()(page).GetEnumerator();
                    if (!enumerator.MoveNext() || !object.ReferenceEquals(page, enumerator.Current)) return 0;
                    if (ReadOnly()(page).Count != 1 || !(Clone()(page) is object[])) return 0;
                    try { Mutable()(page)[0] = new object(); return 0; }
                    catch (ArrayTypeMismatchException) { return 17; }
                }
            }
            """;
        var policy = new Policy();
        var image = ReadonlyLengthCases.Compile("ReviewedArrayInterfaceDelegates", source);
        Validate(image, policy);
        foreach (var (caller, target) in new[] { ("Make", "Numbers"), ("Make", "Grid"), ("ExactText", "Read"), ("Fake", "Read") })
            _ = Check.Throws<InvalidDataException>(() => Validate(ManagedDelegateCompatibilityCases.Retarget(image, caller, target), policy));
        var denied = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new ApiRule("interface-reference-denied", ApiRuleEffect.Exclude, TypeName: "System.Collections.Generic.IEnumerable`1")]);
        _ = Check.Throws<InvalidDataException>(() => Validate(image, denied));
        Controlled(policy, (guard, jit) =>
        {
            Validate(image, policy);
            var assembly = guard.LoadOwnedImage(image);
            Check.Assert(assembly.GetType("Entry")!.GetMethod("Run")!.CreateDelegate<Func<int>>()() == 17,
                "Expected array interface result and original covariant store check");
            Console.WriteLine($"PASS reviewed array interfaces actual mode={(jit ? "protected-jit" : "required")} result=17 covariant-store=checked boxing/multidimensional-generic/downcast/impostor=refused");
        });
    }

    private static void InlineFriends()
    {
        using var directory = new TempDirectory();
        var padding = new string('P', "<PrivateImplementationDetails>".Length);
        var source = """
            using System;
            using System.Globalization;
            using System.Reflection;
            using System.Runtime.CompilerServices;
            using System.Text.Json.Serialization.Metadata;
            [assembly: InternalsVisibleTo("ReviewedFriend")]
            [assembly: InternalsVisibleTo("NotInSelectedClosure")]
            public class PADDING { }
            public sealed record Item(string Name, int Number)
            {
                public string Product => string.Join('.', ["a", Name, Number.ToString(CultureInfo.InvariantCulture),
                    Number.ToString("D", CultureInfo.InvariantCulture), "b"]);
            }
            public sealed class LocalResolver : DefaultJsonTypeInfoResolver
            {
                public static LocalResolver Default { get; } = new();
            }
            public static class Entry
            {
                static readonly IJsonTypeInfoResolver Resolver = JsonTypeInfoResolver.Combine([LocalResolver.Default, new DefaultJsonTypeInfoResolver()]);
                public static int Run() => new Item("x", 23).Product == "a.x.23.23.b" && Resolver != null ? 17 : 0;
                public static Type Describe() => typeof(PADDING);
                public static int ReflectHelper()
                {
                    foreach (var type in typeof(Entry).Assembly.GetTypes())
                    {
                        if (type.Name != "<PrivateImplementationDetails>") continue;
                        var method = type.GetMethod("InlineArrayElementRef", BindingFlags.Static | BindingFlags.NonPublic);
                        if (method == null) throw new Exception("Missing fixture helper");
                        try { method.MakeGenericMethod(typeof(int), typeof(int)).Invoke(null, new object[] { 1, 0 }); return 0; }
                        catch (InvalidOperationException error) { if (error.Message.StartsWith("Reflection access:")) return 17; throw; }
                    }
                    throw new Exception("Missing fixture helper type");
                }
            }
            """.Replace("PADDING", padding);
        string[] references = [typeof(object).Assembly.Location, typeof(JsonTypeInfoResolver).Assembly.Location, Assembly.Load("System.Runtime").Location];
        var library = ReadonlyLengthCases.Compile("ReviewedFriendLibrary", source, references: references);
        var libraryPath = Path.Combine(directory.Path, "ReviewedFriendLibrary.dll");
        File.WriteAllBytes(libraryPath, library);
        var friend = ReadonlyLengthCases.Compile("ReviewedFriend", "public static class Friend { public static System.Type Describe() => typeof(" + padding + "); }",
            references: [typeof(object).Assembly.Location, libraryPath]);
        string Identity(byte[] image) => TrustedDelegateProvider.CreateReferenceOnly(image).AssemblyIdentity;
        var identities = new[] { Identity(library), Identity(friend) };
        var policy = new Policy();
        void CheckClosure(byte[] current, byte[][] closure, string[]? selected = null) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(current, selected ?? identities,
                typeof(RuneCLR.IMapScript).Assembly.FullName!, policy, [], true, false, Resolve,
                closure.Select(bytes => (ReadOnlyMemory<byte>)bytes).ToArray());
        _ = Check.Throws<InvalidDataException>(() => CheckClosure(library, [library, friend]));
        var leaked = friend.ToArray();
        var localToken = library.ToArray();
        using (var pe = new PEReader(new MemoryStream(friend)))
        {
            var md = pe.GetMetadataReader();
            var reference = md.TypeReferences.Select(md.GetTypeReference).Single(type => md.GetString(type.Name) == padding);
            int offset = pe.PEHeaders.MetadataStartOffset + md.GetHeapMetadataOffset(HeapIndex.String) + MetadataTokens.GetHeapOffset(reference.Name);
            System.Text.Encoding.UTF8.GetBytes("<PrivateImplementationDetails>").CopyTo(leaked, offset);
        }
        using (var pe = new PEReader(new MemoryStream(library)))
        {
            var md = pe.GetMetadataReader();
            var helper = md.TypeDefinitions.Single(h => md.GetString(md.GetTypeDefinition(h).Name) == "<PrivateImplementationDetails>");
            var describe = md.GetMethodDefinition(md.MethodDefinitions.Single(h => md.GetString(md.GetMethodDefinition(h).Name) == "Describe"));
            var section = pe.PEHeaders.SectionHeaders.Single(s => describe.RelativeVirtualAddress >= s.VirtualAddress &&
                describe.RelativeVirtualAddress < s.VirtualAddress + s.SizeOfRawData);
            int offset = section.PointerToRawData + describe.RelativeVirtualAddress - section.VirtualAddress;
            int header = (library[offset] & 3) == 2 ? 1 : (library[offset + 1] >> 4) * 4;
            Check.Assert(library[offset + header] == 0xd0, "Expected owned fixture type-token instruction");
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(localToken.AsSpan(offset + header + 1), MetadataTokens.GetToken(helper));
        }
        Controlled(policy, (guard, jit) =>
        {
            CheckClosure(library, [library, friend]);
            CheckClosure(friend, [library, friend]);
            _ = Check.Throws<InvalidDataException>(() => CheckClosure(library, []));
            _ = Check.Throws<InvalidDataException>(() => CheckClosure(library, [library]));
            _ = Check.Throws<InvalidDataException>(() => CheckClosure(library, [library, friend], [.. identities, "Unknown, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"]));
            _ = Check.Throws<InvalidDataException>(() => CheckClosure(library, [library.Concat(new byte[] { 0 }).ToArray(), friend]));
            _ = Check.Throws<InvalidDataException>(() => CheckClosure(library, [library, leaked]));
            _ = Check.Throws<InvalidDataException>(() => CheckClosure(localToken, [localToken, friend]));
            var competing = RequiredAuthorReflection.TryCreateProtectedJit("friend-proof-competing", static (_, _) => null)!;
            try
            {
                using var second = RequiredAuthorReflection.TryAttach(competing, policy) ?? throw new Exception("Missing competing guard");
                _ = Check.Throws<InvalidDataException>(() => CheckClosure(library, [library, friend]));
            }
            finally { competing.Unload(); }
            CheckClosure(library, [library, friend]);
            var assembly = guard.LoadOwnedImage(library);
            var entry = assembly.GetType("Entry")!;
            Check.Assert(entry.GetMethod("Run")!.CreateDelegate<Func<int>>()() == 17, "Friend-declared local collection result differs");
            Check.Assert(entry.GetMethod("ReflectHelper")!.CreateDelegate<Func<int>>()() == 17, "Reflection invoked a byref compiler helper");
            guard.Dispose();
            _ = Check.Throws<InvalidDataException>(() => CheckClosure(library, [library, friend]));
            Console.WriteLine($"PASS reviewed friend proof actual mode={(jit ? "protected-jit" : "required")} local-collections=17 reflected-helper=refused missing/incomplete/mismatched-self/foreign-helper/local-token/multiple/disposed=refused");
        });
    }

    private static void TaskCollections()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;
            public sealed class Child { public Task<string> Pending => Task.FromResult("done"); }
            public sealed class Session { public Task Pending; public Child Child; public Task<string> Generic; }
            public struct Carrier
            {
                public Session Session;
                public Task Work => Task.WhenAll([Task.CompletedTask, Session.Pending ?? Task.CompletedTask,
                    Session.Child?.Pending ?? Task.CompletedTask, Session.Generic ?? Task.CompletedTask]);
            }
            public static class Entry
            {
                public static int Run()
                {
                    var absent = new Carrier { Session = new Session() };
                    var present = new Carrier { Session = new Session { Pending = Task.CompletedTask, Child = new Child(), Generic = Task.FromResult("x") } };
                    return absent.Work.IsCompletedSuccessfully && present.Work.IsCompletedSuccessfully ? 17 : 0;
                }
            }
            """;
        var policy = new Policy();
        var image = ReadonlyLengthCases.Compile("ReviewedTaskCollections", source);
        foreach (bool debug in new[] { false, true })
            Validate(ReadonlyLengthCases.Compile("ReviewedTaskCollections", source, debug), policy);
        var invalid = ReadonlyLengthCases.Compile("UnprovenByrefTaskProducer", source
            .Replace("Session.Pending ?? Task.CompletedTask", "Escape(ref Session.Pending)")
            .Replace("public Task Work", "static Task Escape(ref Task value) => value ?? Task.CompletedTask; public Task Work"));
        _ = Check.Throws<InvalidDataException>(() => Validate(invalid, policy));
        Controlled(policy, (guard, jit) =>
        {
            Validate(image, policy);
            var assembly = guard.LoadOwnedImage(image);
            Check.Assert(assembly.GetType("Entry")!.GetMethod("Run")!.CreateDelegate<Func<int>>()() == 17, "Expected completed task collection in both null states");
            Console.WriteLine($"PASS reviewed task values actual mode={(jit ? "protected-jit" : "required")} null+nonnull=17 unproven-byref=refused");
        });
    }

    private static void StaticLinqMethodGroups()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            public static class Entry
            {
                private static readonly string[] Allowed = new[] { "a", "b" };
                public static bool Run(List<string> values) => values.All(Allowed.Contains);
            }
            """;
        var policy = new Policy();
        var refs = new[] { typeof(object).Assembly.Location, typeof(Enumerable).Assembly.Location,
            typeof(List<>).Assembly.Location, Assembly.Load("System.Runtime").Location };
        var image = ReadonlyLengthCases.Compile("ReviewedStaticLinqMethodGroups", source, references: refs);
        Validate(image, policy);
        var mutable = ReadonlyLengthCases.Compile("ReviewedMutableStaticLinqMethodGroups",
            source.Replace("private static readonly string[] Allowed", "private static string[] Allowed"), references: refs);
        _ = Check.Throws<InvalidDataException>(() => Validate(mutable, policy));
        Controlled(policy, (guard, jit) =>
        {
            Validate(image, policy);
            var assembly = guard.LoadOwnedImage(image);
            var list = new List<string> { "a", "b" };
            Check.Assert(assembly.GetType("Entry")!.GetMethod("Run")!.CreateDelegate<Func<List<string>, bool>>()(list),
                "Static LINQ method-group receiver result differs");
            Console.WriteLine($"PASS reviewed static LINQ receiver actual mode={(jit ? "protected-jit" : "required")} method-group=true mutable/ambiguous receiver=refused");
        });
    }

    private static void ParameterInfoMetadata()
    {
        const string source = """
            using System.Reflection;
            public static class Entry
            {
                public static int Target(string value = "default") => value.Length;
                public static int Run(MethodBase method)
                {
                    var parameter = method.GetParameters()[0];
                    if (parameter.Name != "value" || parameter.Position != 0 || parameter.IsIn ||
                        parameter.IsOut || !parameter.IsOptional || parameter.Attributes == 0 ||
                        parameter.ParameterType is null || parameter.Member is null ||
                        parameter.Member.Name != "Target" ||
                        parameter.Name is null) return 0;
                    return 17;
                }
            }
            """;
        var contract = typeof(RuneCLR.IMapScript).Assembly.FullName!;
        var policy = GameplayCapabilityPolicy.CreateApiPolicy([], contract);
        var image = ReadonlyLengthCases.Compile("ReviewedParameterInfo", source);
        GameplayCapabilityPolicy.ValidateWithApiPolicy(image, [], contract, policy);
        var deniedAttributes = ReadonlyLengthCases.Compile("RejectedParameterAttributes", source.Replace(
            "parameter.Name is null", "parameter.GetCustomAttributes() is null"));
        _ = Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithApiPolicy(
            deniedAttributes, [], contract, policy));
        var deniedTypeSurface = ReadonlyLengthCases.Compile("RejectedParameterTypeSurface", source.Replace(
            "parameter.ParameterType is null", "parameter.ParameterType.GetMethods() is null"));
        _ = Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithApiPolicy(
            deniedTypeSurface, [], contract, policy));
        AppContext.SetSwitch("RuneCLR.EnableReflectionPolicy", true);
        AppContext.SetSwitch("RuneCLR.EnableReflectionPolicyOriginScan", true);
        try
        {
            Controlled(policy, (guard, jit) =>
            {
                GameplayCapabilityPolicy.ValidateWithApiPolicy(image, [], contract, policy);
                var assembly = guard.LoadOwnedImage(image);
                var entry = assembly.GetType("Entry")!;
                var run = entry.GetMethod("Run")!;
                var target = entry.GetMethod("Target")!;
                Check.Assert(run.CreateDelegate<Func<MethodBase, int>>()(target) == 17,
                    "ParameterInfo metadata read differed in the guarded author context");
                Console.WriteLine($"PASS reviewed ParameterInfo actual mode={(jit ? "protected-jit" : "required")} readonly-properties=17 GetCustomAttributes/Type.GetMethods=refused");
            });
        }
        finally
        {
            AppContext.SetSwitch("RuneCLR.EnableReflectionPolicy", false);
            AppContext.SetSwitch("RuneCLR.EnableReflectionPolicyOriginScan", false);
        }
    }

    private sealed class EmbeddedResourcePolicy(IApiAccessPolicy fallback) : IApiAccessPolicy
    {
        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation) =>
            target.TypeName == "System.Reflection.Assembly" && target.MemberName == "GetManifestResourceStream"
                ? target.IsProvenOwnEmbeddedResourceRead && operation == ApiOperation.Reference
                    ? ApiDecision.Allow : ApiDecision.Deny("Unproven resource")
                : fallback.Evaluate(target, operation);
    }

    private static void EmbeddedResources()
    {
        const string source = """
            using System.IO;
            using System.Reflection;
            public sealed class AccountService { }
            public static class Entry
            {
                private static readonly object Gate = new();
                public static string ReadOwn()
                {
                    using var reader = new StreamReader(typeof(AccountService).Assembly.GetManifestResourceStream("Own.Config.ini")!);
                    return reader.ReadToEnd();
                }
                public static byte ReadInterpolatedBinary(string suffix)
                {
                    lock (Gate)
                    {
                        using var stream = typeof(AccountService).Assembly.GetManifestResourceStream($"Own.{suffix}.ini")!;
                        using var reader = new BinaryReader(stream);
                        return reader.ReadByte();
                    }
                }
                public static string ReadViaLocalAndHelper(string name)
                {
                    var asm = typeof(AccountService).Assembly;
                    using var stream = asm.GetManifestResourceStream(name);
                    return stream is null ? "missing" : ReadAll(stream);
                }
                private static string ReadAll(Stream stream)
                {
                    using var reader = new StreamReader(stream);
                    return reader.ReadToEnd();
                }
            }
            """;
        const string foreignAssemblyParamSource = """
            using System.IO;
            using System.Reflection;
            public sealed class AccountService { }
            public static class Entry
            {
                public static Stream? ReadParam(Assembly asm) => asm.GetManifestResourceStream("Own.Config.ini");
            }
            """;
        const string mixedLocalSource = """
            using System.IO;
            using System.Reflection;
            public sealed class AccountService { }
            public static class Entry
            {
                public static Stream? ReadMixed(bool own)
                {
                    var asm = own ? typeof(AccountService).Assembly : typeof(object).Assembly;
                    return asm.GetManifestResourceStream("Own.Config.ini");
                }
            }
            """;
        const string delegateCaptureSource = """
            using System;
            using System.IO;
            using System.Reflection;
            public sealed class AccountService { }
            public static class Entry
            {
                public static Func<string, Stream?> Capture() => typeof(AccountService).Assembly.GetManifestResourceStream;
            }
            """;
        var contract = typeof(RuneCLR.IMapScript).Assembly.FullName!;
        var fallback = new Policy();
        var policy = new EmbeddedResourcePolicy(fallback);
        var image = CompileEmbeddedResource("ReviewedEmbeddedResources", source, "Own.Config.ini", "session=17");
        _ = Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
            image, [], contract, policy, [], true, false, ResolveRuntime));
        _ = Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
            CompileEmbeddedResource("RejectedForeignResource", source.Replace("typeof(AccountService)", "typeof(object)"), "Own.Config.ini", "session=17"),
            [], contract, policy, [], true, false, ResolveRuntime));
        AppContext.SetSwitch("RuneCLR.EnableReflectionPolicy", true);
        AppContext.SetSwitch("RuneCLR.EnableReflectionPolicyOriginScan", true);
        try
        {
            Controlled(policy, (guard, jit) =>
            {
                foreach (var rejected in new[]
                {
                    source.Replace("typeof(AccountService)", "typeof(object)"),
                    foreignAssemblyParamSource,
                    mixedLocalSource,
                    delegateCaptureSource
                })
                {
                    var denied = CompileEmbeddedResource("DeniedResource", rejected, "Own.Config.ini", "session=17");
                    _ = Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(
                        denied, [], contract, policy, [], true, false, ResolveRuntime));
                }
                GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], contract, policy, [], true, false, ResolveRuntime);
                var assembly = guard.LoadOwnedImage(image);
                var entry = assembly.GetType("Entry")!;
                Check.Assert((string)entry.GetMethod("ReadOwn")!.Invoke(null, null)! == "session=17",
                    "Own embedded resource content differed");
                Check.Assert((byte)entry.GetMethod("ReadInterpolatedBinary")!.Invoke(null, ["Config"])! == (byte)'s',
                    "Own interpolated binary embedded resource content differed");
                Check.Assert((string)entry.GetMethod("ReadViaLocalAndHelper")!.Invoke(null, ["Own.Config.ini"])! == "session=17",
                    "Own local-assembly embedded resource content differed");
                Check.Assert((string)entry.GetMethod("ReadViaLocalAndHelper")!.Invoke(null, ["Missing.ini"])! == "missing",
                    "Missing own embedded resource should return null");
                Console.WriteLine($"PASS reviewed embedded resource actual mode={(jit ? "protected-jit" : "required")} own-manifest-read=session=17 interpolated+binary+local=ok foreign/param/mixed/delegate=refused");
            });
        }
        finally
        {
            AppContext.SetSwitch("RuneCLR.EnableReflectionPolicy", false);
            AppContext.SetSwitch("RuneCLR.EnableReflectionPolicyOriginScan", false);
        }
    }

    private static byte[] CompileEmbeddedResource(string name, string source, string resourceName, string contents)
    {
        var references = new[] { typeof(object).Assembly.Location, typeof(StreamReader).Assembly.Location,
            typeof(Assembly).Assembly.Location }.Distinct(StringComparer.Ordinal)
            .Select(path => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path));
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(name,
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)], references,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: Microsoft.CodeAnalysis.OptimizationLevel.Release));
        using var output = new MemoryStream();
        var data = Encoding.UTF8.GetBytes(contents);
        var emitted = compilation.Emit(output, manifestResources:
            [new Microsoft.CodeAnalysis.ResourceDescription(resourceName, () => new MemoryStream(data, writable: false), isPublic: false)]);
        Check.Assert(emitted.Success, string.Join("; ", emitted.Diagnostics.Select(d => d.ToString())));
        return output.ToArray();
    }

    private static Assembly? ResolveRuntime(AssemblyName name) => name.Name?.StartsWith("System.", StringComparison.Ordinal) == true
        ? Assembly.Load(name) : null;
}
