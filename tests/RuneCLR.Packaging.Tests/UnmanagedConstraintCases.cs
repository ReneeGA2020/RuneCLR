using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class UnmanagedConstraintCases
{
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Unmanaged constraints are metadata evidence, never interop authority", MetadataOnly);
    }

    private static void MetadataOnly()
    {
        byte[] Compile(string source)
        {
            var result = SourceCompiler.Compile("UnmanagedConstraintFixture", [new("Constraint.cs", source)], [typeof(object).Assembly.Location]);
            Check.Assert(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message))); return result.Assembly!;
        }
        var policy = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new ApiRule("no-interop-marker-as-api", ApiRuleEffect.Exclude, TypeName: "System.Runtime.InteropServices.UnmanagedType"),
             new ApiRule("no-native-memory", ApiRuleEffect.Exclude, TypeName: "System.Runtime.InteropServices.NativeMemory")]);
        void Validate(byte[] image) => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [],
            typeof(RuneCLR.IMapScript).Assembly.FullName!, policy, [], true, false,
            name => name.Name?.StartsWith("System.", StringComparison.Ordinal) == true ? Assembly.Load(name) : null);
        const string valid = "public static class Entry { public static int Read<T>() where T : unmanaged => 7; }";
        var bytes = Compile(valid); Validate(bytes);
        foreach (var extra in new[]
        {
            "public static System.Runtime.InteropServices.UnmanagedType Return() => default;",
            "public static object Token() => typeof(System.Runtime.InteropServices.UnmanagedType);",
            "public static object Box() => (System.Runtime.InteropServices.UnmanagedType)1;"
        })
            _ = Check.Throws<InvalidDataException>(() => Validate(Compile(valid + " public static class Escape { " + extra + " }")));
        using var pe = new PEReader(new MemoryStream(bytes)); var md = pe.GetMetadataReader();
        var constraint = md.GetGenericParameterConstraint(MetadataTokens.GenericParameterConstraintHandle(1));
        var blob = md.GetTypeSpecification((TypeSpecificationHandle)constraint.Type).Signature;
        int offset = pe.PEHeaders.MetadataStartOffset + md.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(blob);
        var encoded = md.GetBlobReader(blob); Check.Assert(encoded.Length < 128 && bytes[offset + 1] == 0x1f, "Expected standard required marker");
        var optional = (byte[])bytes.Clone(); optional[offset + 1] = 0x20;
        _ = Check.Throws<InvalidDataException>(() => Validate(optional));
        var marker = md.CustomAttributes.Select(h => md.GetCustomAttribute(h)).First(a =>
            a.Constructor.Kind == HandleKind.MemberReference &&
            md.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent is { Kind: HandleKind.TypeReference } type &&
            md.StringComparer.Equals(md.GetTypeReference((TypeReferenceHandle)type).Name, "IsUnmanagedAttribute"));
        int attributeOffset = pe.PEHeaders.MetadataStartOffset + md.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(marker.Value);
        var missingMarker = (byte[])bytes.Clone(); missingMarker[attributeOffset + 1] = 0;
        _ = Check.Throws<InvalidDataException>(() => Validate(missingMarker));
    }
}
