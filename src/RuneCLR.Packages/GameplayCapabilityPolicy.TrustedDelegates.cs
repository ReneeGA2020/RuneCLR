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
    /// It supplies actual Default bindings for runtime delegate definitions, reference conversions and
    /// signature type forwards. Each result, including a forwarded definition, must be verified by the host.</summary>
    public static void ValidateWithTrustedManagedDelegates(ReadOnlyMemory<byte> image,
        IReadOnlyCollection<string> privateAssemblyIdentities, string contractAssemblyIdentity, IApiAccessPolicy apiPolicy,
        IReadOnlyCollection<TrustedDelegateProvider> trustedProviders,
        bool allowReflectionTypeTokens, bool allowSessionAssemblyNames, Func<AssemblyName, Assembly?>? resolveVerifiedRuntime)
        => ValidateWithTrustedManagedDelegates(image, privateAssemblyIdentities, contractAssemblyIdentity, apiPolicy,
            trustedProviders, allowReflectionTypeTokens, allowSessionAssemblyNames, resolveVerifiedRuntime, []);

    /// <summary>Uses host-owned private image snapshots for delegate definitions and reference conversions.
    /// Every private image must also pass the host's ordinary author admission before any image is loaded.
    /// Definition evidence does not grant provider trust, API permission or execution mode.</summary>
    public static void ValidateWithTrustedManagedDelegates(ReadOnlyMemory<byte> image,
        IReadOnlyCollection<string> privateAssemblyIdentities, string contractAssemblyIdentity, IApiAccessPolicy apiPolicy,
        IReadOnlyCollection<TrustedDelegateProvider> trustedProviders,
        bool allowReflectionTypeTokens, bool allowSessionAssemblyNames, Func<AssemblyName, Assembly?>? resolveVerifiedRuntime,
        IReadOnlyCollection<ReadOnlyMemory<byte>> privateAssemblyImages) =>
        ValidateWithTrustedManagedDelegates(image, privateAssemblyIdentities, contractAssemblyIdentity, apiPolicy,
            trustedProviders, allowReflectionTypeTokens, allowSessionAssemblyNames, resolveVerifiedRuntime,
            privateAssemblyImages, relaxStructuralProofs: false, onRelaxedProof: null);

    /// <summary>Opt-in server admission overload allowing structural IL proofs (stackalloc bounds,
    /// compiler-generated InlineArray helper callers, closed static delegate receiver provenance)
    /// to downgrade to warning callbacks while preserving all API policy and unmanaged/PE security gates.</summary>
    /// <summary>Precomputed immutable closure evidence built once for a set of private author images,
    /// avoiding repeated O(N^2) metadata/SHA-256 rescans when validating every member of a multi-DLL closure.</summary>
    public sealed class PreparedDelegateClosure
    {
        internal PreparedDelegateClosure(
            ImmutableDictionary<string, TrustedDelegateProvider> providers,
            ImmutableDictionary<string, TrustedDelegateProvider> privateDefinitions,
            IReadOnlyDictionary<string, ReadOnlyMemory<byte>> consumerImages)
        {
            Providers = providers;
            PrivateDefinitions = privateDefinitions;
            ConsumerImages = consumerImages;
        }

        internal ImmutableDictionary<string, TrustedDelegateProvider> Providers { get; }
        internal ImmutableDictionary<string, TrustedDelegateProvider> PrivateDefinitions { get; }
        internal IReadOnlyDictionary<string, ReadOnlyMemory<byte>> ConsumerImages { get; }
    }

    public static PreparedDelegateClosure PrepareDelegateClosure(
        IReadOnlyCollection<string> privateAssemblyIdentities,
        IReadOnlyCollection<TrustedDelegateProvider> trustedProviders,
        IReadOnlyCollection<ReadOnlyMemory<byte>> privateAssemblyImages)
    {
        ArgumentNullException.ThrowIfNull(privateAssemblyIdentities);
        ArgumentNullException.ThrowIfNull(trustedProviders);
        ArgumentNullException.ThrowIfNull(privateAssemblyImages);
        if (privateAssemblyImages.Count > 256) throw new ArgumentException("At most 256 private images are supported.", nameof(privateAssemblyImages));
        if (trustedProviders.Count > 64) throw new ArgumentException("At most 64 trusted delegate providers are supported.", nameof(trustedProviders));
        var providers = ImmutableDictionary.CreateBuilder<string, TrustedDelegateProvider>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in trustedProviders)
        {
            if (provider is null || !names.Add(new System.Reflection.AssemblyName(provider.AssemblyIdentity).Name!))
                throw new ArgumentException("Null, duplicate or conflicting trusted delegate provider.", nameof(trustedProviders));
            providers.Add(provider.AssemblyIdentity, provider);
        }
        var providerMap = providers.ToImmutable();
        var privateImagesArray = privateAssemblyImages as ReadOnlyMemory<byte>[] ?? privateAssemblyImages.ToArray();
        var extracted = new TrustedDelegateProvider[privateImagesArray.Length];
        if (privateImagesArray.Length > 1 && Environment.ProcessorCount > 1)
        {
            var failures = new Exception?[privateImagesArray.Length];
            Parallel.For(0, privateImagesArray.Length,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4) },
                i =>
                {
                    try { extracted[i] = TrustedDelegateProvider.FromAuthorImage(privateImagesArray[i]); }
                    catch (Exception ex) { failures[i] = ex; }
                });
            for (var i = 0; i < failures.Length; i++)
                if (failures[i] is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[i]!).Throw();
        }
        else
        {
            for (var i = 0; i < privateImagesArray.Length; i++)
                extracted[i] = TrustedDelegateProvider.FromAuthorImage(privateImagesArray[i]);
        }

        var privateDefinitions = ImmutableDictionary.CreateBuilder<string, TrustedDelegateProvider>(StringComparer.OrdinalIgnoreCase);
        var consumerImages = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.OrdinalIgnoreCase);
        var privateIdentities = privateAssemblyIdentities.ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < extracted.Length; i++)
        {
            var definition = extracted[i];
            if (!privateIdentities.Contains(definition.AssemblyIdentity) || providerMap.ContainsKey(definition.AssemblyIdentity) ||
                !privateDefinitions.TryAdd(definition.AssemblyIdentity, definition))
                throw Invalid("Private delegate definitions require unique, admitted author identities and cannot be trusted providers.");
            consumerImages.Add(definition.AssemblyIdentity, privateImagesArray[i]);
        }
        return new PreparedDelegateClosure(providerMap, privateDefinitions.ToImmutable(), consumerImages);
    }

    public static void ValidateWithTrustedManagedDelegates(ReadOnlyMemory<byte> image,
        IReadOnlyCollection<string> privateAssemblyIdentities, string contractAssemblyIdentity, IApiAccessPolicy apiPolicy,
        IReadOnlyCollection<TrustedDelegateProvider> trustedProviders,
        bool allowReflectionTypeTokens, bool allowSessionAssemblyNames, Func<AssemblyName, Assembly?>? resolveVerifiedRuntime,
        IReadOnlyCollection<ReadOnlyMemory<byte>> privateAssemblyImages,
        bool relaxStructuralProofs, Action<string>? onRelaxedProof = null)
    {
        ArgumentNullException.ThrowIfNull(apiPolicy);
        var closure = PrepareDelegateClosure(privateAssemblyIdentities, trustedProviders, privateAssemblyImages);
        ValidateWithPreparedDelegateClosure(image, privateAssemblyIdentities, contractAssemblyIdentity, apiPolicy,
            closure, allowReflectionTypeTokens, allowSessionAssemblyNames, resolveVerifiedRuntime,
            relaxStructuralProofs, onRelaxedProof);
    }

    /// <summary>Validates one author image against a pre-built <see cref="PreparedDelegateClosure"/>,
    /// avoiding repeated scanning of all sibling private images for every member in the closure.</summary>
    public static void ValidateWithPreparedDelegateClosure(ReadOnlyMemory<byte> image,
        IReadOnlyCollection<string> privateAssemblyIdentities, string contractAssemblyIdentity, IApiAccessPolicy apiPolicy,
        PreparedDelegateClosure closure,
        bool allowReflectionTypeTokens = false, bool allowSessionAssemblyNames = false,
        Func<AssemblyName, Assembly?>? resolveVerifiedRuntime = null,
        bool relaxStructuralProofs = false, Action<string>? onRelaxedProof = null)
    {
        ArgumentNullException.ThrowIfNull(privateAssemblyIdentities);
        ArgumentNullException.ThrowIfNull(apiPolicy);
        ArgumentNullException.ThrowIfNull(closure);
        if (image.IsEmpty || image.Length > ManagedAssemblyInspector.MaximumImageBytes)
            throw Invalid("Provide a nonempty assembly within the managed-IL image limit.");
        var snapshot = image.ToArray();
        _ = ManagedAssemblyInspector.Inspect(snapshot);
        ValidateCore(snapshot, privateAssemblyIdentities, contractAssemblyIdentity, null, null, apiPolicy,
            allowReflectionTypeTokens, allowSessionAssemblyNames, allowManagedDelegateConstruction: true,
            trustedDelegateProviders: closure.Providers, resolveVerifiedRuntime: resolveVerifiedRuntime,
            privateDelegateDefinitions: closure.PrivateDefinitions, privateConsumerImages: closure.ConsumerImages,
            relaxStructuralProofs: relaxStructuralProofs, onRelaxedProof: onRelaxedProof);
    }

    private sealed partial class Inspection
    {
        private readonly ImmutableDictionary<string, TrustedDelegateProvider>? trustedDelegateProviders;
        private readonly ImmutableDictionary<string, TrustedDelegateProvider>? privateDelegateDefinitions;
        private ImmutableDictionary<string, ReferenceType> ownedReferenceTypes = ImmutableDictionary<string, ReferenceType>.Empty;
        private readonly Dictionary<int, MethodShape> trustedConstructors = new();
        private readonly Dictionary<int, ImmutableArray<Node>> methodGenericStandardMembers = new();
        private const int DeferredDelegateArity = int.MaxValue;
        private readonly Dictionary<TypeDefinitionHandle, Definition> ownedDelegates = new();
        private readonly HashSet<MethodDefinitionHandle> ownedDelegateConstructors = new();
        private readonly Func<AssemblyName, Assembly?>? resolveVerifiedRuntime;
        private readonly Dictionary<string, Definition?> runtimeDelegates = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Type?> verifiedRuntimeTypes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Assembly?> verifiedRuntimeAssemblies = new(StringComparer.Ordinal);
        private readonly Decoder evidenceDecoder;
        private Decoder EvidenceDecoder => evidenceDecoder;

        private ImmutableArray<Node> DecodeEvidenceLocals(StandaloneSignature signature)
        {
            CheckEncodedSignature(signature.Signature, SignatureKind.LocalVariables);
            return signature.DecodeLocalSignature(EvidenceDecoder, null);
        }

        private void CollectOwnedDelegateDefinitions(HashSet<int> constructors)
        {
            if (trustedDelegateProviders is null) return;
            var decoder = EvidenceDecoder;
            ownedReferenceTypes = privateDelegateDefinitions is not null
                && privateDelegateDefinitions.TryGetValue(ownIdentity, out var precomputedOwn)
                ? precomputedOwn.ReferenceTypes
                : ReadReferenceTypes(metadata, decoder);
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

        private bool TrustedDefinition(EntityHandle parent, out Definition definition, out ImmutableArray<Node> arguments, int? methodArity = null)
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
            else if (trustedDelegateProviders.TryGetValue(root.Assembly, out var provider) ||
                privateDelegateDefinitions?.TryGetValue(root.Assembly, out provider) == true)
            {
                if (!provider.Definitions.TryGetValue(root.Name, out definition!)) return false;
            }
            else if (!TryRuntimeDelegate(root, out definition)) return false;
            if (type.Kind == NodeKind.Generic) arguments = type.Children.RemoveAt(0);
            if (arguments.Length != definition.Arity) throw Invalid("Trusted delegate generic arity does not match its definition.");
            foreach (var argument in arguments) DemandEvidenceType(argument, methodArity);
            return true;
        }

        private Assembly? ResolveVerifiedRuntimeCached(string assemblyIdentity)
        {
            if (verifiedRuntimeAssemblies.TryGetValue(assemblyIdentity, out var cached)) return cached;
            var request = new AssemblyName(assemblyIdentity);
            if (request.Version is null || string.IsNullOrEmpty(request.Name))
            {
                verifiedRuntimeAssemblies[assemblyIdentity] = null;
                return null;
            }
            var assembly = resolveVerifiedRuntime!(request);
            if (assembly is null || AssemblyLoadContext.GetLoadContext(assembly) != AssemblyLoadContext.Default)
            {
                verifiedRuntimeAssemblies[assemblyIdentity] = null;
                return null;
            }
            var actual = assembly.GetName();
            if (!StringComparer.Ordinal.Equals(request.Name, actual.Name) || actual.Version < request.Version || request.CultureName != actual.CultureName ||
                !(actual.GetPublicKeyToken() ?? []).AsSpan().SequenceEqual(request.GetPublicKeyToken()))
            {
                verifiedRuntimeAssemblies[assemblyIdentity] = null;
                return null;
            }
            verifiedRuntimeAssemblies[assemblyIdentity] = assembly;
            return assembly;
        }

        private bool VerifyForwardedAssembly(Assembly target)
        {
            var fullName = target.FullName;
            if (string.IsNullOrEmpty(fullName)) return false;
            if (verifiedRuntimeAssemblies.TryGetValue(fullName, out var cached))
                return ReferenceEquals(cached, target);
            var resolved = resolveVerifiedRuntime!(target.GetName());
            var ok = ReferenceEquals(resolved, target);
            verifiedRuntimeAssemblies[fullName] = ok ? target : null;
            return ok;
        }

        private Type? VerifiedRuntimeType(Node node)
        {
            if (resolveVerifiedRuntime is null || node.Kind != NodeKind.Named ||
                node.Name.IndexOfAny(['[', ']', ',', '&', '*', '\\']) >= 0) return null;
            var key = node.Assembly + "/" + node.Name;
            if (verifiedRuntimeTypes.TryGetValue(key, out var cached)) return cached;
            var assembly = ResolveVerifiedRuntimeCached(node.Assembly);
            if (assembly is null)
            {
                verifiedRuntimeTypes[key] = null;
                return null;
            }
            var type = assembly.GetType(node.Name, throwOnError: false);
            if (type is not { IsVisible: true } || type.FullName != node.Name ||
                AssemblyLoadContext.GetLoadContext(type.Assembly) != AssemblyLoadContext.Default)
            {
                verifiedRuntimeTypes[key] = null;
                return null;
            }
            // A forwarded definition must be backed by the same verified binding contract too.
            var verified = type.Assembly == assembly || VerifyForwardedAssembly(type.Assembly) ? type : null;
            verifiedRuntimeTypes[key] = verified;
            return verified;
        }

        private bool TryRuntimeDelegate(Node root, out Definition definition)
        {
            var key = root.Assembly + "/" + root.Name;
            if (runtimeDelegates.TryGetValue(key, out var cached))
            {
                definition = cached!;
                return cached is not null;
            }
            var type = VerifiedRuntimeType(root);
            if (type is null || !type.IsSealed || type.BaseType != typeof(MulticastDelegate))
            {
                runtimeDelegates[key] = null;
                definition = null!;
                return false;
            }
            var constructor = new MethodShape(0x20, 0, new(NodeKind.Primitive, "System.Void", "", []),
                [new(NodeKind.Primitive, "System.Object", "", []), new(NodeKind.Primitive, "System.IntPtr", "", [])]);
            definition = new(type.GetGenericArguments().Length,
                ImmutableDictionary<string, MethodShape>.Empty.Add(".ctor", constructor).Add("Invoke", RuntimeInvoke(type)));
            runtimeDelegates[key] = definition;
            return true;
        }

        private bool CollectTrustedDelegateConstructor(MemberReferenceHandle handle, MemberReference member)
        {
            bool methodGeneric = ContainsMethodParameter(EvidenceDecoder.Type(member.Parent));
            int? deferred = methodGeneric ? DeferredDelegateArity : null;
            if (!TrustedDefinition(member.Parent, out var definition, out var arguments, deferred)) return false;
            var actual = EvidenceDecoder.Method(member.Signature);
            if (!definition.Methods[".ctor"].Same(actual)) throw Invalid("Trusted delegate constructor signature does not match its provider definition.");
            var invoke = definition.Methods["Invoke"].Substitute(arguments);
            foreach (var part in invoke.Types) DemandEvidenceType(part, deferred);
            if (methodGeneric)
                methodGenericStandardMembers[MetadataTokens.GetToken(handle)] = invoke.Types.Concat(arguments).ToImmutableArray();
            trustedConstructors.Add(MetadataTokens.GetToken(handle), invoke);
            return true;
        }

        private void CollectStandardDelegateConstructor(MemberReferenceHandle handle, MemberReference member)
        {
            var type = EvidenceDecoder.Type(member.Parent);
            var root = type.Kind == NodeKind.Generic ? type.Children[0] : type;
            // The fixed standard surface binds to actual framework definitions. No author assembly is loaded.
            var assembly = root.Name == "System.Timers.ElapsedEventHandler"
                ? typeof(System.Timers.ElapsedEventHandler).Assembly : typeof(Action).Assembly;
            var runtimeType = assembly.GetType(root.Name, throwOnError: true)!;
            var shape = RuntimeInvoke(runtimeType);
            var arguments = type.Kind == NodeKind.Generic ? type.Children.RemoveAt(0) : ImmutableArray<Node>.Empty;
            if (arguments.Length != runtimeType.GetGenericArguments().Length)
                throw Invalid("Standard delegate generic arity does not match its framework definition.");
            var invoke = shape.Substitute(arguments);
            var token = MetadataTokens.GetToken(handle);
            bool methodGeneric = invoke.Types.Any(ContainsMethodParameter);
            // A MemberRef has no caller. Check concrete nodes here and bind its
            // method parameters separately at every actual newobj.
            foreach (var part in invoke.Types)
                DemandEvidenceType(part, methodGeneric ? DeferredDelegateArity : null);
            if (methodGeneric) methodGenericStandardMembers[token] = invoke.Types.ToImmutableArray();
            trustedConstructors.Add(token, invoke);
        }

        private static bool ContainsMethodParameter(Node node) =>
            node.Kind == NodeKind.MethodParameter || node.Children.Any(ContainsMethodParameter);

        private void CollectMethodGenericStandardMember(MemberReferenceHandle handle, MemberReference member)
        {
            if (member.Parent.Kind != HandleKind.TypeSpecification) return;
            var parent = EvidenceDecoder.Type(member.Parent);
            if (!ContainsMethodParameter(parent)) return;
            if (!IsTrustedStandardDelegate(member.Parent) &&
                !TrustedDefinition(member.Parent, out _, out _, DeferredDelegateArity)) return;
            var arguments = parent.Children.RemoveAt(0);
            foreach (var argument in arguments) DemandEvidenceType(argument, DeferredDelegateArity);
            methodGenericStandardMembers.Add(MetadataTokens.GetToken(handle), arguments);
        }

        private void ValidateTrustedMember(MemberReferenceHandle handle, MemberReference member, string name)
        {
            int? deferred = methodGenericStandardMembers.ContainsKey(MetadataTokens.GetToken(handle))
                ? DeferredDelegateArity : null;
            if (!TrustedDefinition(member.Parent, out var definition, out var arguments, deferred)) return;
            if (!definition.Methods.TryGetValue(name, out var method) || member.GetKind() != MemberReferenceKind.Method ||
                !method.Same(EvidenceDecoder.Method(member.Signature), SameRuntimeType))
                throw Invalid("Trusted delegate member signature does not match its provider definition.");
            if (name != ".ctor")
                foreach (var part in method.Substitute(arguments).Types) DemandEvidenceType(part, deferred);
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
                        signature.GenericParameterCount, signature.Header.IsInstance))
                {
                    HasValidatedMetadataSignature = true
                });
            }
            finally { decodingDelegateConstructor = false; }
        }

        private void DemandEvidenceType(Node node, int? methodArity = null)
        {
            if (node.Kind == NodeKind.Modified)
            {
                DemandEvidenceType(node.Children[1], methodArity);
                return;
            }
            if (node.Kind == NodeKind.MethodParameter && methodArity is int arity)
            {
                if (!int.TryParse(node.Name, out int index) || index < 0 || index >= arity)
                    throw Invalid("Trusted delegate method parameter is outside its constructing method.");
                return;
            }
            node.CheckSafe(int.MaxValue, includeChildren: !methodArity.HasValue);
            if (node.Kind == NodeKind.Named)
            {
                ValidateAssembly(node.Assembly);
                Demand(new(node.Assembly, ApiTargetKind.Type, node.Name));
            }
            foreach (var child in node.Children) DemandEvidenceType(child, methodArity);
        }

        private MethodShape Handler(EntityHandle handle, int? callerArity, out bool isStatic,
            ImmutableArray<Node> methodArguments = default)
        {
            var decoder = EvidenceDecoder;
            if (handle.Kind == HandleKind.MethodSpecification)
            {
                var spec = metadata.GetMethodSpecification((MethodSpecificationHandle)handle);
                var args = decoder.MethodArguments(spec);
                foreach (var arg in args) DemandEvidenceType(arg, callerArity);
                return Handler(spec.Method, callerArity, out isStatic, args);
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
                new(shape.Return.Display, shape.Parameters.Select(n => n.Display).ToImmutableArray(), shape.Arity, (shape.Header & 0x20) != 0))
            {
                HasValidatedMetadataSignature = true
            });
            if (shape.Arity != (methodArguments.IsDefault ? 0 : methodArguments.Length))
                throw Invalid("Trusted delegate handler generic method arguments do not match.");
            if (callerArity.HasValue && !typeArguments.IsDefault)
                foreach (var arg in typeArguments) DemandEvidenceType(arg, callerArity);
            isStatic = (shape.Header & 0x20) == 0;
            var resolved = shape.Substitute(typeArguments, methodArguments);
            foreach (var part in resolved.Types) DemandEvidenceType(part, callerArity);
            return resolved with { Header = 0x20, Arity = 0 };
        }

        private int? ValidateMethodGenericStandardMember(int token, MethodDefinitionHandle caller)
        {
            if (!methodGenericStandardMembers.TryGetValue(token, out var parts)) return null;
            var parameters = metadata.GetMethodDefinition(caller).GetGenericParameters();
            int index = 0;
            foreach (var parameter in parameters)
            {
                var definition = metadata.GetGenericParameter(parameter);
                if (definition.Parent != caller || definition.Index != index++)
                    throw Invalid("Invalid generic parameter ownership in the method using a standard delegate.");
            }
            foreach (var part in parts) DemandEvidenceType(part, parameters.Count);
            return parameters.Count;
        }

        private void ValidateTrustedHandler(EntityHandle handle, MethodShape invoke, MethodDefinitionHandle caller,
            int constructor, int offset, int? callerArity, byte[] bytes, int staticFunctionOffset,
            HashSet<int> branchTargets, ImmutableArray<ExceptionRegion> regions,
            ref List<LookupInstruction>? instructions)
        {
            // MethodSpec substitutions are expressed in the caller's scope. Only
            // compare after both signatures have been resolved in that scope.
            var handler = Handler(handle, callerArity, out bool isStatic);
            if (HandlerDifference(invoke, handler) is not { } difference) return;
            if (isStatic && staticFunctionOffset >= 0 && handler.Parameters.Length == invoke.Parameters.Length + 1
                && IsReference(handler.Parameters[0])
                && HandlerDifference(invoke, handler with { Parameters = handler.Parameters.RemoveAt(0) }) is null)
            {
                if (ProvesBoundDelegateReceiver(instructions ??= DecodeLookupInstructions(bytes),
                    staticFunctionOffset, handler.Parameters[0],
                    pe.GetMethodBody(metadata.GetMethodDefinition(caller).RelativeVirtualAddress),
                    branchTargets, regions))
                    return;
                if (relaxStructuralProofs)
                {
                    var callerDef = metadata.GetMethodDefinition(caller);
                    onRelaxedProof?.Invoke($"[relaxed-proof] closed-static-delegate {DefinitionTypeName(callerDef.GetDeclaringType(), 0)}::{Identifier(callerDef.Name)} IL_{offset:X4}");
                    return;
                }
            }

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
            if (actual.Return.Kind == NodeKind.Modified && expected.Return.Kind != NodeKind.Modified)
                return "a readonly managed-reference return cannot supply a writable delegate return";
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
            source = source.Unmodified;
            target = target.Unmodified;
            var remaining = 256;
            return ReferenceConversion(source, target, new HashSet<string>(StringComparer.Ordinal), ref remaining);
        }

        private bool ReferenceConversion(Node source, Node target, HashSet<string> visited, ref int remaining)
        {
            if (--remaining < 0) throw Invalid("Delegate reference conversion exceeds the metadata traversal limit.");
            if (source.Same(target, SameRuntimeType)) return true;
            if (!IsReference(source) || !IsReference(target)) return false;
            if (SameDefinition(source, target)) return true;
            if (target.Kind == NodeKind.Primitive && target.Name == "System.Object") return true;
            var key = source.Display + "[" + source.Assembly + "]>" + target.Display + "[" + target.Assembly + "]";
            if (!visited.Add(key)) return false;
            try
            {
                if (source.Kind == NodeKind.SzArray && target.Kind == NodeKind.SzArray)
                    return IsReference(source.Children[0]) && IsReference(target.Children[0]) &&
                        ReferenceConversion(source.Children[0], target.Children[0], visited, ref remaining);
                if (source.Kind is NodeKind.SzArray or NodeKind.Array)
                {
                    // Only vectors have the CLR's generic collection interfaces.
                    // The verified framework definition, not a matching type name,
                    // identifies this array-specific managed reference conversion.
                    if (source.Kind == NodeKind.SzArray && target is { Kind: NodeKind.Generic, Children: [var root, var item] } &&
                        VerifiedRuntimeType(root) is { } contract &&
                        (contract == typeof(IEnumerable<>) || contract == typeof(ICollection<>) || contract == typeof(IList<>) ||
                         contract == typeof(IReadOnlyCollection<>) || contract == typeof(IReadOnlyList<>)))
                        return source.Children[0].Same(item, SameRuntimeType) ||
                            IsReference(source.Children[0]) && IsReference(item) &&
                            ReferenceConversion(source.Children[0], item, visited, ref remaining);
                    // Array's real base/interface metadata also covers nongeneric
                    // interfaces and multidimensional arrays, never boxing elements.
                    if (ReferenceConversion(RuntimeType(typeof(Array)), target, visited, ref remaining)) return true;
                }
                if (source.Kind == NodeKind.Generic && target.Kind == NodeKind.Generic &&
                    SameDefinition(source.Children[0], target.Children[0]) && source.Children.Length == target.Children.Length &&
                    ReferenceDefinition(source.Children[0]) is { } generic && generic.Parameters.Length == source.Children.Length - 1 &&
                    (generic.IsInterface || generic.Parents.Any(parent => parent.Name == "System.MulticastDelegate" && HasFrameworkIdentity(parent.Assembly))))
                {
                    var compatible = true;
                    for (var index = 0; index < generic.Parameters.Length; index++)
                    {
                        var from = source.Children[index + 1];
                        var to = target.Children[index + 1];
                        if (from.Same(to, SameRuntimeType)) continue;
                        var variance = generic.Parameters[index] & GenericParameterAttributes.VarianceMask;
                        compatible &= variance switch
                        {
                            GenericParameterAttributes.Covariant => ReferenceConversion(from, to, visited, ref remaining),
                            GenericParameterAttributes.Contravariant => ReferenceConversion(to, from, visited, ref remaining),
                            _ => false
                        };
                    }
                    if (compatible) return true;
                }
                var definition = source.Kind == NodeKind.Generic ? source.Children[0] : source;
                if (ReferenceDefinition(definition) is not { } fact) return false;
                var arguments = source.Kind == NodeKind.Generic ? source.Children.RemoveAt(0) : ImmutableArray<Node>.Empty;
                foreach (var parent in fact.Parents)
                    if (ReferenceConversion(parent.Substitute(arguments), target, visited, ref remaining)) return true;
                return false;
            }
            finally { visited.Remove(key); }
        }

        private bool SameDefinition(Node left, Node right) => left.Kind == NodeKind.Named && right.Kind == NodeKind.Named &&
            left.Name == right.Name && (StringComparer.OrdinalIgnoreCase.Equals(left.Assembly, right.Assembly) || SameRuntimeType(left, right));

        private bool IsReference(Node type)
        {
            if (type.Kind == NodeKind.Primitive) return type.Name is "System.Object" or "System.String";
            if (type.Kind is NodeKind.SzArray or NodeKind.Array) return true;
            var root = type.Kind == NodeKind.Generic ? type.Children[0] : type;
            if (root.Kind != NodeKind.Named) return false;
            return ReferenceDefinition(root) is { } definition ? !definition.IsValueType
                : root.SignatureKind == (byte)SignatureTypeKind.Class;
        }

        private ReferenceType? ReferenceDefinition(Node type)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(type.Assembly, ownIdentity))
                return ownedReferenceTypes.GetValueOrDefault(type.Name);
            if (privateDelegateDefinitions?.TryGetValue(type.Assembly, out var author) == true)
                return author.ReferenceTypes.GetValueOrDefault(type.Name);
            if (trustedDelegateProviders?.TryGetValue(type.Assembly, out var provider) == true)
                return provider.ReferenceTypes.GetValueOrDefault(type.Name);
            if (VerifiedRuntimeType(type) is { } runtimeType)
            {
                var parents = runtimeType.GetInterfaces().Select(RuntimeType).ToList();
                if (runtimeType.BaseType is { } parent) parents.Add(RuntimeType(parent));
                return new(runtimeType.IsGenericTypeDefinition
                    ? runtimeType.GetGenericArguments().Select(parameter => parameter.GenericParameterAttributes).ToImmutableArray() : [],
                    parents.ToImmutableArray(), runtimeType.IsInterface, runtimeType.IsValueType);
            }
            return null;
        }

        private bool SameRuntimeType(Node left, Node right)
        {
            if (resolveVerifiedRuntime is null || left.Kind != NodeKind.Named || right.Kind != NodeKind.Named ||
                left.Name != right.Name || left.SignatureKind != right.SignatureKind ||
                left.Name.IndexOfAny(['[', ']', ',', '&', '*', '\\']) >= 0) return false;
            if (!IsBcl(left.Assembly) || !IsBcl(right.Assembly))
            {
                // Invoke may use the runtime version while the handler references an earlier contract.
                // Require the same signed identity apart from version and verify both bindings independently.
                var a = new AssemblyName(left.Assembly);
                var b = new AssemblyName(right.Assembly);
                if (a.Name != b.Name || a.Version == b.Version || a.CultureName != b.CultureName ||
                    a.ContentType != AssemblyContentType.Default || b.ContentType != AssemblyContentType.Default ||
                    ((a.Flags | b.Flags) & AssemblyNameFlags.Retargetable) != 0 ||
                    a.GetPublicKeyToken() is not { Length: 8 } token || !token.AsSpan().SequenceEqual(b.GetPublicKeyToken()))
                    return false;
                return VerifiedRuntimeType(left) is { } actual && actual.Assembly.GetName().Name == a.Name &&
                    actual.IsValueType == (left.SignatureKind == (byte)SignatureTypeKind.ValueType) &&
                    ReferenceEquals(actual, VerifiedRuntimeType(right));
            }
            var core = typeof(object).Assembly;
            var definition = core.GetType(left.Name, throwOnError: false);
            return definition is { IsVisible: true } && definition.FullName == left.Name && definition.Assembly == core &&
                definition.IsValueType == (left.SignatureKind == (byte)SignatureTypeKind.ValueType) &&
                ResolvesRuntimeType(left.Assembly, definition) && ResolvesRuntimeType(right.Assembly, definition);
        }

        private bool ResolvesRuntimeType(string identity, Type definition)
        {
            var assembly = ResolveVerifiedRuntimeCached(identity);
            return assembly is not null && assembly.GetType(definition.FullName!, throwOnError: false) == definition;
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
