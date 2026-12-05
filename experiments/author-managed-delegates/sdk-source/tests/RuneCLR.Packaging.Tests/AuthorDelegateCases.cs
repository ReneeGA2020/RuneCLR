using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class AuthorDelegateCases
{
    private static readonly RuleBasedApiAccessPolicy Allow = new(ApiPolicyDefault.Allow, []);
    private static readonly string Contract = typeof(RuneCLR.IMapScript).Assembly.FullName!;
    public const string Basic = """
        public delegate int Unary(int value);
        public static class Entry {
            public static int Target(int value) => value + 1;
            public static Unary Make() => new Unary(Target);
            public static int Run() => Make()(41);
        }
        """;
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Author delegate: static constructors and Invoke admitted by required host route", () => Validate(Compile(Basic)));
        yield return ("Author delegate: generic, event, closure, virtual and ref/out C# admitted", NormalCSharp);
        yield return ("Author delegate: strict and standard-only gates retain their scope", LegacyScope);
        yield return ("Author delegate: dangerous signatures, PInvoke and function pointers rejected", UnsafeSignatures);
        yield return ("Author delegate: forged metadata and native constructor signatures rejected", ForgedMetadata);
        yield return ("Author delegate: arbitrary addresses, wrong IL, branches and constructor calls rejected", UnsafeConstruction);
        yield return ("Author delegate: exact target, constructor and signature API policies remain effective", TargetPolicy);
        yield return ("Author delegate: reflection and native callback brokers stay denied by actual product policy", ProductBrokers);
        yield return ("Author delegate: normal method reference variance uses proven managed types", ReferenceVariance);
    }
    public static byte[] Compile(string source, bool allowUnsafe = false)
    {
        var result = SourceCompiler.Compile("AuthorDelegates", [new("Entry.cs", source)], [typeof(object).Assembly.Location], allowUnsafe);
        Check.Assert(result.Succeeded, string.Join(";", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }
    public static void Validate(byte[] image, IApiAccessPolicy? policy = null) =>
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], Contract, policy ?? Allow, [], true, false);
    private static void Reject(byte[] image, string fragment = "")
    {
        var error = Check.Throws<InvalidDataException>(() => Validate(image));
        Check.Assert(error.Message.Contains(fragment, StringComparison.OrdinalIgnoreCase), error.Message);
    }
    private static void NormalCSharp()
    {
        Validate(Compile("""
            public delegate T Transform<T>(T value);
            public delegate void Notice(object sender, int value);
            public delegate int RefCall(ref int value, out int copy);
            public class Entry {
                public event Notice Changed;
                public virtual int Target(int value) => value + 1;
                public Transform<int> Virtual() => Target;
                public static Transform<int> Closure(int offset) => value => value + offset;
                public static Transform<int> Lambda() => value => value * 2;
                public static T Identity<T>(T value) => value;
                public static Transform<int> Generic() => Identity<int>;
                public static Transform<T> Open<T>() => Identity<T>;
                public void Raise() { Notice n = (sender, value) => {}; Changed += n; Changed?.Invoke(this, 1); Changed -= n; }
                static int Ref(ref int value, out int copy) { copy = ++value; return value; }
                public static RefCall Refs() => Ref;
            }
            """));
    }
    private static void LegacyScope()
    {
        var image = Compile(Basic);
        Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithApiPolicy(image, [], Contract, Allow));
        Check.Throws<InvalidDataException>(() => GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(image, [], Contract, Allow));
    }
    private static void UnsafeSignatures()
    {
        foreach (var source in new[] {
            "public delegate System.IntPtr Bad(int x);", "public delegate void Bad(System.UIntPtr x);",
            "public unsafe delegate int* Bad(int* x);", "public unsafe delegate delegate*<int,int> Bad(int x);",
            "public static class E { [System.Runtime.InteropServices.DllImport(\"never\")] public static extern int Native(); }",
            "public unsafe class E { public static int Run(delegate*<int,int> p) => p(1); }"
        }) Reject(Compile(source, true));
    }
    private static void ForgedMetadata()
    {
        var image = Compile(Basic);
        Reject(PatchRow(image, TableIndex.TypeDef, "Unary", 0, bytes => bytes[1] &= 0xfe), "sealed");
        using var pe = new PEReader(new MemoryStream(image)); var r = pe.GetMetadataReader();
        var ctor = r.MethodDefinitions.First(h => r.GetString(r.GetMethodDefinition(h).Name) == ".ctor");
        Reject(PatchBlob(image, r.GetMethodDefinition(ctor).Signature, (bytes, at) => bytes[at + 4] = 0x08), "constructor");
        var reference = r.AssemblyReferences.Select(r.GetAssemblyReference).Single(a => r.GetString(a.Name) == "System.Private.CoreLib");
        Reject(PatchBlob(image, reference.PublicKeyOrToken, (bytes, at) => bytes[at] ^= 1));
        // Runtime flags on an unrelated class must never receive the delegate exception.
        Reject(Compile("public class Fake { public Fake(object value, System.IntPtr pointer) {} }"), "IntPtr");
    }
    private static void UnsafeConstruction()
    {
        var image = Compile(Basic);
        var (start, bytes) = Body(image, "Make");
        var position = Array.IndexOf(bytes, (byte)0x73);
        Check.Assert(position >= 6, "Fixture must have ldftn/newobj.");
        var call = (byte[])image.Clone(); call[start + position] = 0x28; Reject(call, "only newobj");
        var address = (byte[])image.Clone();
        // Replace six-byte ldftn with ldc.i4.1; conv.i; nops: pointer isn't a managed method producer.
        address[start + position - 6] = 0x17; address[start + position - 5] = 0xd3;
        Array.Fill(address, (byte)0, start + position - 4, 4); Reject(address, "ldftn");
        var branch = (byte[])image.Clone(); branch[start] = 0x2b; branch[start + 1] = (byte)(position - 2); Reject(branch);
        var invalid = (byte[])image.Clone(); invalid[start + position - 6] = 0xff; Reject(invalid);
        var virtualStatic = (byte[])image.Clone(); virtualStatic[start + position - 5] = 0x07; Reject(virtualStatic, "instance");
        using var pe = new PEReader(new MemoryStream(image)); var r = pe.GetMetadataReader();
        var run = r.MethodDefinitions.First(h => r.GetString(r.GetMethodDefinition(h).Name) == "Run");
        var wrongHandler = (byte[])image.Clone();
        BitConverter.GetBytes(MetadataTokens.GetToken(run)).CopyTo(wrongHandler, start + position - 4); Reject(wrongHandler, "signature");
    }
    private static void ProductBrokers()
    {
        var policy = new Sce.RuneClr.Client.AuthorFileAccessPolicy();
        foreach (var source in new[] {
            "public class E { public object Run(System.Delegate d) => d.DynamicInvoke(); }",
            "public class E { public System.Delegate Run(System.Type t, object x) => System.Delegate.CreateDelegate(t,x,\"Run\"); }",
            "public class E { public System.Delegate Run(System.Reflection.MethodInfo m, System.Type t) => m.CreateDelegate(t); }",
            "public class E { public object Run(System.Reflection.MethodInfo m) => m.Invoke(null, null); }",
            "public class E { public System.IntPtr Run(System.Delegate d) => System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(d); }"
        }) Check.Throws<InvalidDataException>(() => Validate(Compile(source), policy));
    }
    private static void ReferenceVariance()
    {
        Validate(Compile("""
            public delegate object Result(); public delegate void Accept(string value);
            public class Base {} public class Child : Base {}
            public delegate Base ParentResult();
            public static class E {
                public static string Text() => "ok"; public static void Object(object value) {}
                public static Child Create() => new Child();
                public static Result Covariant() => Text;
                public static Accept Contravariant() => Object;
                public static ParentResult LocalHierarchy() => Create;
            }
            """));
    }
    private static byte[] PatchBlob(byte[] image, BlobHandle blob, Action<byte[],int> edit)
    {
        using var pe = new PEReader(new MemoryStream(image)); var r = pe.GetMetadataReader();
        var length = r.GetBlobBytes(blob).Length;
        var at = pe.PEHeaders.MetadataStartOffset + r.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(blob) + (length < 128 ? 1 : length < 16384 ? 2 : 4);
        var clone = (byte[])image.Clone(); edit(clone, at); return clone;
    }
    private static void TargetPolicy()
    {
        var image = Compile(Basic);
        foreach (var rule in new[] {
            new ApiRule("target", ApiRuleEffect.Exclude, TypeName: "Entry", MemberName: "Target"),
            new ApiRule("ctor", ApiRuleEffect.Exclude, TypeName: "Unary", MemberName: ".ctor"),
            new ApiRule("type", ApiRuleEffect.Exclude, TypeName: "Unary")
        }) Check.Throws<InvalidDataException>(() => Validate(image, new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow, [rule])));
    }
    private static byte[] PatchRow(byte[] image, TableIndex table, string name, int delta, Action<byte[]> change)
    {
        using var pe = new PEReader(new MemoryStream(image)); var r = pe.GetMetadataReader();
        var row = r.TypeDefinitions.First(h => r.GetString(r.GetTypeDefinition(h).Name) == name);
        var offset = pe.PEHeaders.MetadataStartOffset + r.GetTableMetadataOffset(table) + (MetadataTokens.GetRowNumber(row) - 1) * r.GetTableRowSize(table) + delta;
        var clone = (byte[])image.Clone(); var part = clone.AsSpan(offset, 4).ToArray(); change(part); part.CopyTo(clone, offset); return clone;
    }
    internal static (int Start, byte[] Bytes) Body(byte[] image, string name)
    {
        using var pe = new PEReader(new MemoryStream(image)); var r = pe.GetMetadataReader();
        var method = r.GetMethodDefinition(r.MethodDefinitions.First(h => r.GetString(r.GetMethodDefinition(h).Name) == name));
        var section = pe.PEHeaders.SectionHeaders.First(s => method.RelativeVirtualAddress >= s.VirtualAddress && method.RelativeVirtualAddress < s.VirtualAddress + s.SizeOfRawData);
        var start = section.PointerToRawData + method.RelativeVirtualAddress - section.VirtualAddress;
        return (start + ((image[start] & 3) == 2 ? 1 : (image[start + 1] >> 4) * 4), pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!);
    }
}
