using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class ConstructorLookupCases
{
    private sealed class Policy : IApiAccessPolicy
    {
        internal bool Lookup, Descriptor;

        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation)
        {
            if (target.TypeName == "System.Reflection.ConstructorInfo" && target.Kind == ApiTargetKind.Type)
                Descriptor = target.IsProvenDefaultBinderLookup;
            else if (target.TypeName == "System.Type" && target.MemberName == "GetConstructor")
                Lookup = target.IsProvenDefaultBinderLookup;
            else return ApiDecision.Allow;
            return operation == ApiOperation.Reference && target.IsProvenDefaultBinderLookup
                ? ApiDecision.Allow : ApiDecision.Deny("unproven lookup");
        }
    }

    private static void Inspect(string extra = "", bool verified = true)
    {
        var source = """
            using System;
            using System.Reflection;
            public sealed class Model
            {
                const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                public Model(string name, int length) {}
                public static ICustomAttributeProvider Find() =>
                    typeof(Model).GetConstructor(Flags, null, new[] {typeof(string),typeof(int)}, null);
                public static ConstructorInfo Empty() =>
                    typeof(Model).GetConstructor(Flags, null, Array.Empty<Type>(), null);
            """ + extra + "}";
        var result = SourceCompiler.Compile("Descriptor", [new("Model.cs", source)], [typeof(object).Assembly.Location]);
        Check.Assert(result.Succeeded, string.Join(", ", result.Diagnostics.Select(d => d.Message)));
        var policy = new Policy();
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(result.Assembly!, [], typeof(RuneCLR.IMapScript).Assembly.FullName!,
            policy, [], true, false, name => verified && name.Name == typeof(object).Assembly.GetName().Name ? typeof(object).Assembly : null);
        Check.Assert(policy.Lookup && policy.Descriptor, "Missing constructor proof.");
    }

    public static IEnumerable<(string, Action)> Cases()
    {
        yield return ("Constructor descriptor uses verified default lookup with empty and literal parameter lists", () => Inspect());
        yield return ("Constructor descriptor requires verified runtime", () => Check.Throws<InvalidDataException>(() => Inspect(verified: false)));
        foreach (var args in new[] { "Flags,b,Type.EmptyTypes,null", "Flags,null,types,null", "Flags,null,Type.EmptyTypes,m",
            "BindingFlags.Static,null,Type.EmptyTypes,null", "Flags,Type.DefaultBinder,Type.EmptyTypes,null" })
            yield return ("Mixed constructor lookup rejected " + args, () =>
            {
                var error = Check.Throws<InvalidDataException>(() => Inspect(
                    "public static object Other(Binder b, Type[] types, ParameterModifier[] m) => typeof(Model).GetConstructor(" + args + ");"));
                Check.Assert(error.Message.Contains("unproven lookup"), error.Message);
            });
    }
}
