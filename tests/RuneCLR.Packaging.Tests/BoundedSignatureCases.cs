using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class BoundedSignatureCases
{
    private static string Contract => typeof(RuneCLR.IMapScript).Assembly.FullName!;
    private static readonly RuleBasedApiAccessPolicy Allow = new(ApiPolicyDefault.Allow, []);

    internal static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Compiler-generated 180-output record Deconstruct admits long MethodDef and MemberRef signatures", RecordDeconstruct);
        yield return ("Compiler-generated managed generic call admits a long MethodSpec", MethodInstantiation);
        yield return ("Trusted delegate evidence admits a wide managed Invoke signature", WideDelegate);
        yield return ("Signature preflight rejects malformed counts, excess depth, trailing data and unsafe forms", RejectedShapes);
    }

    private static void RecordDeconstruct()
    {
        const int count = 180;
        var fields = Join(count, i => $"Slot<int> V{i}");
        var arguments = Join(count, i => "out _");
        var provider = Compile("SignatureProvider", $"public struct Slot<T> {{ }} public record struct Response({fields});");
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "SignatureProvider.dll");
        File.WriteAllBytes(path, provider);
        var caller = Compile("SignatureCaller", $"public static class Entry {{ public static void Read(Response r) => r.Deconstruct({arguments}); }}", path);

        using var providerPe = new PEReader(new MemoryStream(provider));
        var providerMetadata = providerPe.GetMetadataReader();
        var definition = providerMetadata.MethodDefinitions.Select(providerMetadata.GetMethodDefinition)
            .Single(method => providerMetadata.StringComparer.Equals(method.Name, "Deconstruct"));
        var signature = providerMetadata.GetBlobReader(definition.Signature);
        var definitionSize = signature.Length;
        _ = signature.ReadSignatureHeader();
        Check.Assert(definitionSize > 512 && signature.ReadCompressedInteger() == count, "Expected a wide record MethodDef.");

        using var callerPe = new PEReader(new MemoryStream(caller));
        var callerMetadata = callerPe.GetMetadataReader();
        var reference = callerMetadata.MemberReferences.Select(callerMetadata.GetMemberReference)
            .Single(member => callerMetadata.StringComparer.Equals(member.Name, "Deconstruct"));
        var referenceSize = callerMetadata.GetBlobReader(reference.Signature).Length;
        Check.Assert(referenceSize > 512, "Expected the cross-assembly call to produce a wide MemberRef.");

        GameplayCapabilityPolicy.ValidateWithApiPolicy(provider, [], Contract, Allow);
        GameplayCapabilityPolicy.ValidateWithApiPolicy(caller, [AssemblyName.GetAssemblyName(path).FullName!], Contract, Allow);
        Console.WriteLine($"  Deconstruct: {count} outputs, MethodDef {definitionSize} B, MemberRef {referenceSize} B");
    }

    private static void MethodInstantiation()
    {
        const int count = 180;
        var parameters = Join(count, i => $"T{i}");
        var arguments = Join(count, _ => "Box<int[]>");
        var image = Compile("SignatureInstantiation", $$"""
            public class Box<T> { }
            public static class Entry
            {
                public static void Called<{{parameters}}>() { }
                public static void Call() => Called<{{arguments}}>();
            }
            """);
        using var pe = new PEReader(new MemoryStream(image));
        var metadata = pe.GetMetadataReader();
        var method = metadata.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(1));
        var signature = metadata.GetBlobReader(method.Signature);
        var size = signature.Length;
        _ = signature.ReadSignatureHeader();
        Check.Assert(size > 512 && signature.ReadCompressedInteger() == count, "Expected a wide MethodSpec.");
        GameplayCapabilityPolicy.ValidateWithApiPolicy(image, [], Contract, Allow);
        Console.WriteLine($"  MethodSpec: {count} arguments, {size} B");
    }

    private static void WideDelegate()
    {
        const int count = 180;
        var parameters = Join(count, i => $"int[][][] p{i}");
        var provider = Compile("WideDelegateProvider", $"public delegate void WideCallback({parameters});");
        using var pe = new PEReader(new MemoryStream(provider));
        var metadata = pe.GetMetadataReader();
        var invoke = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition)
            .Single(method => metadata.StringComparer.Equals(method.Name, "Invoke"));
        var signature = metadata.GetBlobReader(invoke.Signature);
        var size = signature.Length;
        _ = signature.ReadSignatureHeader();
        Check.Assert(size > 512 && signature.ReadCompressedInteger() == count, "Expected a wide delegate Invoke.");
        var evidence = TrustedDelegateProvider.Create(provider, "WideCallback");
        Check.Assert(evidence.DelegateTypeNames is ["WideCallback"], "The selected delegate evidence was missing.");
        Console.WriteLine($"  Trusted delegate Invoke: {count} parameters, {size} B");
    }

    private static void RejectedShapes()
    {
        Reject(SignatureKind.Method, [0, 0x80], "Invalid compressed integer");
        Reject(SignatureKind.Method, [0, 0x80, 0, 1], "Non-canonical compressed integer");
        Reject(SignatureKind.Method, [0, 0x90, 0x01, 1], "Signature count");
        Reject(SignatureKind.Method, [0, 1, 1], "Invalid signature");
        Reject(SignatureKind.Method, [0, 0, 1, 0x08], "Trailing signature");
        Reject(SignatureKind.Method, [0, 1, 1, .. Enumerable.Repeat((byte)0x1d, 65), 0x08], "type nesting");
        Reject(SignatureKind.Method, [0, 1, 1, 0x0f, 0x08], "Pointer signatures");
        Reject(SignatureKind.Method, [0x05, 0, 1], "calling convention");
        Reject(SignatureKind.Method, [0, 0, 1, 0x08], "Trailing signature", memberReference: true);
        Reject(SignatureKind.MethodSpecification, [0x0a, 1, 0x08, 0x08], "Trailing signature");
        Reject(SignatureKind.MethodSpecification, [0x0a, 2, 0x08, 0x08], "target arity");
    }

    private static void Reject(SignatureKind kind, byte[] signature, string message, bool memberReference = false)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("SignatureProbe.dll"),
            metadata.GetOrAddGuid(new Guid("e4e32f02-224a-461b-89df-37fb80b4c996")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("SignatureProbe"), new Version(1, 0), default, default, default, default);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var probe = metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract,
            default, metadata.GetOrAddString("Probe"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        byte[] methodSignature = kind == SignatureKind.MethodSpecification ? [0x30, 1, 0, 1] : memberReference ? [0x20, 0, 1] : signature;
        var method = metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Abstract,
            MethodImplAttributes.IL, metadata.GetOrAddString("Target"), metadata.GetOrAddBlob(methodSignature),
            -1, MetadataTokens.ParameterHandle(1));
        if (memberReference)
            metadata.AddMemberReference(probe, metadata.GetOrAddString("Target"), metadata.GetOrAddBlob(signature));
        if (kind == SignatureKind.MethodSpecification)
        {
            metadata.AddGenericParameter(method, GenericParameterAttributes.None, metadata.GetOrAddString("T"), 0);
            metadata.AddMethodSpecification(method, metadata.GetOrAddBlob(signature));
        }

        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder(), flags: CorFlags.ILOnly);
        var image = new BlobBuilder();
        pe.Serialize(image);
        var error = Check.Throws<InvalidDataException>(() =>
            GameplayCapabilityPolicy.ValidateWithApiPolicy(image.ToArray(), [], Contract, Allow));
        Check.Assert(error.Message.Contains(message, StringComparison.OrdinalIgnoreCase), $"Expected '{message}', got '{error.Message}'.");
    }

    private static string Join(int count, Func<int, string> element) => string.Join(", ", Enumerable.Range(0, count).Select(element));

    private static byte[] Compile(string name, string source, string? dependency = null)
    {
        // Use this optional reference-pack path to check the same source against an author target.
        var references = Environment.GetEnvironmentVariable("RUNECLR_SIGNATURE_TEST_REFS") is { Length: > 0 } referenceDirectory
            ? Directory.GetFiles(referenceDirectory, "*.dll")
            : CompilerFixture.ApprovedReferences();
        if (dependency is not null) references = references.Append(dependency).ToArray();
        var result = SourceCompiler.Compile(name, [new("Signature.cs", source)], references);
        Check.Assert(result.Succeeded, string.Join(" | ", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }
}
