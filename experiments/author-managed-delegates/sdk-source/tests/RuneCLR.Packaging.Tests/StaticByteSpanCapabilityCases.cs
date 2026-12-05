using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class StaticByteSpanCapabilityCases
{
    private static readonly IApiAccessPolicy Allow = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow, []);
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("ByteSpan: safe UTF8 literal syntax, non-ASCII, embedded zero and byte collections", Normal);
        yield return ("ByteSpan: explicit API constructor denial still wins", Policy);
        foreach (var kind in new[] { "oversize", "negative", "dynamic", "mutable", "ordinary", "rva", "truncated", "callvirt", "wrong-local", "unused", "signature", "type", "identity", "branch", "branch-operand", "eh" })
        { var captured = kind; yield return ("ByteSpan: rejects " + kind, () => Mutant(captured)); }
    }
    private static byte[] Compile(string source)
    {
        var result = SourceCompiler.Compile("StaticByteSpanControl", [new("Control.cs", source)], CompilerFixture.ApprovedReferences());
        Check.Assert(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }
    private static void Validate(byte[] image, IApiAccessPolicy? policy = null, bool reflection = false)
        => GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(image,
            [ManagedAssemblyInspector.Inspect(image).AssemblyName], typeof(RuneCLR.IMapScript).Assembly.FullName!, policy ?? Allow,
            allowReflectionTypeTokens: reflection);
    private static byte[] Image(bool eh = false) => Compile(eh ? """
        public static class Control { public static int Ordinary;
          public static int Run(bool b) { try { System.ReadOnlySpan<byte> s="literal-data-longer-than-eight"u8; return s[0]; }
          catch(System.Exception) when(b) { return 0; } } }
        """ : """
        public static class Control { public static int Ordinary;
          public static int Run(bool b) { if(b)return 1;
            System.ReadOnlySpan<byte> s="literal-data-longer-than-eight"u8; return s[0]; } }
        """);
    private static void Normal()
    {
        Validate(Image()); Validate(Image(true));
        Validate(Compile("public static class Control { public static System.ReadOnlySpan<byte> Run() => \"literal-by-newobj\"u8; }"));
        foreach (var literal in new[] { "\"\"u8", "\"a\"u8", "\"火球é\"u8", "\"a\\0b\"u8", "\"line\\nnext\"u8" })
            Validate(Compile("public static class Control { public static int Run() { System.ReadOnlySpan<byte> s=" + literal + ";return s.Length; } }"));
        Validate(Compile("public static class Control { public static int Run() { System.ReadOnlySpan<byte> s=[1,2,3,4];return s[1]; } }"));
    }
    private static void Policy()
    {
        var policy = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new("no-byte-span-ctor", ApiRuleEffect.Exclude, TypeName:"System.ReadOnlySpan`1", MemberName:".ctor")]);
        Check.Assert(Check.Throws<InvalidDataException>(() => Validate(Image(), policy)).Message.Contains("no-byte-span-ctor"), "API denial must win");
    }
    private static int BlobAt(PEReader pe, MetadataReader md, BlobHandle h)
    {
        int length = md.GetBlobBytes(h).Length;
        return pe.PEHeaders.MetadataStartOffset + md.GetHeapMetadataOffset(HeapIndex.Blob) + MetadataTokens.GetHeapOffset(h) + (length < 128 ? 1 : length < 16384 ? 2 : 4);
    }
    private static void Mutant(string kind)
    {
        var image = Image(kind == "eh"); Validate(image);
        using var pe = new PEReader(new MemoryStream(image)); var md = pe.GetMetadataReader();
        var method = md.MethodDefinitions.Select(md.GetMethodDefinition).Single(m => md.GetString(m.Name) == "Run");
        var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
        int site = Enumerable.Range(0, il.Length - 11).Single(i => il[i] == 0x7f && il[i + 5] == 0x1f && il[i + 7] is 0x73 or 0x28);
        var field = (FieldDefinitionHandle)MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(site + 1, 4)));
        var constructor = md.GetMemberReference((MemberReferenceHandle)MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(site + 8, 4))));
        var section = pe.PEHeaders.SectionHeaders.Single(s => method.RelativeVirtualAddress >= s.VirtualAddress && method.RelativeVirtualAddress < s.VirtualAddress + s.SizeOfRawData);
        int methodAt = section.PointerToRawData + method.RelativeVirtualAddress - section.VirtualAddress;
        int header = (image[methodAt] & 3) == 2 ? 1 : (BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(methodAt, 2)) >> 12) * 4;
        int at = methodAt + header + site; var changed = (byte[])image.Clone();
        switch(kind)
        {
            case "oversize": changed[at + 6] = 127; break;
            case "negative": changed[at + 6] = 255; break;
            case "dynamic": changed[at + 5] = 0x02; changed[at + 6] = 0x00; break;
            case "mutable":
                int flags = pe.PEHeaders.MetadataStartOffset + md.GetTableMetadataOffset(TableIndex.Field) + (MetadataTokens.GetRowNumber(field) - 1) * md.GetTableRowSize(TableIndex.Field);
                BinaryPrimitives.WriteUInt16LittleEndian(changed.AsSpan(flags, 2), (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(changed.AsSpan(flags, 2)) & ~(ushort)FieldAttributes.InitOnly)); break;
            case "ordinary":
                var ordinary = md.FieldDefinitions.Single(h => md.GetFieldDefinition(h).GetRelativeVirtualAddress() == 0);
                BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(at + 1, 4), MetadataTokens.GetToken(ordinary)); break;
            case "rva": case "truncated":
                int rvaAt = pe.PEHeaders.MetadataStartOffset + md.GetTableMetadataOffset(TableIndex.FieldRva);
                int rva = md.GetFieldDefinition(field).GetRelativeVirtualAddress();
                var data = pe.PEHeaders.SectionHeaders.Single(s => rva >= s.VirtualAddress && rva < s.VirtualAddress + s.SizeOfRawData);
                BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(rvaAt, 4), kind == "rva" ? int.MaxValue : data.VirtualAddress + data.SizeOfRawData - 2); break;
            case "callvirt": changed[at + 7] = 0x6f; break;
            case "wrong-local": Check.Assert(il[site - 2] == 0x12, "ldloca.s expected"); changed[at - 1] = 255; break;
            case "unused": Array.Clear(changed, at, 12); break;
            case "signature": changed[BlobAt(pe, md, constructor.Signature)] = 0x30; break;
            case "type":
                var parent = md.GetTypeSpecification((TypeSpecificationHandle)constructor.Parent);
                changed[BlobAt(pe, md, parent.Signature) + md.GetBlobBytes(parent.Signature).Length - 1] = 0x08; break;
            case "identity":
                var span = md.TypeReferences.Single(h => md.GetString(md.GetTypeReference(h).Name) == "ReadOnlySpan`1");
                var reference = md.GetAssemblyReference((AssemblyReferenceHandle)md.GetTypeReference(span).ResolutionScope);
                changed[BlobAt(pe, md, reference.PublicKeyOrToken)] ^= 1; break;
            case "branch": case "branch-operand":
                int branch = Enumerable.Range(0, site - 1).First(i => il[i] is 0x2c or 0x2d);
                changed[methodAt + header + branch + 1] = (byte)(site + (kind == "branch" ? 7 : 2) - branch - 2); break;
            case "eh":
                int dataAt = (methodAt + header + il.Length + 3) & ~3; bool fat = (changed[dataAt] & 0x40) != 0; int clause = dataAt + 4;
                if (fat) { int start = BinaryPrimitives.ReadInt32LittleEndian(changed.AsSpan(clause + 4, 4)); BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(clause + 8, 4), site + 7 - start); }
                else { int start = BinaryPrimitives.ReadUInt16LittleEndian(changed.AsSpan(clause + 2, 2)); changed[clause + 4] = (byte)(site + 7 - start); } break;
            default: throw new Exception(kind);
        }
        Check.Throws<InvalidDataException>(() => Validate(changed));
        Check.Throws<InvalidDataException>(() => Validate(changed, reflection:true));
    }
}
