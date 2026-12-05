using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RuneCLR.Compiler;
using RuneCLR.Packages;

// Admission-only controls. The compiled images below are never loaded or executed.
internal static class InitializerCapabilityCases
{
    private static readonly IApiAccessPolicy Policy = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow, []);
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Constant arrays and array collection expressions do not require reflection tokens", Arrays);
        yield return ("Initializer RVA carrier requires a raw valuetype field signature", RawCarrierSignature);
        yield return ("Managed ref calls and numeric conversion remain admissible", ManagedReferences);
        yield return ("Optimized local-address native conversion is rejected without execution", LocalNativeConversion);
        yield return ("Initializer exception does not grant ordinary field or method tokens", TokenConsumer);
    }

    private static byte[] Compile(string body, bool allowUnsafe = false)
    {
        var result = SourceCompiler.Compile("InitializerControl",
            [new("Control.cs", "public static class Control { " + body + " }")],
            CompilerFixture.ApprovedReferences(), allowUnsafe);
        Check.Assert(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return result.Assembly!;
    }

    private static void Validate(byte[] image) => GameplayCapabilityPolicy.ValidateWithStandardManagedDelegates(
        image, [ManagedAssemblyInspector.Inspect(image).AssemblyName], typeof(RuneCLR.IMapScript).Assembly.FullName!, Policy);

    private static byte[] ArrayImage() => Compile("public static int Run() { int[] a = [1,2,3,4]; return a[0]; }");

    private static void Arrays()
    {
        Validate(Compile("public static int Run() { var a = new int[]{1,2,3,4}; return a[0]; }"));
        Validate(ArrayImage());
        Validate(Compile("public enum E:short { A=1,B=2,C=3,D=4 } public static int Run() { E[] a=[E.A,E.B,E.C,E.D]; return (int)a[1]; }"));
    }

    private static void ManagedReferences() => Validate(Compile("""
        private static void Increment(ref int x) { x++; }
        public static int Run(int x) { Increment(ref x); ref int r=ref x; r++; return (int)(long)r; }
        """));

    private static void LocalNativeConversion()
    {
        var image = Compile("public static unsafe int Run(int x) { int y=x; int* p=&y; return *p; }", true);
        var error = Check.Throws<InvalidDataException>(() => Validate(image));
        Check.Assert(error.Message.Contains("conv.u", StringComparison.Ordinal) || error.Message.Contains("conv.i", StringComparison.Ordinal),
            "The optimized control must reach the address-to-native conversion check: " + error.Message);
    }

    private static int BlobOffset(PEReader pe, MetadataReader metadata, BlobHandle blob)
    {
        var at=pe.PEHeaders.MetadataStartOffset+metadata.GetHeapMetadataOffset(HeapIndex.Blob)+MetadataTokens.GetHeapOffset(blob);
        int length=metadata.GetBlobBytes(blob).Length;
        return at+(length<128?1:length<16384?2:4);
    }

    private static void RawCarrierSignature()
    {
        var image=ArrayImage(); Validate(image);
        using var pe=new PEReader(new MemoryStream(image));var md=pe.GetMetadataReader();
        var field=md.FieldDefinitions.Select(md.GetFieldDefinition).Single(f=>f.GetRelativeVirtualAddress()>0);
        int offset=BlobOffset(pe,md,field.Signature);
        Check.Assert(image[offset]==0x06 && image[offset+1]==0x11, "Control must use an RVA valuetype carrier.");
        var wrong=(byte[])image.Clone();wrong[offset+1]=0x12; // same token, different signature identity
        Check.Throws<InvalidDataException>(()=>Validate(wrong));
    }

    private static void TokenConsumer()
    {
        var image=ArrayImage();using var pe=new PEReader(new MemoryStream(image));var md=pe.GetMetadataReader();
        var def=md.MethodDefinitions.Select(md.GetMethodDefinition).Single(m=>md.GetString(m.Name)=="Run");
        var il=pe.GetMethodBody(def.RelativeVirtualAddress).GetILBytes()!;
        int token=Enumerable.Range(0,il.Length-9).Single(i=>il[i]==0xd0 && il[i+5]==0x28);
        var section=pe.PEHeaders.SectionHeaders.Single(s=>def.RelativeVirtualAddress>=s.VirtualAddress && def.RelativeVirtualAddress<s.VirtualAddress+s.SizeOfRawData);
        int start=section.PointerToRawData+def.RelativeVirtualAddress-section.VirtualAddress;
        int header=(image[start]&3)==2?1:(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(start,2))>>12)*4;
        var wrong=(byte[])image.Clone(); Array.Clear(wrong,start+header+token+5,5);
        Check.Throws<InvalidDataException>(()=>Validate(wrong));
    }
}
