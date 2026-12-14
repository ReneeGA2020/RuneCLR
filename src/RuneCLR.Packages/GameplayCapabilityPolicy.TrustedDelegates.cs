using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.Loader;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    /// <summary>Opt-in author intake with standard BCL delegates and selected actual definitions from
    /// host-controlled trusted framework bytes, plus standard delegate definitions in the owned
    /// author image. The host must bind each provider's recorded hash and
    /// full identity to its real shared assembly; metadata itself does not authenticate a provider.
    /// Strict and standard-only entry points do not enable this optional capability.</summary>
    public static void ValidateWithTrustedManagedDelegates(ReadOnlyMemory<byte> image,
        IReadOnlyCollection<string> privateAssemblyIdentities, string contractAssemblyIdentity, IApiAccessPolicy apiPolicy,
        IReadOnlyCollection<TrustedDelegateProvider> trustedProviders,
        bool allowReflectionTypeTokens = false, bool allowSessionAssemblyNames = false) =>
        ValidateWithTrustedManagedDelegates(image, privateAssemblyIdentities, contractAssemblyIdentity, apiPolicy, trustedProviders,
            allowReflectionTypeTokens, allowSessionAssemblyNames, resolveVerifiedRuntime: null);

    /// <summary>The resolver must follow the host's verified runtime binding and may return no evidence.
    /// It is consulted only for strongly identified BCL references whose signature identities differ.</summary>
    public static void ValidateWithTrustedManagedDelegates(ReadOnlyMemory<byte> image,
        IReadOnlyCollection<string> privateAssemblyIdentities, string contractAssemblyIdentity, IApiAccessPolicy apiPolicy,
        IReadOnlyCollection<TrustedDelegateProvider> trustedProviders,
        bool allowReflectionTypeTokens, bool allowSessionAssemblyNames, Func<AssemblyName, Assembly?>? resolveVerifiedRuntime)
    {
        ArgumentNullException.ThrowIfNull(privateAssemblyIdentities);
        ArgumentNullException.ThrowIfNull(apiPolicy);
        ArgumentNullException.ThrowIfNull(trustedProviders);
        if (trustedProviders.Count > 64) throw new ArgumentException("At most 64 trusted delegate providers are supported.", nameof(trustedProviders));
        var providers = ImmutableDictionary.CreateBuilder<string, TrustedDelegateProvider>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in trustedProviders)
        {
            if (provider is null || !names.Add(new System.Reflection.AssemblyName(provider.AssemblyIdentity).Name!))
                throw new ArgumentException("Null, duplicate or conflicting trusted delegate provider.", nameof(trustedProviders));
            providers.Add(provider.AssemblyIdentity, provider);
        }
        if (image.IsEmpty || image.Length > ManagedAssemblyInspector.MaximumImageBytes)
            throw Invalid("Provide a nonempty assembly within the managed-IL image limit.");
        var snapshot = image.ToArray();
        _ = ManagedAssemblyInspector.Inspect(snapshot);
        ValidateCore(snapshot, privateAssemblyIdentities, contractAssemblyIdentity, null, null, apiPolicy,
            allowReflectionTypeTokens, allowSessionAssemblyNames, allowManagedDelegateConstruction: true,
            trustedDelegateProviders: providers.ToImmutable(), resolveVerifiedRuntime: resolveVerifiedRuntime);
    }

    private sealed partial class Inspection
    {
        private readonly ImmutableDictionary<string, TrustedDelegateProvider>? trustedDelegateProviders;
        private readonly Dictionary<int, MethodShape> trustedConstructors = new();
        private readonly Dictionary<TypeDefinitionHandle, Definition> ownedDelegates = new();
        private readonly HashSet<MethodDefinitionHandle> ownedDelegateConstructors = new();
        private readonly Func<AssemblyName, Assembly?>? resolveVerifiedRuntime;
        private Decoder EvidenceDecoder => new(metadata, ownIdentity);

        private void CollectOwnedDelegateDefinitions(HashSet<int> constructors)
        {
            if (trustedDelegateProviders is null) return;
            var decoder = EvidenceDecoder;
            foreach (var handle in metadata.TypeDefinitions)
            {
                var type = metadata.GetTypeDefinition(handle);
                if (!HasStandardDelegateBase(metadata, type)) continue;
                var name = decoder.Type(handle).Name;
                var definition = ReadDefinition(metadata, handle, decoder, name);
                ownedDelegates.Add(handle, definition);
                var constructor = type.GetMethods().Single(method =>
                    metadata.StringComparer.Equals(metadata.GetMethodDefinition(method).Name, ".ctor"));
                ownedDelegateConstructors.Add(constructor);
                var token = MetadataTokens.GetToken(constructor);
                constructors.Add(token);
                trustedConstructors.Add(token, definition.Methods["Invoke"]);
            }
        }

        private bool TrustedDefinition(EntityHandle parent, out Definition definition, out ImmutableArray<Node> arguments)
        {
            definition = null!;
            arguments = [];
            if (trustedDelegateProviders is null ||
                parent.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)) return false;
            // CLR array members are validated by the ordinary type/member policy.
            if (IsArrayMemberParent(parent)) return false;
            var type = EvidenceDecoder.Type(parent);
            var root = type.Kind == NodeKind.Generic ? type.Children[0] : type;
            if (!root.DefinitionHandle.IsNil)
            {
                if (!ownedDelegates.TryGetValue(root.DefinitionHandle, out definition!)) return false;
            }
            else if (!trustedDelegateProviders.TryGetValue(root.Assembly, out var provider) ||
                !provider.Definitions.TryGetValue(root.Name, out definition!)) return false;
            if (type.Kind == NodeKind.Generic) arguments = type.Children.RemoveAt(0);
            if (arguments.Length != definition.Arity) throw Invalid("Trusted delegate generic arity does not match its definition.");
            foreach (var argument in arguments) DemandEvidenceType(argument);
            return true;
        }

        private bool CollectTrustedDelegateConstructor(MemberReferenceHandle handle, MemberReference member)
        {
            if (!TrustedDefinition(member.Parent, out var definition, out var arguments)) return false;
            var actual = EvidenceDecoder.Method(member.Signature);
            if (!definition.Methods[".ctor"].Same(actual)) throw Invalid("Trusted delegate constructor signature does not match its provider definition.");
            var invoke = definition.Methods["Invoke"].Substitute(arguments);
            foreach (var part in invoke.Types) DemandEvidenceType(part);
            trustedConstructors.Add(MetadataTokens.GetToken(handle), invoke);
            return true;
        }

        private void ValidateTrustedMember(MemberReference member, string name)
        {
            if (!TrustedDefinition(member.Parent, out var definition, out var arguments)) return;
            if (!definition.Methods.TryGetValue(name, out var method) || member.GetKind() != MemberReferenceKind.Method ||
                !method.Same(EvidenceDecoder.Method(member.Signature), SameRuntimeType))
                throw Invalid("Trusted delegate member signature does not match its provider definition.");
            if (name != ".ctor")
                foreach (var part in method.Substitute(arguments).Types) DemandEvidenceType(part);
        }

        private void DemandOwnedDelegateMember(int token)
        {
            if (ownedDelegates.Count == 0 || (token & unchecked((int)0xff000000)) != 0x06000000) return;
            var handle = (MethodDefinitionHandle)MetadataTokens.EntityHandle(token);
            var method = metadata.GetMethodDefinition(handle);
            if (!ownedDelegates.ContainsKey(method.GetDeclaringType())) return;
            var name = Identifier(method.Name);
            decodingDelegateConstructor = ownedDelegateConstructors.Contains(handle);
            try
            {
                var signature = DecodeMethod(method.Signature);
                Demand(new(ownIdentity, ApiTargetKind.Method, DefinitionTypeName(method.GetDeclaringType(), 0), name,
                    new(signature.ReturnType.SignatureName,
                        signature.ParameterTypes.Select(part => part.SignatureName).ToImmutableArray(),
                        signature.GenericParameterCount, signature.Header.IsInstance)));
            }
            finally { decodingDelegateConstructor = false; }
        }

        private void DemandEvidenceType(Node node)
        {
            node.CheckSafe(int.MaxValue);
            if (node.Kind == NodeKind.Named)
            {
                ValidateAssembly(node.Assembly);
                Demand(new(node.Assembly, ApiTargetKind.Type, node.Name));
            }
            foreach (var child in node.Children) DemandEvidenceType(child);
        }

        private MethodShape Handler(EntityHandle handle, ImmutableArray<Node> methodArguments = default)
        {
            var decoder = EvidenceDecoder;
            if (handle.Kind == HandleKind.MethodSpecification)
            {
                var spec = metadata.GetMethodSpecification((MethodSpecificationHandle)handle);
                var args = decoder.MethodArguments(spec);
                foreach (var arg in args) DemandEvidenceType(arg);
                return Handler(spec.Method, args);
            }
            MethodShape shape;
            Node declaring;
            string name;
            ImmutableArray<Node> typeArguments = default;
            if (handle.Kind == HandleKind.MethodDefinition)
            {
                var method = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                declaring = decoder.Type(method.GetDeclaringType());
                name = metadata.GetString(method.Name);
                shape = decoder.Method(method.Signature);
            }
            else if (handle.Kind == HandleKind.MemberReference)
            {
                var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (member.GetKind() != MemberReferenceKind.Method) throw Invalid("A delegate target must be a managed method.");
                declaring = decoder.Type(member.Parent);
                name = metadata.GetString(member.Name);
                shape = decoder.Method(member.Signature);
                if (declaring.Kind == NodeKind.Generic) { typeArguments = declaring.Children.RemoveAt(0); declaring = declaring.Children[0]; }
            }
            else throw Invalid("Unsupported trusted delegate handler token.");
            if (name is ".ctor" or ".cctor") throw Invalid("A delegate handler cannot be a constructor.");
            DemandEvidenceType(declaring);
            Demand(new(declaring.Assembly, ApiTargetKind.Method, declaring.Name, name,
                new(shape.Return.Display, shape.Parameters.Select(n => n.Display).ToImmutableArray(), shape.Arity, (shape.Header & 0x20) != 0)));
            if (shape.Arity != (methodArguments.IsDefault ? 0 : methodArguments.Length))
                throw Invalid("Trusted delegate handler generic method arguments do not match.");
            var resolved = shape.Substitute(typeArguments, methodArguments);
            foreach (var part in resolved.Types) DemandEvidenceType(part);
            return resolved with { Header = 0x20, Arity = 0 };
        }

        private void ValidateTrustedHandler(EntityHandle handle, MethodShape invoke, MethodDefinitionHandle caller,
            int constructor, int offset)
        {
            var handler = Handler(handle);
            if (HandlerDifference(invoke, handler) is not { } difference) return;

            var method = metadata.GetMethodDefinition(caller);
            var callerName = DefinitionTypeName(method.GetDeclaringType(), 0) + "::" + Identifier(method.Name);
            var constructorHandle = MetadataTokens.EntityHandle(constructor);
            var declaring = constructorHandle.Kind == HandleKind.MethodDefinition
                ? (EntityHandle)metadata.GetMethodDefinition((MethodDefinitionHandle)constructorHandle).GetDeclaringType()
                : metadata.GetMemberReference((MemberReferenceHandle)constructorHandle).Parent;
            var delegateName = EvidenceDecoder.Type(declaring).Display;
            throw Invalid("Trusted delegate handler signature does not match the substituted Invoke definition. "
                + $"{callerName} IL_{offset:X4} constructs {delegateName} (0x{constructor:X8}); "
                + $"handler 0x{MetadataTokens.GetToken(handle):X8}, {difference}.");
        }

        private string? HandlerDifference(MethodShape expected, MethodShape actual)
        {
            if (expected.Header != actual.Header || expected.Arity != actual.Arity)
                return "different calling convention or generic arity";
            if (!Convertible(actual.Return, expected.Return))
                return "return type " + TypeDifference(expected.Return, actual.Return);
            if (expected.Parameters.Length != actual.Parameters.Length)
                return $"expected {expected.Parameters.Length} parameters, found {actual.Parameters.Length}";
            for (int i = 0; i < expected.Parameters.Length; i++)
                if (!Convertible(expected.Parameters[i], actual.Parameters[i]))
                    return $"parameter {i + 1} " + TypeDifference(expected.Parameters[i], actual.Parameters[i]);
            return null;
        }

        private bool Convertible(Node source, Node target)
        {
            if (source.Same(target, SameRuntimeType)) return true;
            return source.Kind == NodeKind.Named && target.Kind == NodeKind.Named &&
                source.SignatureKind == (byte)SignatureTypeKind.Class && target.SignatureKind == (byte)SignatureTypeKind.Class &&
                StringComparer.OrdinalIgnoreCase.Equals(source.Assembly, target.Assembly) &&
                trustedDelegateProviders!.TryGetValue(source.Assembly, out var provider) &&
                provider.HasReferenceConversion(source.Name, target.Name);
        }

        private bool SameRuntimeType(Node left, Node right)
        {
            if (resolveVerifiedRuntime is null || left.Kind != NodeKind.Named || right.Kind != NodeKind.Named ||
                !IsBcl(left.Assembly) || !IsBcl(right.Assembly) || left.Name.IndexOfAny(['[', ']', ',', '&', '*', '\\']) >= 0)
                return false;
            var core = typeof(object).Assembly;
            var definition = core.GetType(left.Name, throwOnError: false);
            return definition is { IsVisible: true } && definition.FullName == left.Name && definition.Assembly == core &&
                definition.IsValueType == (left.SignatureKind == (byte)SignatureTypeKind.ValueType) &&
                ResolvesRuntimeType(left.Assembly, definition) && ResolvesRuntimeType(right.Assembly, definition);
        }

        private bool ResolvesRuntimeType(string identity, Type definition)
        {
            var requested = new AssemblyName(identity);
            var assembly = resolveVerifiedRuntime!(requested);
            if (assembly is null || AssemblyLoadContext.GetLoadContext(assembly) != AssemblyLoadContext.Default) return false;
            var actual = assembly.GetName();
            return StringComparer.Ordinal.Equals(requested.Name, actual.Name) &&
                actual.Version >= requested.Version && requested.CultureName == actual.CultureName &&
                (actual.GetPublicKeyToken() ?? []).AsSpan().SequenceEqual(requested.GetPublicKeyToken()) &&
                assembly.GetType(definition.FullName!, throwOnError: false) == definition;
        }

        private string TypeDifference(Node expected, Node actual)
        {
            if (expected.Kind == actual.Kind && expected.Name == actual.Name && expected.Children.Length == actual.Children.Length &&
                StringComparer.OrdinalIgnoreCase.Equals(expected.Assembly, actual.Assembly))
                for (int i = 0; i < expected.Children.Length; i++)
                    if (!expected.Children[i].Same(actual.Children[i], SameRuntimeType))
                        return TypeDifference(expected.Children[i], actual.Children[i]);
            return $"expected {expected.Display} [{expected.Assembly}], found {actual.Display} [{actual.Assembly}]";
        }
    }
}
