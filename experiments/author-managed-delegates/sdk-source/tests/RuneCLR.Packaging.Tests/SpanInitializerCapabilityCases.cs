using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RuneCLR.Compiler;
using RuneCLR.Packages;

// These controls inspect emitted metadata only, never load or execute author code.
internal static class SpanInitializerCapabilityCases
{
    private static readonly IApiAccessPolicy Allow = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow, []);
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("CreateSpan: constant primitives, local enum and custom collection builder", Normal);
        yield return ("CreateSpan: byte pointer-based lowering remains a separate denied case", PointerLowering);
        yield return ("CreateSpan: explicit target API denial still wins", TargetPolicy);
        yield return ("CreateSpan: consumer removal cannot expose a field handle", () => Mutant("escape"));
        yield return ("CreateSpan: repeated field token cannot escape", () => Mutant("repeat"));
        yield return ("CreateSpan: ordinary fields remain denied", () => Mutant("ordinary"));
        yield return ("CreateSpan: method tokens remain denied", () => Mutant("method"));
        yield return ("CreateSpan: mutable RVA fields remain denied", () => Mutant("mutable"));
        yield return ("CreateSpan: out-of-image RVA remains denied", () => Mutant("rva"));
        yield return ("CreateSpan: section-truncated RVA remains denied", () => Mutant("rva-truncated"));
        yield return ("CreateSpan: exact raw generic method signature required", () => Mutant("signature"));
        yield return ("CreateSpan: same-name untrusted BCL identities remain denied", () => Mutant("identity"));
        yield return ("CreateSpan: same-assembly wrong return type remains denied", () => Mutant("return-type"));
        yield return ("CreateSpan: same-assembly wrong parameter type remains denied", () => Mutant("parameter-type"));
        yield return ("CreateSpan: branch entry at consumer remains denied", () => Mutant("branch"));
        yield return ("CreateSpan: branch entry inside operand remains denied", () => Mutant("branch-operand"));
        yield return ("CreateSpan: wrong generic argument remains denied", () => Mutant("argument"));
        yield return ("CreateSpan: data size must be a whole number of elements", () => Mutant("width"));
        yield return ("CreateSpan: exception/filter boundary at consumer remains denied", () => Mutant("eh"));
    }
    private static byte[] Compile(string source)
    {
        var result = SourceCompiler.Compile("SpanInitializerControl", [new("Control.cs", source)], CompilerFixture.ApprovedReferences());
        Check.Assert(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }
    private static void Validate(byte[] image, IApiAccessPolicy? policy = null, bool reflection = false)
        => GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(image,
            [ManagedAssemblyInspector.Inspect(image).AssemblyName], typeof(RuneCLR.IMapScript).Assembly.FullName!, policy ?? Allow,
            allowReflectionTypeTokens: reflection);

    private static byte[] Image() => Compile("""
        public static class Control {
            public static int Ordinary;
            public static int Run(bool b) {
                int x=0; if (b) x++;
                System.ReadOnlySpan<int> s=[1,2,3,4]; return s[1]+x;
            }
        }
        """);
    private static void Normal()
    {
        Validate(Image());
        foreach (string type in new[] { "short", "int", "long", "float", "double", "char" })
        {
            Validate(Compile($$"""
                public static class Control {
                    public static {{type}} Run() { System.ReadOnlySpan<{{type}}> s=[({{type}})1,({{type}})2,({{type}})3,({{type}})4]; return s[1]; }
                }
                """));
        }
        Validate(Compile("""
            public enum E:short { A=1,B=2,C=3,D=4 }
            public static class Control { public static E Run() { System.ReadOnlySpan<E> s=[E.A,E.B,E.C,E.D];return s[1]; } }
            """));
        Validate(Compile("""
            using System;
            using System.Runtime.CompilerServices;
            [CollectionBuilder(typeof(Builder), "Create")]
            public class Items : System.Collections.Generic.IEnumerable<int> {
                public int Length;
                public System.Collections.Generic.IEnumerator<int> GetEnumerator()=>throw new NotSupportedException();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>GetEnumerator();
            }
            public static class Builder { public static Items Create(ReadOnlySpan<int> values)=>new Items{Length=values.Length}; }
            public static class Control { public static int Run() { Items items=[1,2,3,4]; return items.Length; } }
            """));
    }
    private static void PointerLowering()
    {
        foreach (string type in new[]{"byte"})
        {
            var image=Compile($$"""
                public static class Control { public static {{type}} Run() {
                    System.ReadOnlySpan<{{type}}> values=[({{type}})1,({{type}})2,({{type}})3,({{type}})4]; return values[1]; } }
                """);
            var error=Check.Throws<InvalidDataException>(()=>Validate(image));
            Check.Assert(error.Message.Contains("Pointer signatures",StringComparison.Ordinal),error.Message);
        }
    }
    private static void TargetPolicy()
    {
        var policy = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,
            [new("no-create-span", ApiRuleEffect.Exclude, TypeName:"System.Runtime.CompilerServices.RuntimeHelpers", MemberName:"CreateSpan")]);
        var error = Check.Throws<InvalidDataException>(() => Validate(Image(),policy));
        Check.Assert(error.Message.Contains("no-create-span",StringComparison.Ordinal),error.Message);
    }
    private static int BlobAt(PEReader pe, MetadataReader md, BlobHandle h)
    {
        int length=md.GetBlobBytes(h).Length;
        return pe.PEHeaders.MetadataStartOffset+md.GetHeapMetadataOffset(HeapIndex.Blob)+MetadataTokens.GetHeapOffset(h)+(length<128?1:length<16384?2:4);
    }
    private static void Mutant(string kind)
    {
        var image=kind=="eh" ? Compile("""
            public static class Control { public static int Run(bool b) {
                try { System.ReadOnlySpan<int> s=[1,2,3,4];return s[1]; }
                catch(System.Exception) when(b) { return 0; }
            } }
            """) : Image();
        Validate(image);
        using var pe=new PEReader(new MemoryStream(image));var md=pe.GetMetadataReader();
        var definition=md.MethodDefinitions.Select(md.GetMethodDefinition).Single(m=>md.GetString(m.Name)=="Run");
        var il=pe.GetMethodBody(definition.RelativeVirtualAddress).GetILBytes()!;
        int site=Enumerable.Range(0,il.Length-9).Single(i=>il[i]==0xd0 && il[i+5]==0x28);
        var field=(FieldDefinitionHandle)MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(site+1,4)));
        var spec=md.GetMethodSpecification((MethodSpecificationHandle)MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(site+6,4))));
        var method=md.GetMemberReference((MemberReferenceHandle)spec.Method);
        var section=pe.PEHeaders.SectionHeaders.Single(s=>definition.RelativeVirtualAddress>=s.VirtualAddress && definition.RelativeVirtualAddress<s.VirtualAddress+s.SizeOfRawData);
        int methodAt=section.PointerToRawData+definition.RelativeVirtualAddress-section.VirtualAddress;
        int header=(image[methodAt]&3)==2?1:(BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(methodAt,2))>>12)*4;
        int tokenAt=methodAt+header+site;
        var changed=(byte[])image.Clone();
        switch(kind)
        {
            case "escape": Array.Clear(changed,tokenAt+5,5); break;
            case "repeat": Array.Copy(changed,tokenAt,changed,tokenAt+5,5);break;
            case "ordinary":
                var ordinary=md.FieldDefinitions.Single(h=>md.GetFieldDefinition(h).GetRelativeVirtualAddress()==0);
                BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(tokenAt+1,4),MetadataTokens.GetToken(ordinary));break;
            case "method": BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(tokenAt+1,4),MetadataTokens.GetToken(md.MethodDefinitions.First()));break;
            case "mutable":
                int flagsAt=pe.PEHeaders.MetadataStartOffset+md.GetTableMetadataOffset(TableIndex.Field)+(MetadataTokens.GetRowNumber(field)-1)*md.GetTableRowSize(TableIndex.Field);
                ushort flags=BinaryPrimitives.ReadUInt16LittleEndian(changed.AsSpan(flagsAt,2));
                BinaryPrimitives.WriteUInt16LittleEndian(changed.AsSpan(flagsAt,2),(ushort)(flags&~(ushort)FieldAttributes.InitOnly));break;
            case "rva": case "rva-truncated":
                Check.Assert(md.GetTableRowCount(TableIndex.FieldRva)==1,"Expected one data field.");
                int rvaAt=pe.PEHeaders.MetadataStartOffset+md.GetTableMetadataOffset(TableIndex.FieldRva);
                int originalRva=md.GetFieldDefinition(field).GetRelativeVirtualAddress();
                var dataSection=pe.PEHeaders.SectionHeaders.Single(s=>originalRva>=s.VirtualAddress && originalRva<s.VirtualAddress+s.SizeOfRawData);
                BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(rvaAt,4),kind=="rva"?int.MaxValue:dataSection.VirtualAddress+dataSection.SizeOfRawData-3);break;
            case "signature": changed[BlobAt(pe,md,method.Signature)]=0x30;break;
            case "identity":
                var owner=md.GetTypeReference((TypeReferenceHandle)method.Parent);
                var reference=md.GetAssemblyReference((AssemblyReferenceHandle)owner.ResolutionScope);
                changed[BlobAt(pe,md,reference.PublicKeyOrToken)]^=1;break;
            case "return-type": case "parameter-type":
                var wrongType=md.TypeReferences.Single(h=>md.GetString(md.GetTypeReference(h).Name)=="ValueType");
                var signature=md.GetBlobBytes(method.Signature);
                int index=kind=="return-type"?5:signature.Length-1;
                int coded=(MetadataTokens.GetRowNumber(wrongType)<<2)|1;
                Check.Assert(coded<128 && signature[index]<128,"Single-byte coded type index required.");
                changed[BlobAt(pe,md,method.Signature)+index]=(byte)coded;break;
            case "argument": changed[BlobAt(pe,md,spec.Signature)+2]=0x18;break; // native int is not primitive RVA storage
            case "branch": case "branch-operand":
                int branch=Enumerable.Range(0,site-1).First(i=>il[i] is 0x2c or 0x2d);
                Check.Assert(site+5-branch-2<=127,"Short branch control.");
                changed[methodAt+header+branch+1]=(byte)(site+(kind=="branch"?5:2)-branch-2);break;
            case "width":
                Check.Assert(md.GetTableRowCount(TableIndex.ClassLayout)==1,"One data carrier layout expected.");
                int layout=pe.PEHeaders.MetadataStartOffset+md.GetTableMetadataOffset(TableIndex.ClassLayout);
                BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(layout+2,4),3);break;
            case "eh":
                int dataAt=(methodAt+header+il.Length+3)&~3;
                bool fat=(changed[dataAt]&0x40)!=0;
                int clause=dataAt+4;
                if(fat) { int start=BinaryPrimitives.ReadInt32LittleEndian(changed.AsSpan(clause+4,4));BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(clause+8,4),site+5-start); }
                else { int start=BinaryPrimitives.ReadUInt16LittleEndian(changed.AsSpan(clause+2,2));changed[clause+4]=(byte)(site+5-start); }
                break;
            default:throw new Exception(kind);
        }
        Check.Throws<InvalidDataException>(()=>Validate(changed));
        Check.Throws<InvalidDataException>(()=>Validate(changed,reflection:true));
    }
}
