using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text.Json.Serialization.Metadata;
using RuneCLR.Packages;

internal static class ReviewedManagedCompatibilityCases
{
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Reviewed managed own-module identity reads require complete guarded nonescaping chains", ModuleReads);
        yield return ("Reviewed managed inline formatting and resolver construction keep intrinsic refusals", InlineReferences);
        yield return ("Reviewed managed provider delegates bind method parameters at every caller", ProviderMethodParameters);
    }

    private sealed class Policy : IApiAccessPolicy
    {
        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation)
        {
            if (target.TypeName is "System.Reflection.Module" || target.TypeName == "System.Type" && target.MemberName == "get_Module")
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
                        return a != Guid.Empty && a == b ? 17 : 0;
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
                "public static Type[] Run() => typeof(Entry).Module.GetTypes();"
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
            public sealed class Item { public int Number => 23; public string Name => "x"; }
            public static class Entry
            {
                public static int Run()
                {
                    var item = new Item();
                    string text = string.Join('.', ["a", item.Name, item.Number.ToString(CultureInfo.InvariantCulture),
                        item.Number.ToString("D", CultureInfo.InvariantCulture), "b"]);
                    IJsonTypeInfoResolver resolver = JsonTypeInfoResolver.Combine([new DefaultJsonTypeInfoResolver(), new DefaultJsonTypeInfoResolver()]);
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
}
