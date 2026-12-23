using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class ManagedDelegateCompatibilityCases
{
    private static readonly string Core = typeof(object).Assembly.Location;
    private static readonly IApiAccessPolicy Allow = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow, []);

    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Managed delegates accept readonly references and preserve unknown modifier rejection", ReadonlyReferences);
        yield return ("Managed delegates support method-group reference conversions across local hierarchies", ReferenceConversions);
        yield return ("Managed delegates support generic interface variance and array covariance without boxing", GenericConversions);
        yield return ("Standard BCL delegate targets use the same signature and policy checks as owned delegates", StandardTargets);
        yield return ("Private delegate definitions use owned images without acquiring provider trust", PrivateDefinitions);
        yield return ("Private delegate image identities reject missing, duplicate and conflicting evidence", InvalidPrivateEvidence);
        yield return ("Delegate signature compatibility rejects unrelated references and byref substitution", InvalidSignatures);
        yield return ("Ordinary closure, event, generic and multicast lowering remains supported", CompilerLowering);
        yield return ("Verified framework nested generic delegates support actual weak-table callback creation", FrameworkNestedDelegates);
        yield return ("Runtime delegate signatures require one verified type across framework versions", RuntimeDelegateVersions);
        yield return ("Reference-only providers prove interface conversions without selecting delegates", ReferenceOnlyProviders);
        yield return ("A host-authorized callback factory remains an explicit capability with checked API access", AuthorizedFactory);
    }

    private static byte[] Compile(string name, string source, params string[] extraReferences)
    {
        var result = SourceCompiler.Compile(name, [new("Fixture.cs", source)], [Core, .. extraReferences]);
        Check.Assert(result.Succeeded, string.Join(" | ", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }

    private static void Validate(byte[] image, IApiAccessPolicy? policy = null) =>
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
            policy ?? Allow, [], true, true);

    private static void Reject(Action action, string reason)
    {
        var error = Check.Throws<InvalidDataException>(action);
        Check.Assert(error.Message.Contains(reason, StringComparison.OrdinalIgnoreCase), error.Message);
    }

    private static void Execute(byte[] image)
    {
        var context = new AssemblyLoadContext("managed-delegate-compatibility", true);
        try
        {
            using var stream = new MemoryStream(image);
            var assembly = context.LoadFromStream(stream);
            Check.Assert((int)assembly.GetType("Entry")!.GetMethod("Run")!.Invoke(null, null)! == 11, "Delegate result mismatch");
        }
        finally { context.Unload(); }
    }

    private static void ReadonlyReferences()
    {
        var image = Compile("ReadonlyDelegates", """
            public delegate int Update(ref int x, in int y, out int z);
            public delegate ref readonly int View(in int x);
            public static class Entry
            {
                static int Add(ref int x, in int y, out int z) { z=x+y; return ++x; }
                static ref readonly int Read(in int x) => ref x;
                public static int Run() { Update f=Add; View g=Read; int x=2,y=5; return f(ref x,in y,out var z)+g(in z)+1; }
            }
            """);
        _ = ManagedAssemblyInspector.Inspect(image);
        Validate(image);
        Execute(image);
        var evidence = TrustedDelegateProvider.Create(image, "Update", "View");
        Check.Assert(evidence.DelegateTypeNames.Length == 2, "Provider and owned definitions must share the readonly decoder");
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        var modifier = reader.TypeReferences.Select(reader.GetTypeReference).Single(t => reader.GetString(t.Name) == "InAttribute");
        var offset = pe.PEHeaders.MetadataStartOffset + reader.GetHeapMetadataOffset(HeapIndex.String) + MetadataTokens.GetHeapOffset(modifier.Name);
        var malformed = image.ToArray();
        malformed[offset] = (byte)'X';
        Reject(() => Validate(malformed), "modifier");
    }

    private static void ReferenceConversions()
    {
        var image = Compile("ReferenceDelegates", """
            public interface IRoot { }
            public class Base : IRoot { }
            public sealed class Derived : Base { }
            public delegate object Text(string value);
            public delegate IRoot Convert(Derived value);
            public static class Entry
            {
                static string Read(object value) => "ok";
                static Derived Cast(IRoot value) => (Derived)value;
                public static int Run() { Text text=Read; Convert convert=Cast; return text("x").Equals("ok") && convert(new Derived()) is Derived ? 11 : 0; }
            }
            """);
        Validate(image);
        Execute(image);
    }

    private static void GenericConversions()
    {
        var image = Compile("GenericReferenceDelegates", """
            public interface IBox<out T> { T Read(); }
            public sealed class Box<T> : IBox<T> { public T Read() => default; }
            public interface IPair<out A,out B> { }
            public class Base { }
            public sealed class Derived : Base { }
            public sealed class Pair<T> : IPair<T,T> { }
            public delegate IBox<object> Convert(Box<string> value);
            public delegate IPair<Base,Base> PairConvert();
            public delegate object[] ArrayConvert(string[] value);
            public static class Entry
            {
                static IBox<string> Cast(IBox<object> value) => (IBox<string>)value;
                static string[] ArrayCast(object[] value) => (string[])value;
                static Pair<Derived> MakePair() => new Pair<Derived>();
                public static int Run() { Convert f=Cast; ArrayConvert g=ArrayCast; PairConvert p=MakePair; return f(new Box<string>()) is IBox<object> && g(new string[0]).Length==0 && p() is IPair<Base,Base> ? 11 : 0; }
            }
            """);
        Validate(image);
        Execute(image);
        var valueTypes = Compile("NoDelegateBoxing", """
            public interface IBox<out T> { }
            public sealed class Box<T> : IBox<T> { }
            public delegate IBox<object> Callback();
            public static class Entry
            {
                static IBox<object> Good()=>new Box<object>();
                static IBox<int> Wrong()=>new Box<int>();
                public static Callback Make()=>Good;
            }
            """);
        Reject(() => Validate(Retarget(valueTypes, "Make", "Wrong")), "handler signature");
    }

    private static void StandardTargets()
    {
        foreach (var source in new[]
        {
            "public static class Entry { static int Handle()=>11; public static int Run() { System.Func<int> f=Handle; return f(); } }",
            "public delegate int Callback(); public static class Entry { static int Handle()=>11; public static int Run() { Callback f=Handle; return f(); } }"
        })
        {
            var image = Compile("TargetDelegates", source);
            Validate(image);
            var deny = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
                [new ApiRule("handler-denied", ApiRuleEffect.Exclude, TypeName: "Entry", MemberName: "Handle")]);
            Reject(() => Validate(image, deny), "handler-denied");
        }
        var standard = Compile("StandardSignature", """
            public static class Entry
            {
                static void Good(int x) { }
                static void Wrong(string x) { }
                public static System.Action<int> Make() => Good;
            }
            """);
        Reject(() => Validate(Retarget(standard, "Make", "Wrong")), "handler signature");
    }

    private static void PrivateDefinitions()
    {
        using var directory = new TempDirectory();
        var dependency = Compile("PrivateCallbacks", """
            public interface IRoot { }
            public sealed class Item : IRoot { }
            public delegate IRoot Callback(Item value);
            public static class Library { public static Item Read(IRoot value) => (Item)value; }
            """);
        var path = Path.Combine(directory.Path, "PrivateCallbacks.dll");
        File.WriteAllBytes(path, dependency);
        var author = Compile("PrivateCaller", "public static class Entry { public static Callback Make()=>Library.Read; }", path);
        var identity = ManagedAssemblyInspector.Inspect(dependency).AssemblyName;
        void ValidateCaller(IApiAccessPolicy policy) => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(author,
            [identity], typeof(RuneCLR.IMapScript).Assembly.FullName!, policy, [], true, true, null, [dependency]);
        Validate(dependency);
        ValidateCaller(Allow);
        var denied = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new ApiRule("private-target-denied", ApiRuleEffect.Exclude, TypeName: "Library", MemberName: "Read")]);
        Reject(() => ValidateCaller(denied), "private-target-denied");
        Reject(() => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(author, [identity], typeof(RuneCLR.IMapScript).Assembly.FullName!,
            Allow, [], true, true), "IntPtr");
    }

    private static void InvalidPrivateEvidence()
    {
        var image = Compile("PrivateDefinition", "public delegate int Callback(int value);");
        var identity = ManagedAssemblyInspector.Inspect(image).AssemblyName;
        var caller = Compile("DefinitionCaller", "public static class Entry { public static int Run()=>11; }");
        void WithImages(string[] identities, ReadOnlyMemory<byte>[] images, TrustedDelegateProvider[] providers) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(caller, identities, typeof(RuneCLR.IMapScript).Assembly.FullName!,
                Allow, providers, true, true, null, images);
        Reject(() => WithImages([], [image], []), "identities");
        Reject(() => WithImages([identity], [image, image], []), "unique");
        Reject(() => WithImages([identity], [image], [TrustedDelegateProvider.Create(image, "Callback")]), "trusted providers");
    }

    private static void InvalidSignatures()
    {
        var image = Compile("ByRefExactness", """
            public delegate ref object View(ref object value);
            public static class Entry
            {
                static ref object Good(ref object value)=>ref value;
                static ref string Wrong(ref string value)=>ref value;
                public static View Make()=>Good;
            }
            """);
        Validate(image);
        Reject(() => Validate(Retarget(image, "Make", "Wrong")), "handler signature");
        var readonlyReturn = Compile("ReadonlyReturnDirection", """
            public delegate ref int Callback();
            public static class Entry
            {
                static int value;
                static ref int Good()=>ref value;
                static ref readonly int Wrong()=>ref value;
                public static Callback Make()=>Good;
            }
            """);
        Validate(readonlyReturn);
        Reject(() => Validate(Retarget(readonlyReturn, "Make", "Wrong")), "handler signature");
    }

    internal static byte[] Retarget(byte[] image, string caller, string target)
    {
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        var method = reader.MethodDefinitions.Select(reader.GetMethodDefinition).Single(m => reader.GetString(m.Name) == caller);
        var replacement = reader.MethodDefinitions.Single(h => reader.GetString(reader.GetMethodDefinition(h).Name) == target);
        var body = pe.GetMethodBody(method.RelativeVirtualAddress);
        var il = body.GetILBytes()!;
        var index = Enumerable.Range(0, il.Length - 1).Single(i => il[i] == 0xfe && il[i + 1] == 0x06);
        var section = pe.PEHeaders.SectionHeaders.Single(s => method.RelativeVirtualAddress >= s.VirtualAddress && method.RelativeVirtualAddress < s.VirtualAddress + s.SizeOfRawData);
        var offset = section.PointerToRawData + method.RelativeVirtualAddress - section.VirtualAddress;
        var header = (image[offset] & 3) == 2 ? 1 : (image[offset + 1] >> 4) * 4;
        var copy = image.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(offset + header + index + 2, 4), MetadataTokens.GetToken(replacement));
        return copy;
    }

    private static void CompilerLowering()
    {
        var image = Compile("CompilerDelegates", """
            public delegate int Callback(int value);
            public static class Box<T> { public static T Echo(T value)=>value; public static T Read(T value) { System.Func<T,T> f=Echo; return f(value); } }
            public static class Entry
            {
                static event System.Action Changed;
                public static int Run()
                {
                    int value=0; System.Action first=()=>value++; System.Action second=()=>value+=2;
                    System.Action chain=first; chain+=second; chain-=first;
                    Changed+=chain; Changed(); Changed-=chain;
                    int Read(int x)=>x+value; Callback callback=Read;
                    return callback(Box<int>.Read(9));
                }
            }
            """, Assembly.Load("System.Threading").Location);
        Validate(image);
        Execute(image);
    }

    private static void ReferenceOnlyProviders()
    {
        using var directory = new TempDirectory();
        const string contract = "public interface IItem {} public delegate int Callback();";
        var api = Compile("Items", contract);
        var apiPath = Path.Combine(directory.Path, "Items.dll");
        File.WriteAllBytes(apiPath, api);
        var implementation = Compile("Implementations", """
            public sealed class Item : IItem {}
            public struct Value : IItem {}
            public sealed class Unrelated {}
            """, apiPath);
        var implPath = Path.Combine(directory.Path, "Implementations.dll");
        File.WriteAllBytes(implPath, implementation);
        var author = Compile("Consumer", """
            public static class Entry
            {
                static Item Read() => new Item();
                static IItem General() => Read();
                static Value Box() => default;
                static Unrelated Other() => new Unrelated();
                public static System.Func<IItem> Make() => Read;
                public static System.Func<Item> Exact() => Read;
            }
            """, apiPath, implPath);
        var source = TrustedDelegateProvider.CreateReferenceOnly(implementation);
        var target = TrustedDelegateProvider.CreateReferenceOnly(api);
        Check.Assert(target.DelegateTypeNames.IsEmpty, "Type relationships must not select any delegate.");
        void Inspect(byte[] image, params TrustedDelegateProvider[] providers) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
                Allow, providers, true, true);
        Inspect(author, source, target);
        Reject(() => Inspect(author, source), "handler signature");
        Reject(() => Inspect(author, target), "handler signature");
        var impostor = TrustedDelegateProvider.CreateReferenceOnly(Compile("OtherItems", contract));
        Reject(() => Inspect(author, source, impostor), "handler signature");
        Reject(() => Inspect(Retarget(author, "Make", "Other"), source, target), "handler signature");
        Reject(() => Inspect(Retarget(author, "Make", "Box"), source, target), "handler signature");
        Reject(() => Inspect(Retarget(author, "Exact", "General"), source, target), "handler signature");
        var callback = Compile("CallbackConsumer",
            "public static class Entry { public static Callback Make() => () => 11; }", apiPath);
        Reject(() => Inspect(callback, target), "IntPtr");
        Inspect(callback, TrustedDelegateProvider.Create(api, "Callback"));
    }

    private static void RuntimeDelegateVersions()
    {
        var library = typeof(System.Timers.ElapsedEventHandler).Assembly;
        var identity = library.GetName();
        var image = Compile("TimerCallback", """
            using System.Timers;
            public static class Entry
            {
                static int calls;
                static void Tick(object sender, ElapsedEventArgs args) => calls++;
                public static int Run()
                {
                    ElapsedEventHandler callback = Tick;
                    callback(null, null);
                    return calls == 1 ? 11 : 0;
                }
            }
            """, library.Location, Assembly.Load("System.Runtime").Location);
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        var reference = reader.AssemblyReferences.Single(h =>
            reader.GetString(reader.GetAssemblyReference(h).Name) == identity.Name);
        var offset = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.AssemblyRef)
            + (MetadataTokens.GetRowNumber(reference) - 1) * reader.GetTableRowSize(TableIndex.AssemblyRef);
        byte[] WithMajor(int major)
        {
            var copy = image.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(offset), checked((ushort)major));
            return copy;
        }
        var prior = WithMajor(identity.Version!.Major - 1);
        Assembly? Resolve(AssemblyName name) => name.Name == identity.Name ? library : null;
        void ValidateWith(byte[] bytes, Func<AssemblyName, Assembly?> resolver) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(bytes, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
                Allow, [], true, true, resolver);
        ValidateWith(prior, Resolve);
        Execute(prior);
        var earlier = WithMajor(identity.Version.Major - 2);
        ValidateWith(earlier, Resolve);
        Execute(earlier);
        Reject(() => ValidateWith(WithMajor(identity.Version.Major + 1), Resolve), "signature");
        Reject(() => ValidateWith(prior, _ => typeof(object).Assembly), "signature");
        Reject(() => ValidateWith(prior, n => n.Version == identity.Version ? null : Resolve(n)), "signature");
        var other = new AssemblyLoadContext("other-runtime", true);
        try
        {
            var duplicate = other.LoadFromAssemblyPath(library.Location);
            Reject(() => ValidateWith(prior, n => n.Version == identity.Version ? duplicate : Resolve(n)), "signature");
        }
        finally { other.Unload(); }
    }

    private static void FrameworkNestedDelegates()
    {
        var image = Compile("NestedFrameworkCallback", """
            using System.Runtime.CompilerServices;
            public static class Entry
            {
                static object Make(object key) => new object();
                public static int Run()
                {
                    var table=new ConditionalWeakTable<object,object>();
                    var key=new object();
                    var value=table.GetValue(key, Make);
                    return object.ReferenceEquals(value,table.GetValue(key, static _=>new object())) ? 11 : 0;
                }
            }
            """);
        Assembly? Resolve(AssemblyName request) => request.Name == typeof(object).Assembly.GetName().Name ? typeof(object).Assembly : null;
        void WithPolicy(IApiAccessPolicy policy, Func<AssemblyName, Assembly?>? resolver) =>
            GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
                policy, [], true, true, resolver);
        Reject(() => WithPolicy(Allow, null), "IntPtr");
        WithPolicy(Allow, Resolve);
        Execute(image);
        var denied = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new ApiRule("callback-target-denied", ApiRuleEffect.Exclude, TypeName: "Entry", MemberName: "Make")]);
        Reject(() => WithPolicy(denied, Resolve), "callback-target-denied");
        var deniedApi = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new ApiRule("weak-table-denied", ApiRuleEffect.Exclude, TypeName: "System.Runtime.CompilerServices.ConditionalWeakTable`2", MemberName: "GetValue")]);
        Reject(() => WithPolicy(deniedApi, Resolve), "weak-table-denied");
        Reject(() => WithPolicy(Allow, _ => typeof(RuneCLR.IMapScript).Assembly), "IntPtr");
    }

    private static void AuthorizedFactory()
    {
        using var directory = new TempDirectory();
        var provider = Compile("AuthorizedCallbacks", """
            public delegate int Callback();
            public static class Host
            {
                private static int Implementation()=>11;
                public static Callback GetCallback()=>Implementation;
            }
            """);
        var path = Path.Combine(directory.Path, "AuthorizedCallbacks.dll");
        File.WriteAllBytes(path, provider);
        var author = Compile("FactoryCaller", "public static class Entry { public static int Run()=>Host.GetCallback()(); }", path);
        var proof = TrustedDelegateProvider.Create(provider, "Callback");
        void WithPolicy(IApiAccessPolicy policy) => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(author, [],
            typeof(RuneCLR.IMapScript).Assembly.FullName!, policy, [proof], true, true);
        WithPolicy(Allow);
        // A trusted factory grants its callback implementation by contract. The factory API itself
        // and the delegate's usable signature remain subject to author capability policy.
        WithPolicy(new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new ApiRule("implementation-internal", ApiRuleEffect.Exclude, TypeName: "Host", MemberName: "Implementation")]));
        Reject(() => WithPolicy(new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new ApiRule("factory-denied", ApiRuleEffect.Exclude, TypeName: "Host", MemberName: "GetCallback")])), "factory-denied");
        Reject(() => WithPolicy(new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new ApiRule("invoke-denied", ApiRuleEffect.Exclude, TypeName: "Callback", MemberName: "Invoke")])), "invoke-denied");
        var context = new AssemblyLoadContext("authorized-callback-group", true);
        try
        {
            using var providerStream = new MemoryStream(provider);
            _ = context.LoadFromStream(providerStream);
            using var authorStream = new MemoryStream(author);
            var assembly = context.LoadFromStream(authorStream);
            Check.Assert((int)assembly.GetType("Entry")!.GetMethod("Run")!.Invoke(null, null)! == 11,
                "An authorized factory callback must execute");
        }
        finally { context.Unload(); }
    }
}
