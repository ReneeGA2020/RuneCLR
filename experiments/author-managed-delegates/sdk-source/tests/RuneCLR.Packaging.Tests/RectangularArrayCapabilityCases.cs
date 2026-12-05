using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RuneCLR.Compiler;
using RuneCLR.Packages;

// Every test inspects compiled bytes only. None loads the inspected image.
internal static class RectangularArrayCapabilityCases
{
    private static string Contract => typeof(RuneCLR.IMapScript).Assembly.FullName!;
    private static readonly IApiAccessPolicy Allow = new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow, []);
    public static IEnumerable<(string Name, Action Run)> Cases()
    {
        yield return ("Rectangular: numeric, reference, generic and managed-ref element access", NormalArrays);
        yield return ("Rectangular: complete assembly identity and exact target-policy name", MemberPolicy);
        yield return ("Rectangular: element references still obey the supplied API policy", ElementPolicy);
        yield return ("Rectangular: nonzero metadata bounds remain rejected without loading", NonzeroSignatureBounds);
        yield return ("Rectangular: trusted delegates retain exact rank matching", TrustedRankMatching);
        yield return ("Rectangular: primitive owners reject same-name untrusted CLI root", UntrustedPrimitiveScope);
    }

    private static byte[] Compile(string name, string source, IReadOnlyList<string>? refs = null)
    {
        var result=SourceCompiler.Compile(name,[new("Control.cs",source)],refs ?? CompilerFixture.ApprovedReferences());
        Check.Assert(result.Succeeded,string.Join("; ",result.Diagnostics.Select(d=>d.Message)));
        return result.Assembly!;
    }
    private static void Validate(byte[] image, IApiAccessPolicy? policy = null, params TrustedDelegateProvider[] providers)
        => GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image,[],Contract,policy??Allow,providers);

    private static void NormalArrays() => Validate(Compile("NormalRectangular", """
        public static class Control {
            public static int Run() { int[,] a=new int[,]{{1,2},{3,4}}; ref int v=ref a[0,0];v++;return a[0,0]; }
            public static string? Reference() { string[,] a=new string[2,2];a[1,1]="ok";return a[1,1]; }
            public static T? Generic<T>(T value) { T[,] a=new T[2,3];a[1,2]=value;return a[1,2]; }
            public static double RankThree() { double[,,] a=new double[1,2,3];a[0,1,2]=3.5;return a[0,1,2]; }
        }
        """));

    private static byte[] GetterImage()=>Compile("RectangularGetter","public static class Control { public static int Run(int[,] a)=>a[0,0]; }");
    private static void MemberPolicy()
    {
        var image=GetterImage();var traced=new Trace();Validate(image,traced);
        var get=traced.Targets.Single(t=>t.Kind==ApiTargetKind.Method && t.MemberName=="Get");
        Check.Assert(get.TypeName=="System.Int32[,]","The policy target must be the constructed array, not scalar Int32.");
        Check.Assert(new AssemblyName(get.AssemblyIdentity).Name is "System.Runtime" or "System.Private.CoreLib", "No primitive or fabricated identity may reach the target policy.");
        var deny=new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,[new("deny-rectangular-get",ApiRuleEffect.Exclude,TypeName:"System.Int32[,]",MemberName:"Get")]);
        var error=Check.Throws<InvalidDataException>(()=>Validate(image,deny));
        Check.Assert(error.Message.Contains("deny-rectangular-get",StringComparison.Ordinal),error.Message);
    }
    private static void ElementPolicy()
    {
        var image=Compile("RectangularElement","public static class Control { public static object Run()=>new System.IO.FileInfo[1,1]; }");
        var policy=new RuleBasedApiAccessPolicy(ApiPolicyDefault.Allow,[new("deny-file-info",ApiRuleEffect.Exclude,TypeName:"System.IO.FileInfo")]);
        var error=Check.Throws<InvalidDataException>(()=>Validate(image,policy));
        Check.Assert(error.Message.Contains("deny-file-info",StringComparison.Ordinal),error.Message);
    }
    private static int BlobOffset(PEReader pe,MetadataReader md,BlobHandle blob)
    {
        int count=md.GetBlobBytes(blob).Length;
        return pe.PEHeaders.MetadataStartOffset+md.GetHeapMetadataOffset(HeapIndex.Blob)+MetadataTokens.GetHeapOffset(blob)+(count<128?1:count<16384?2:4);
    }
    private static void NonzeroSignatureBounds()
    {
        var image=GetterImage();using var pe=new PEReader(new MemoryStream(image));var md=pe.GetMetadataReader();
        var spec=Enumerable.Range(1,md.GetTableRowCount(TableIndex.TypeSpec)).Select(i=>md.GetTypeSpecification(MetadataTokens.TypeSpecificationHandle(i)))
            .Single(t=>md.GetBlobBytes(t.Signature).SequenceEqual(new byte[]{0x14,0x08,0x02,0x00,0x02,0,0}));
        int at=BlobOffset(pe,md,spec.Signature);var changed=(byte[])image.Clone();changed[at+5]=2; // compressed signed +1, not canonical zero
        var error=Check.Throws<InvalidDataException>(()=>Validate(changed));
        Check.Assert(error.Message.Contains("bounds",StringComparison.OrdinalIgnoreCase),error.Message);
    }
    private static void UntrustedPrimitiveScope()
    {
        var image=GetterImage();using var pe=new PEReader(new MemoryStream(image));var md=pe.GetMetadataReader();
        var reference=md.AssemblyReferences.Select(md.GetAssemblyReference).Single(a=>md.GetString(a.Name)=="System.Runtime");
        var changed=(byte[])image.Clone();changed[BlobOffset(pe,md,reference.PublicKeyOrToken)]^=1;
        var error=Check.Throws<InvalidDataException>(()=>Validate(changed));
        Check.Assert(error.Message.Contains("trusted CLI root",StringComparison.Ordinal),error.Message);
    }
    private static void TrustedRankMatching()
    {
        using var directory=new TempDirectory();
        var provider=Compile("RectangularDelegateProvider","namespace Host { public delegate int Matrix(int[,] values); }");
        var path=System.IO.Path.Combine(directory.Path,"RectangularDelegateProvider.dll");File.WriteAllBytes(path,provider);
        var proof=TrustedDelegateProvider.Create(provider,["Host.Matrix"]);
        var image=Compile("RectangularDelegateAuthor", """
            public static class Control {
                public static Host.Matrix Make()=>Read;
                public static int Read(int[,] a)=>a[0,0];
            }
            """,CompilerFixture.ApprovedReferences().Append(path).ToArray());
        Validate(image,null,proof);
        using var pe=new PEReader(new MemoryStream(image));var md=pe.GetMetadataReader();
        var method=md.MethodDefinitions.Select(md.GetMethodDefinition).Single(m=>md.GetString(m.Name)=="Read");
        var signature=md.GetBlobBytes(method.Signature);int index=Array.IndexOf(signature,(byte)0x14);
        Check.Assert(index>=0 && signature[index+1]==0x08 && signature[index+2]==2,"Control must have a rank-two int array handler.");
        var different=(byte[])image.Clone();different[BlobOffset(pe,md,method.Signature)+index+2]=3;
        var error=Check.Throws<InvalidDataException>(()=>Validate(different,null,proof));
        Check.Assert(error.Message.Contains("signature",StringComparison.OrdinalIgnoreCase),error.Message);
    }
    private sealed class Trace : IApiAccessPolicy
    {
        public List<ApiTarget> Targets {get;}=[];
        public ApiDecision Evaluate(ApiTarget target,ApiOperation operation) { Targets.Add(target);return ApiDecision.Allow; }
    }
}
