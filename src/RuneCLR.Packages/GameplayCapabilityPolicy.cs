using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace RuneCLR.Packages;

/// <summary>Rejects metadata outside the initial synchronous gameplay API profile without loading author code.
/// This is a static compatibility gate, not semantic IL verification, execution metering or a security sandbox.</summary>
public static partial class GameplayCapabilityPolicy
{
    public const string Profile = "managed-il-gameplay-v1";

    public static void Validate(ReadOnlyMemory<byte> image, IReadOnlyCollection<string> privateAssemblyIdentities,
        string contractAssemblyIdentity,
        string? hostInterface = null, IReadOnlyCollection<string>? allowedMethods = null)
        => ValidateCore(image, privateAssemblyIdentities, contractAssemblyIdentity, hostInterface, allowedMethods, null);

    /// <summary>Validates the managed-IL envelope with a trusted caller's target policy.
    /// Versioned packages still use the fixed gameplay profile; this does not select a new loader profile.</summary>
    public static void ValidateWithApiPolicy(ReadOnlyMemory<byte> image, IReadOnlyCollection<string> privateAssemblyIdentities,
        string contractAssemblyIdentity, IApiAccessPolicy apiPolicy,
        string? hostInterface = null, IReadOnlyCollection<string>? allowedMethods = null, bool allowReflectionTypeTokens = false,
        bool allowSessionAssemblyNames = false)
    {
        ArgumentNullException.ThrowIfNull(apiPolicy);
        ValidateCore(image, privateAssemblyIdentities, contractAssemblyIdentity, hostInterface, allowedMethods, apiPolicy,
            allowReflectionTypeTokens, allowSessionAssemblyNames);
    }

    /// <summary>Grouped-host admission: same ValidateCore as ValidateWithApiPolicy, plus the
    /// metadata-proven managed delegate constructor exception, with the group's type-token/name options.
    /// External loaders opt in separately through ValidateWithStandardManagedDelegates;
    /// Validate and ValidateWithApiPolicy keep their legacy strict behavior.</summary>
    internal static void ValidateGroupedHostWithApiPolicy(ReadOnlyMemory<byte> image,
        IReadOnlyCollection<string> privateAssemblyIdentities, string contractAssemblyIdentity, IApiAccessPolicy apiPolicy)
    {
        ArgumentNullException.ThrowIfNull(apiPolicy);
        ValidateCore(image, privateAssemblyIdentities, contractAssemblyIdentity, null, null, apiPolicy,
            allowReflectionTypeTokens: true, allowSessionAssemblyNames: true, allowManagedDelegateConstruction: true);
    }

    private static void ValidateCore(ReadOnlyMemory<byte> image, IReadOnlyCollection<string> privateAssemblyIdentities,
        string contractAssemblyIdentity, string? hostInterface, IReadOnlyCollection<string>? allowedMethods, IApiAccessPolicy? apiPolicy,
        bool allowReflectionTypeTokens = false, bool allowSessionAssemblyNames = false,
        bool allowManagedDelegateConstruction = false,
        ImmutableDictionary<string, TrustedDelegateProvider>? trustedDelegateProviders = null,
        Func<AssemblyName, Assembly?>? resolveVerifiedRuntime = null,
        ImmutableDictionary<string, TrustedDelegateProvider>? privateDelegateDefinitions = null,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? privateConsumerImages = null,
        bool relaxStructuralProofs = false,
        Action<string>? onRelaxedProof = null)
    {
        ArgumentNullException.ThrowIfNull(privateAssemblyIdentities);
        if (image.IsEmpty || image.Length > ManagedAssemblyInspector.MaximumImageBytes)
            throw Invalid("Provide a nonempty assembly within the managed-IL image limit.");
        try
        {
            using var pe = ManagedAssemblyInspector.OpenOwnedPEReader(image);
            var reader = pe.GetMetadataReader(MetadataReaderOptions.None);
            new Inspection(reader, pe, privateAssemblyIdentities, contractAssemblyIdentity, hostInterface, allowedMethods, apiPolicy,
                allowReflectionTypeTokens, allowSessionAssemblyNames, allowManagedDelegateConstruction, trustedDelegateProviders, resolveVerifiedRuntime,
                privateDelegateDefinitions, privateConsumerImages, relaxStructuralProofs, onRelaxedProof).Validate();
        }
        catch (Exception error) when (error is BadImageFormatException or ArgumentException or
            InvalidOperationException or IndexOutOfRangeException or OverflowException)
        {
            throw Invalid($"Malformed capability metadata or IL: {error.Message}", error);
        }
    }

    private static InvalidDataException Invalid(string message, Exception? inner = null)
    {
        var prefix = $"Capability profile '{Profile}': ";
        const int maximumCharacters = 2_048;
        var remaining = maximumCharacters - prefix.Length;
        return new(prefix + (message.Length > remaining ? message[..(remaining - 3)] + "..." : message), inner);
    }

    // Names are enumerated per type. Signatures are checked independently, including unused helpers and attributes.
    // Accepted framework calls can still allocate heavily or execute for a long time; there is no cost bound here.
    private static readonly Dictionary<string, HashSet<string>> Framework = CreateFrameworkSurface();
    private static readonly Dictionary<string, HashSet<string>> Contract = new(StringComparer.Ordinal)
    {
        ["RuneCLR.IMapScript"] = Members("OnStart OnTick OnStop"),
        // Signal, RaiseSignal, the tick schedule, Repeat, host-completed work, resource registration, and host-posted events are intentionally absent.
        // Delegate callbacks stay denied, and this profile has no timer or async surface.
        ["RuneCLR.IMapContext"] = Members("get_MapId SpawnEntity DestroyEntity Log Charge"),
        ["RuneCLR.EntityId"] = Members(".ctor get_Value set_Value Equals GetHashCode ToString Deconstruct op_Equality op_Inequality"),
        ["RuneCLR.MapTick"] = Members(".ctor get_Index set_Index get_Delta set_Delta Equals GetHashCode ToString Deconstruct op_Equality op_Inequality")
    };

    private static HashSet<string> Members(string names) => new(names.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    private static Dictionary<string, HashSet<string>> CreateFrameworkSurface()
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Add(string type, string names) => result.Add(type, Members(names));
        Add("System.Object", ".ctor Equals ReferenceEquals GetHashCode ToString");
        Add("System.ValueType", "Equals GetHashCode ToString");
        Add("System.Enum", "Equals GetHashCode ToString HasFlag");
        foreach (var scalar in new[] { "Boolean", "Byte", "SByte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64", "Single", "Double", "Char" })
            Add("System." + scalar, "CompareTo Equals GetHashCode ToString Parse TryParse IsNaN IsInfinity IsFinite IsNegativeInfinity IsPositiveInfinity IsAscii IsAsciiDigit IsDigit IsLetter IsLetterOrDigit IsLower IsUpper IsWhiteSpace ToLowerInvariant ToUpperInvariant");
        Add("System.Decimal", ".ctor Compare CompareTo Equals GetHashCode ToString Parse TryParse Abs Ceiling Floor Round Truncate Add Subtract Multiply Divide Remainder Negate ToInt32 ToInt64 ToDouble ToSingle op_Implicit op_Explicit op_Addition op_Subtraction op_Multiply op_Division op_Modulus op_UnaryNegation op_Increment op_Decrement op_Equality op_Inequality op_LessThan op_LessThanOrEqual op_GreaterThan op_GreaterThanOrEqual");
        Add("System.String", ".ctor get_Length get_Chars Concat Equals Compare CompareOrdinal CompareTo GetHashCode ToString IsNullOrEmpty IsNullOrWhiteSpace Contains StartsWith EndsWith IndexOf LastIndexOf Substring Remove Replace Split Trim TrimStart TrimEnd ToLowerInvariant ToUpperInvariant ToCharArray Join op_Equality op_Inequality");
        Add("System.StringComparison", "");
        Add("System.MidpointRounding", "");
        const string math = "Abs Acos Acosh Asin Asinh Atan Atan2 Atanh BitDecrement BitIncrement Cbrt Ceiling Clamp CopySign Cos Cosh Exp Floor FusedMultiplyAdd IEEERemainder Log Log2 Log10 Max Min Pow Round Sign Sin Sinh Sqrt Tan Tanh Truncate DivRem BigMul ScaleB";
        Add("System.Math", math);
        Add("System.MathF", math);
        Add("System.TimeSpan", ".ctor get_Ticks get_Days get_Hours get_Minutes get_Seconds get_Milliseconds get_TotalDays get_TotalHours get_TotalMinutes get_TotalSeconds get_TotalMilliseconds FromTicks FromDays FromHours FromMinutes FromSeconds FromMilliseconds Add Subtract Duration Negate Compare CompareTo Equals GetHashCode ToString op_Addition op_Subtraction op_UnaryNegation op_UnaryPlus op_Equality op_Inequality op_LessThan op_LessThanOrEqual op_GreaterThan op_GreaterThanOrEqual");
        Add("System.Array", "get_Length get_LongLength get_Rank GetLength GetLongLength GetLowerBound GetUpperBound Clear Copy Resize Empty IndexOf LastIndexOf Reverse Sort");
        Add("System.IDisposable", "Dispose");
        Add("System.IComparable", "CompareTo");
        Add("System.IComparable`1", "CompareTo");
        Add("System.IEquatable`1", "Equals");
        Add("System.Collections.IEnumerable", "GetEnumerator");
        Add("System.Collections.IEnumerator", "get_Current MoveNext Reset");
        Add("System.Collections.Generic.IEnumerable`1", "GetEnumerator");
        Add("System.Collections.Generic.IEnumerator`1", "get_Current");
        Add("System.Collections.Generic.ICollection`1", "get_Count get_IsReadOnly Add Clear Contains CopyTo Remove");
        Add("System.Collections.Generic.IList`1", "get_Item set_Item IndexOf Insert RemoveAt");
        Add("System.Collections.Generic.IReadOnlyCollection`1", "get_Count");
        Add("System.Collections.Generic.IReadOnlyList`1", "get_Item");
        Add("System.Collections.Generic.IDictionary`2", "get_Item set_Item get_Keys get_Values Add ContainsKey Remove TryGetValue");
        Add("System.Collections.Generic.IReadOnlyDictionary`2", "get_Item get_Keys get_Values ContainsKey TryGetValue");
        Add("System.Collections.Generic.IEqualityComparer`1", "Equals GetHashCode");
        Add("System.Collections.Generic.EqualityComparer`1", "get_Default Equals GetHashCode");
        Add("System.Collections.Generic.List`1", ".ctor get_Count get_Capacity set_Capacity get_Item set_Item Add AddRange Clear Contains CopyTo GetEnumerator IndexOf Insert InsertRange Remove RemoveAt RemoveRange Reverse Sort ToArray TrimExcess");
        Add("System.Collections.Generic.List`1+Enumerator", "get_Current MoveNext Dispose");
        Add("System.Collections.Generic.Dictionary`2", ".ctor get_Count get_Item set_Item get_Keys get_Values Add Clear ContainsKey ContainsValue GetEnumerator Remove TryAdd TryGetValue EnsureCapacity TrimExcess");
        Add("System.Collections.Generic.Dictionary`2+Enumerator", "get_Current MoveNext Dispose");
        Add("System.Collections.Generic.Dictionary`2+KeyCollection", "get_Count Contains CopyTo GetEnumerator");
        Add("System.Collections.Generic.Dictionary`2+ValueCollection", "get_Count Contains CopyTo GetEnumerator");
        Add("System.Collections.Generic.Dictionary`2+KeyCollection+Enumerator", "get_Current MoveNext Dispose");
        Add("System.Collections.Generic.Dictionary`2+ValueCollection+Enumerator", "get_Current MoveNext Dispose");
        Add("System.Collections.Generic.KeyValuePair`2", ".ctor get_Key get_Value Deconstruct ToString");
        foreach (var exception in new[] { "Exception", "SystemException", "ArgumentException", "ArgumentNullException", "ArgumentOutOfRangeException", "InvalidOperationException", "ArithmeticException", "DivideByZeroException", "OverflowException", "IndexOutOfRangeException", "NullReferenceException", "NotSupportedException" })
            Add("System." + exception, ".ctor get_Message");
        foreach (var attribute in new[] { "CompilationRelaxationsAttribute", "NullableAttribute", "NullableContextAttribute", "RefSafetyRulesAttribute", "CompilerGeneratedAttribute", "IsReadOnlyAttribute", "IsUnmanagedAttribute", "IsExternalInit", "ParamCollectionAttribute" })
            Add("System.Runtime.CompilerServices." + attribute, ".ctor");
        Add("System.Runtime.CompilerServices.RuntimeCompatibilityAttribute", ".ctor set_WrapNonExceptionThrows");
        // This single known ref-struct is supported for ordinary C# interpolation; Span and author ref-structs are not.
        Add("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", ".ctor AppendLiteral AppendFormatted ToStringAndClear");
        Add("System.Diagnostics.DebuggableAttribute", ".ctor");
        Add("System.Diagnostics.DebuggableAttribute+DebuggingModes", "");
        Add("System.Runtime.Versioning.TargetFrameworkAttribute", ".ctor set_FrameworkDisplayName");
        Add("System.Type", "get_Name get_FullName get_IsArray get_IsClass get_IsEnum get_IsValueType get_IsGenericType get_IsGenericTypeDefinition get_ContainsGenericParameters GetGenericArguments GetElementType IsAssignableFrom IsInstanceOfType");
        // Parameter metadata is a read-only reflection surface. MethodBase and
        // ParameterInfo are intentionally limited to metadata access; executable
        // attribute materialization (GetCustomAttributes) is not included.
        Add("System.Reflection.MemberInfo", "get_Name get_DeclaringType get_MetadataToken get_MemberType");
        Add("System.Reflection.MethodBase", "GetParameters");
        Add("System.Reflection.ParameterInfo", "get_Name get_Position get_IsIn get_IsOut get_IsOptional get_Attributes get_ParameterType get_Member");
        Add("System.Reflection.ParameterAttributes", "");
        Add("System.Reflection.MemberTypes", "");
        Add("System.Reflection.CustomAttributeData", "get_AttributeType get_ConstructorArguments get_NamedArguments");
        Add("System.Reflection.CustomAttributeTypedArgument", "get_ArgumentType get_Value");
        Add("System.Reflection.CustomAttributeNamedArgument", "get_MemberInfo get_TypedValue");
        foreach (var attribute in new[] { "AssemblyCompanyAttribute", "AssemblyConfigurationAttribute", "AssemblyCopyrightAttribute", "AssemblyDescriptionAttribute", "AssemblyFileVersionAttribute", "AssemblyInformationalVersionAttribute", "AssemblyProductAttribute", "AssemblyTitleAttribute", "AssemblyVersionAttribute", "AssemblyMetadataAttribute" })
            Add("System.Reflection." + attribute, ".ctor");
        return result;
    }

    private sealed record Shape(string Name, string Assembly, bool Private, string? EncodedName = null,
        bool IsByRef = false, TypeReferenceHandle InModifier = default)
    {
        internal string SignatureName => EncodedName ?? Name;
    }

    private sealed partial class Inspection : ISignatureTypeProvider<Shape, object?>
    {
        private readonly MetadataReader metadata;
        private readonly PEReader pe;
        private readonly HashSet<string> privateIdentities = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<TypeReferenceHandle, bool> readonlyByRefModifiers = new();
        private readonly string ownIdentity;
        private readonly IApiAccessPolicy apiPolicy;
        private readonly bool allowReflectionTypeTokens;
        private readonly bool allowSessionAssemblyNames;
        private readonly bool allowManagedDelegateConstruction;
        private readonly IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? privateConsumerImages;
        private readonly bool relaxStructuralProofs;
        private readonly Action<string>? onRelaxedProof;
        private bool decodingDelegateConstructor;
        private int depth;
        private int activeSpecificationBytes;
        private readonly BoundedSignature.WorkBudget signatureWork = new();
        private readonly string?[] assemblyReferenceIdentities;
        private readonly string?[] definitionTypeNames;
        private readonly int[] definitionTypeDepths;
        private readonly Shape?[] resolvedTypeDefinitions;
        private readonly (Shape Shape, int NestingDepth)?[] resolvedTypeReferences;
        private readonly HashSet<string> validatedAssemblies = new(StringComparer.Ordinal);
        private readonly HashSet<int> reusableBranchTargets = new();
        private int[] reusableInstructionStartMarks = [];
        private int instructionStartMarkEpoch;

        private void CheckEncodedSignature(BlobHandle handle, SignatureKind? kind) =>
            BoundedSignature.Check(metadata, handle, kind, budget: signatureWork);

        private void CheckEncodedSignature(MethodSpecification method) =>
            BoundedSignature.Check(metadata, method, signatureWork);

        internal Inspection(MetadataReader metadata, PEReader pe, IReadOnlyCollection<string> identities, string contract,
            string? hostInterface = null, IReadOnlyCollection<string>? allowedMethods = null, IApiAccessPolicy? apiPolicy = null,
            bool allowReflectionTypeTokens = false, bool allowSessionAssemblyNames = false,
            bool allowManagedDelegateConstruction = false,
            ImmutableDictionary<string, TrustedDelegateProvider>? trustedDelegateProviders = null,
            Func<AssemblyName, Assembly?>? resolveVerifiedRuntime = null,
            ImmutableDictionary<string, TrustedDelegateProvider>? privateDelegateDefinitions = null,
            IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? privateConsumerImages = null,
            bool relaxStructuralProofs = false,
            Action<string>? onRelaxedProof = null)
        {
            this.metadata = metadata;
            this.pe = pe;
            assemblyReferenceIdentities = new string?[metadata.GetTableRowCount(TableIndex.AssemblyRef) + 1];
            var typeDefCount = metadata.GetTableRowCount(TableIndex.TypeDef) + 1;
            definitionTypeNames = new string?[typeDefCount];
            definitionTypeDepths = new int[typeDefCount];
            resolvedTypeDefinitions = new Shape?[typeDefCount];
            resolvedTypeReferences = new (Shape Shape, int NestingDepth)?[metadata.GetTableRowCount(TableIndex.TypeRef) + 1];
            var definition = metadata.GetAssemblyDefinition();
            var ownName = new AssemblyName
            {
                Name = metadata.GetString(definition.Name), Version = definition.Version,
                CultureName = metadata.GetString(definition.Culture)
            };
            var publicKey = metadata.GetBlobBytes(definition.PublicKey);
            if (publicKey.Length > 0) ownName.SetPublicKey(publicKey);
            else ownName.SetPublicKeyToken([]);
            ownIdentity = ownName.FullName!;
            evidenceDecoder = new(metadata, ownIdentity, signatureWork);
            this.trustedDelegateProviders = trustedDelegateProviders;
            this.privateDelegateDefinitions = privateDelegateDefinitions;
            this.privateConsumerImages = privateConsumerImages;
            this.relaxStructuralProofs = relaxStructuralProofs;
            this.onRelaxedProof = onRelaxedProof;
            this.resolveVerifiedRuntime = resolveVerifiedRuntime;
            if (trustedDelegateProviders is not null)
            {
                var sessionNames = identities.Append(ownIdentity).Select(i => new AssemblyName(i).Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (trustedDelegateProviders.Values.Any(p => sessionNames.Contains(new AssemblyName(p.AssemblyIdentity).Name)))
                    throw Invalid("Trusted delegate providers cannot also be author/private assemblies.");
            }
            this.apiPolicy = apiPolicy ?? CreateApiPolicy(identities.Append(ownIdentity).ToArray(), contract, hostInterface, allowedMethods);
            this.allowReflectionTypeTokens = allowReflectionTypeTokens;
            this.allowSessionAssemblyNames = allowSessionAssemblyNames;
            this.allowManagedDelegateConstruction = allowManagedDelegateConstruction;
            foreach (var identity in identities)
            {
                var full = FullIdentity(identity);
                if (!allowSessionAssemblyNames && Reserved(new AssemblyName(full).Name!))
                    throw Invalid($"Private assembly '{full}' spoofs a framework or host assembly name.");
                privateIdentities.Add(full);
            }
        }

        internal void Validate()
        {
            var definition = metadata.GetAssemblyDefinition();
            var ownName = metadata.GetString(definition.Name);
            if (!allowSessionAssemblyNames && Reserved(ownName)) throw Invalid($"Author assembly '{ownName}' spoofs a framework or host assembly name.");
            foreach (var handle in metadata.AssemblyReferences) ValidateAssembly(ReferenceIdentity(handle));
            CollectUnmanagedConstraints();
            if (allowReflectionTypeTokens && resolveVerifiedRuntime is not null)
            {
                ProveDefaultBinderLookups();
                ProveInlineArrays();
                ProveOwnModuleIdentityReads();
                ProveOwnEmbeddedResourceReads();
                ProveGeneratedRegexTimeoutReads();
                ProveOwnAssemblyMetadataReads();
                ProveOwnAssemblyTypeEnumerations();
            }
            foreach (var handle in metadata.TypeReferences)
            {
                if (unmanagedConstraintMarkers.Contains(handle)) continue;
                // The table alone cannot distinguish a readonly-byref modifier from
                // a reference to the attribute as a type. Check its uses below.
                if (IsFrameworkTypeReference(handle, "System.Runtime.InteropServices", "InAttribute"))
                    readonlyByRefModifiers.Add(handle, false);
                else
                    _ = ResolveTypeReference(metadata, handle, inlineTypes.Contains(handle),
                        provenModuleIdentityTypes.Contains(handle),
                        provenGeneratedRegexTimeoutTypes.Contains(handle),
                        provenOwnAssemblyMetadataTypes.Contains(handle));
            }
            ValidateFinalizerSlots();
            for (var row = 1; row <= metadata.GetTableRowCount(TableIndex.TypeSpec); row++)
            {
                var handle = MetadataTokens.TypeSpecificationHandle(row);
                if (unmanagedConstraintTypes.TryGetValue(handle, out var baseType)) _ = Type(baseType);
                else _ = GetTypeFromSpecification(metadata, null, handle, 0);
            }
            foreach (var handle in metadata.TypeDefinitions)
            {
                try
                {
                var type = metadata.GetTypeDefinition(handle);
                _ = Identifier(type.Name);
                _ = Identifier(type.Namespace);
                if (!type.BaseType.IsNil) _ = Type(type.BaseType);
                foreach (var implementation in type.GetInterfaceImplementations())
                    _ = Type(metadata.GetInterfaceImplementation(implementation).Interface);
                foreach (var attribute in type.GetCustomAttributes())
                {
                    var ctor = metadata.GetCustomAttribute(attribute).Constructor;
                    if (ctor.Kind != HandleKind.MemberReference) continue;
                    var marker = metadata.GetMemberReference((MemberReferenceHandle)ctor);
                    if (Type(marker.Parent).Name != "System.Runtime.CompilerServices.IsByRefLikeAttribute") continue;
                    // Only the trusted-host intake supports stack-only value types.
                    // A marker alone cannot authorize explicit layouts or raw ref fields.
                    if (trustedDelegateProviders is null ||
                        !IsFrameworkTypeReference(marker.Parent, "System.Runtime.CompilerServices", "IsByRefLikeAttribute") ||
                        !IsFrameworkTypeReference(type.BaseType, "System", "ValueType") ||
                        (type.Attributes & (TypeAttributes.Sealed | TypeAttributes.ExplicitLayout | TypeAttributes.Interface)) != TypeAttributes.Sealed ||
                        !metadata.StringComparer.Equals(marker.Name, ".ctor") ||
                        !metadata.GetBlobBytes(marker.Signature).AsSpan().SequenceEqual(new byte[] { 0x20, 0, 1 }))
                        throw Invalid("Unsupported author byref-like type or marker.");
                    authorStackTypes.Add(DefinitionTypeName(handle, 0));
                    authorStackTypeHandles.Add(handle);
                    foreach (var fieldHandle in type.GetFields())
                    {
                        var field = metadata.GetFieldDefinition(fieldHandle);
                        CheckEncodedSignature(field.Signature, SignatureKind.Field);
                        if (field.DecodeSignature(this, null).IsByRef)
                            throw Invalid("Author byref-like types cannot store raw references.");
                    }
                }
                }
                catch (InvalidDataException error) when (!HasDiagnosticSource(error.Message))
                {
                    throw WithTypeContext(error, handle);
                }
            }
            // Opt-in routes: identify metadata-proven managed delegate constructors before any body scan.
            if (allowReflectionTypeTokens) CollectStaticByteSpanConstructors();
            var delegateConstructorTokens = allowManagedDelegateConstruction
                ? CollectManagedDelegateConstructors()
                : new HashSet<int>();

            foreach (var handle in metadata.FieldDefinitions)
            {
                var field = metadata.GetFieldDefinition(handle);
                CheckEncodedSignature(field.Signature, SignatureKind.Field);
                _ = field.DecodeSignature(this, null);
            }
            foreach (var handle in metadata.MethodDefinitions)
            {
                try
                {
                    var method = metadata.GetMethodDefinition(handle);
                    decodingDelegateConstructor = ownedDelegateConstructors.Contains(handle);
                    try { CheckSignature(DecodeMethod(method.Signature)); }
                    finally { decodingDelegateConstructor = false; }
                    if (metadata.GetString(metadata.GetTypeDefinition(method.GetDeclaringType()).Name) == "<Module>")
                        throw Invalid("Module initializers and global module methods are unsupported.");
                    if (method.RelativeVirtualAddress == 0) continue;
                    var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                    ImmutableArray<Shape> localTypes = [];
                    if (!body.LocalSignature.IsNil)
                    {
                        var locals = metadata.GetStandaloneSignature(body.LocalSignature);
                        localTypes = CheckLocalSignature(locals);
                    }
                    foreach (var region in body.ExceptionRegions)
                        if (region.Kind == ExceptionRegionKind.Catch) _ = Type(region.CatchType);
                    CheckInstructions(body.GetILBytes()!, delegateConstructorTokens, body.ExceptionRegions, localTypes, handle);
                }
                catch (InvalidDataException error) when (!HasDiagnosticSource(error.Message))
                {
                    throw WithMethodContext(error, handle);
                }
            }
            var iteratorThreadIds = IteratorThreadAffinity.SafeGetterTokens(pe, metadata);
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                var provenInline = inlineMembers.Contains(handle);
                var provenModuleIdentity = provenModuleIdentityMembers.Contains(handle);
                var provenGeneratedRegexTimeout = provenGeneratedRegexTimeoutMembers.Contains(handle);
                var provenOwnAssemblyMetadata = provenOwnAssemblyMetadataMembers.Contains(handle);
                var declaring = provenInline
                    ? ResolveTypeReference(metadata, (TypeReferenceHandle)member.Parent, true)
                    : provenModuleIdentity && member.Parent.Kind == HandleKind.TypeReference
                    ? ResolveTypeReference(metadata, (TypeReferenceHandle)member.Parent, moduleIdentity: true)
                    : provenGeneratedRegexTimeout && member.Parent.Kind == HandleKind.TypeReference
                    ? ResolveTypeReference(metadata, (TypeReferenceHandle)member.Parent, generatedRegexTimeout: true)
                    : provenOwnAssemblyMetadata && member.Parent.Kind == HandleKind.TypeReference
                    ? ResolveTypeReference(metadata, (TypeReferenceHandle)member.Parent, ownAssemblyMetadata: true)
                    : Type(member.Parent);
                var name = Identifier(member.Name);
                ValidateTrustedMember(handle, member, name);
                ApiMethodSignature? methodShape = null;
                if (member.GetKind() == MemberReferenceKind.Method)
                {
                    decodingDelegateConstructor = delegateConstructorTokens.Contains(MetadataTokens.GetToken(handle));
                    decodingStaticByteSpanConstructor = provenStaticByteSpanConstructors.Contains(MetadataTokens.GetToken(handle));
                    decodingModuleIdentity = provenModuleIdentity;
                    MethodSignature<Shape> signature;
                    try { signature = DecodeMethod(member.Signature); }
                    catch (InvalidDataException error)
                    {
                        throw Invalid($"{error.Message} MemberRef 0x{MetadataTokens.GetToken(handle):X8} {LogName(declaring.SignatureName)}::{LogName(name)}");
                    }
                    finally
                    {
                        decodingDelegateConstructor = false;
                        decodingStaticByteSpanConstructor = false;
                        decodingModuleIdentity = false;
                    }
                    CheckSignature(signature);
                    ImmutableArray<string> paramNames;
                    var paramCount = signature.ParameterTypes.Length;
                    if (paramCount == 0) paramNames = ImmutableArray<string>.Empty;
                    else
                    {
                        var builder = ImmutableArray.CreateBuilder<string>(paramCount);
                        for (int i = 0; i < paramCount; i++) builder.Add(signature.ParameterTypes[i].SignatureName);
                        paramNames = builder.MoveToImmutable();
                    }
                    methodShape = new(signature.ReturnType.SignatureName, paramNames,
                        signature.GenericParameterCount, signature.Header.IsInstance);
                }
                else
                {
                    CheckEncodedSignature(member.Signature, SignatureKind.Field);
                    _ = member.DecodeFieldSignature(this, null);
                }
                if (iteratorThreadIds.Contains(MetadataTokens.GetToken(handle)))
                    continue;
                if (IsArrayMemberParent(member.Parent))
                {
                    if (methodShape is null || name is not (".ctor" or "Get" or "Set" or "Address"))
                        throw Invalid("Unsupported CLR array member.");
                    // The element type and signature have already been checked. The CLR
                    // defines these intrinsic members on the array, not on its element type.
                    Demand(new(typeof(Array).Assembly.FullName!, ApiTargetKind.Method, "System.Array", name, methodShape)
                    {
                        HasValidatedMetadataSignature = true
                    });
                }
                else
                {
                    Demand(new(declaring.Assembly, member.GetKind() == MemberReferenceKind.Method ? ApiTargetKind.Method : ApiTargetKind.Field,
                        declaring.Name, name, methodShape)
                    {
                        IsEnvironmentReadV1 = declaring.Name == "System.Environment" &&
                            IsEnvironmentReadV1(member, name),
                        IsProvenStaticSpanInitializer = provenStaticSpanInitializers.Contains(handle),
                        IsProvenDefaultBinderLookup = provenBinderReferences.Contains(handle),
                        IsProvenInlineArrayAccess = provenInline,
                        IsProvenOwnModuleIdentityRead = provenModuleIdentity,
                        IsProvenOwnEmbeddedResourceRead = provenEmbeddedResourceMembers.Contains(handle),
                        IsProvenOwnParameterRead = provenParameterReads.Contains(handle),
                        IsProvenGeneratedRegexTimeoutRead = provenGeneratedRegexTimeout,
                        IsProvenOwnAssemblyMetadataRead = provenOwnAssemblyMetadata,
                        IsProvenOwnAssemblyTypeEnumeration = provenOwnAssemblyTypeEnumerationMembers.Contains(handle),
                        HasValidatedMetadataSignature = methodShape is not null
                    });
                }
            }
            for (var row = 1; row <= metadata.GetTableRowCount(TableIndex.MethodSpec); row++)
            {
                var method = metadata.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row));
                if (staticByteSpanConstructors.ContainsKey(MetadataTokens.GetToken(method.Method)) ||
                    stackSpanWidths.ContainsKey(MetadataTokens.GetToken(method.Method)))
                    throw Invalid("A static byte-span constructor cannot be a generic method instance.");
                CheckEncodedSignature(method);
                _ = method.DecodeSignature(this, null);
            }
            for (var row = 1; row <= metadata.GetTableRowCount(TableIndex.StandAloneSig); row++)
            {
                var signature = metadata.GetStandaloneSignature(MetadataTokens.StandaloneSignatureHandle(row));
                if (signature.GetKind() == StandaloneSignatureKind.LocalVariables)
                    CheckLocalSignature(signature);
                else
                    CheckSignature(DecodeMethod(signature.Signature));
            }
            for (var row = 1; row <= metadata.GetTableRowCount(TableIndex.GenericParamConstraint); row++)
            {
                var handle = MetadataTokens.GenericParameterConstraintHandle(row);
                if (!unmanagedConstraintUses.Contains(handle)) _ = Type(metadata.GetGenericParameterConstraint(handle).Type);
            }
            foreach (var handle in metadata.PropertyDefinitions)
            {
                var property = metadata.GetPropertyDefinition(handle);
                CheckEncodedSignature(property.Signature, SignatureKind.Property);
                CheckSignature(property.DecodeSignature(this, null), property: true);
            }
            foreach (var handle in metadata.EventDefinitions) _ = Type(metadata.GetEventDefinition(handle).Type);
            foreach (var (modifier, usedOnByRef) in readonlyByRefModifiers)
                if (!usedOnByRef) _ = ResolveTypeReference(metadata, modifier);
            if (metadata.GetTableRowCount(TableIndex.ExportedType) != 0 || metadata.GetTableRowCount(TableIndex.File) != 0)
                throw Invalid("Exported types and linked assembly modules are unsupported.");
        }

        private string ReferenceIdentity(AssemblyReferenceHandle handle)
        {
            var row = MetadataTokens.GetRowNumber(handle);
            if ((uint)row < (uint)assemblyReferenceIdentities.Length && assemblyReferenceIdentities[row] is { } cached)
                return cached;
            var reference = metadata.GetAssemblyReference(handle);
            var identity = new AssemblyName
            {
                Name = metadata.GetString(reference.Name), Version = reference.Version, CultureName = metadata.GetString(reference.Culture),
                Flags = (AssemblyNameFlags)(reference.Flags & AssemblyFlags.Retargetable),
                ContentType = (reference.Flags & AssemblyFlags.WindowsRuntime) != 0 ? AssemblyContentType.WindowsRuntime : AssemblyContentType.Default
            };
            var key = metadata.GetBlobBytes(reference.PublicKeyOrToken);
            if ((reference.Flags & AssemblyFlags.PublicKey) != 0) identity.SetPublicKey(key);
            else identity.SetPublicKeyToken(key);
            var full = identity.FullName!;
            if ((uint)row < (uint)assemblyReferenceIdentities.Length)
                assemblyReferenceIdentities[row] = full;
            return full;
        }

        private bool IsEnvironmentReadV1(MemberReference member, string name)
        {
            // Decoded shapes erase custom modifiers. Match the complete original blob.
            if (!IsFrameworkTypeReference(member.Parent, "System", "Environment")) return false;
            var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
            var scope = metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
            if (!metadata.StringComparer.Equals(scope.Name, "System.Runtime")) return false;
            return (name, metadata.GetBlobBytes(member.Signature)) switch
            {
                ("GetEnvironmentVariable", [0, 1, 0x0e, 0x0e]) => true,
                ("get_MachineName", [0, 0, 0x0e]) => true,
                _ => false
            };
        }

        private void ValidateAssembly(string full)
        {
            if (validatedAssemblies.Contains(full)) return;
            Demand(new(full, ApiTargetKind.Assembly));
            validatedAssemblies.Add(full);
        }

        private void Demand(ApiTarget target)
        {
            if (target.AssemblyIdentity == ownIdentity || privateIdentities.Contains(target.AssemblyIdentity))
                target = target with { IsSessionCode = true };
            var decision = apiPolicy.Evaluate(target, ApiOperation.Reference);
            if (!decision.Allowed)
            {
                // Preserve the host's reason (including direct-IO classification) and
                // the existing exception path. Only print bounded metadata names.
                var reason = decision.Reason ?? "API reference denied.";
                var detail = $"source={LogName(new AssemblyName(ownIdentity).Name)} reference={target.Kind}"
                    + $" target={LogName(new AssemblyName(target.AssemblyIdentity).Name)}";
                if (target.TypeName is not null) detail += " type=" + LogName(target.TypeName);
                if (target.MemberName is not null) detail += " member=" + LogName(target.MemberName);
                throw Invalid($"{LogText(reason, 512, identifier: false)} [{detail}]");
            }
        }

        private static bool HasDiagnosticSource(string message) =>
            message.Contains("[source=", StringComparison.Ordinal);

        private InvalidDataException WithTypeContext(InvalidDataException error, TypeDefinitionHandle handle)
        {
            string? detail = null;
            try
            {
                var source = LogName(new AssemblyName(ownIdentity).Name);
                var type = LogName(DefinitionTypeName(handle, 0));
                detail = $"[source={source} type={type} typeDef=0x{MetadataTokens.GetToken(handle):X8}]";
            }
            catch
            {
                // Preserve the original admission error if metadata names are malformed.
            }
            return detail is null ? error : AppendDiagnosticContext(error, detail);
        }

        private InvalidDataException WithMethodContext(InvalidDataException error, MethodDefinitionHandle handle)
        {
            string? detail = null;
            try
            {
                var method = metadata.GetMethodDefinition(handle);
                var source = LogName(new AssemblyName(ownIdentity).Name);
                var type = LogName(DefinitionTypeName(method.GetDeclaringType(), 0));
                var name = LogName(metadata.GetString(method.Name));
                detail = $"[source={source} type={type} method={name} methodDef=0x{MetadataTokens.GetToken(handle):X8}]";
            }
            catch
            {
                // Preserve the original admission error if metadata names are malformed.
            }
            return detail is null ? error : AppendDiagnosticContext(error, detail);
        }

        private static InvalidDataException AppendDiagnosticContext(InvalidDataException error, string detail)
        {
            var prefix = $"Capability profile '{Profile}': ";
            var message = error.Message.StartsWith(prefix, StringComparison.Ordinal)
                ? error.Message[prefix.Length..]
                : error.Message;
            var enriched = Invalid($"{message} {detail}", error.InnerException);
            foreach (System.Collections.DictionaryEntry entry in error.Data)
                enriched.Data[entry.Key] = entry.Value;
            return enriched;
        }

        private static string LogName(string? name)
        {
            // Avoid paths, URLs and assignments even if supplied as legal metadata strings.
            if (string.IsNullOrEmpty(name)) return "<empty>";
            if (name.AsSpan().IndexOfAny("/\\:=@?&".AsSpan()) >= 0) return "<redacted>";
            return LogText(name, 192, identifier: true);
        }

        private static string LogText(string text, int limit, bool identifier)
        {
            var result = new System.Text.StringBuilder(Math.Min(text.Length, limit));
            foreach (var ch in text)
            {
                var escape = identifier
                    ? !(char.IsLetterOrDigit(ch) || ch is '_' or '.' or '+' or '-' or '`')
                    : char.IsControl(ch) || char.IsSurrogate(ch) || ch is '\u2028' or '\u2029'
                        || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format;
                if (result.Length + (escape ? 6 : 1) > limit) return result.Append("...").ToString();
                if (escape) result.Append("\\u").Append(((int)ch).ToString("X4"));
                else result.Append(ch);
            }
            return result.ToString();
        }

        private Shape Type(EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeReference => ResolveTypeReference(metadata, (TypeReferenceHandle)handle),
            HandleKind.TypeDefinition => GetTypeFromDefinition(metadata, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeSpecification => GetTypeFromSpecification(metadata, null, (TypeSpecificationHandle)handle, 0),
            _ => throw Invalid("Unsupported type/member declaring scope.")
        };

        private bool IsArrayMemberParent(EntityHandle parent)
        {
            if (parent.Kind != HandleKind.TypeSpecification) return false;
            var signature = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
            return signature.ReadSignatureTypeCode() is SignatureTypeCode.Array or SignatureTypeCode.SZArray;
        }

        private string Identifier(StringHandle handle)
        {
            var name = metadata.GetString(handle);
            if (name.Length > 512) throw Invalid("Metadata type/member names and namespaces cannot exceed 512 characters.");
            return name;
        }

        public Shape GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            // SignatureDecoder supplies kind zero for custom modifiers. Explicit
            // class/value types and non-signature references use ordinary policy.
            if (rawTypeKind == 0 && readonlyByRefModifiers.ContainsKey(handle))
            {
                var identity = ReferenceIdentity((AssemblyReferenceHandle)reader.GetTypeReference(handle).ResolutionScope);
                return new("System.Runtime.InteropServices.InAttribute", identity, false, InModifier: handle);
            }
            return ResolveTypeReference(reader, handle);
        }

        private Shape ResolveTypeReference(MetadataReader reader, TypeReferenceHandle handle, bool inline = false,
            bool moduleIdentity = false, bool generatedRegexTimeout = false, bool ownAssemblyMetadata = false)
        {
            var canCache = reader == metadata && !inline && !moduleIdentity && !decodingModuleIdentity
                && !generatedRegexTimeout && !ownAssemblyMetadata
                && !provenBinderSignatureTypes.Contains(handle);
            var row = canCache ? MetadataTokens.GetRowNumber(handle) : 0;
            if (canCache && (uint)row < (uint)resolvedTypeReferences.Length && resolvedTypeReferences[row] is { } cached)
            {
                if (depth + cached.NestingDepth > 64) throw Invalid("Type nesting exceeds the profile limit.");
                return cached.Shape;
            }
            if (++depth > 64) throw Invalid("Type nesting exceeds the profile limit.");
            try
            {
                var type = reader.GetTypeReference(handle);
                var name = Identifier(type.Name);
                string identity;
                int nestingDepth = 1;
                if (type.ResolutionScope.Kind == HandleKind.TypeReference)
                {
                    var outerHandle = (TypeReferenceHandle)type.ResolutionScope;
                    var outer = ResolveTypeReference(reader, outerHandle);
                    var outerRow = reader == metadata ? MetadataTokens.GetRowNumber(outerHandle) : 0;
                    if (reader == metadata && (uint)outerRow < (uint)resolvedTypeReferences.Length
                        && resolvedTypeReferences[outerRow] is { } outerCached)
                        nestingDepth = outerCached.NestingDepth + 1;
                    else
                        nestingDepth = 2;
                    if (outer.Name.Length + name.Length + 1 > 1_024)
                        throw Invalid("Qualified type names cannot exceed 1024 characters.");
                    name = outer.Name + "+" + name;
                    identity = outer.Assembly;
                }
                else if (type.ResolutionScope.Kind == HandleKind.AssemblyReference)
                {
                    identity = ReferenceIdentity((AssemblyReferenceHandle)type.ResolutionScope);
                    var ns = Identifier(type.Namespace);
                    if (ns.Length + name.Length + 1 > 1_024)
                        throw Invalid("Qualified type names cannot exceed 1024 characters.");
                    name = ns.Length == 0 ? name : ns + "." + name;
                }
                else throw Invalid("Type references must have explicit assembly or nested-type scope.");
                ValidateAssembly(identity);
                Demand(new(identity, ApiTargetKind.Type, name)
                {
                    IsProvenDefaultBinderLookup = provenBinderSignatureTypes.Contains(handle),
                    IsProvenInlineArrayAccess = inline,
                    IsProvenOwnModuleIdentityRead = (moduleIdentity || decodingModuleIdentity) && provenModuleIdentityTypes.Contains(handle),
                    IsProvenGeneratedRegexTimeoutRead = generatedRegexTimeout && provenGeneratedRegexTimeoutTypes.Contains(handle),
                    IsProvenOwnAssemblyMetadataRead = ownAssemblyMetadata && provenOwnAssemblyMetadataTypes.Contains(handle)
                });
                var shape = new Shape(name, identity, privateIdentities.Contains(identity));
                if (canCache && (uint)row < (uint)resolvedTypeReferences.Length)
                    resolvedTypeReferences[row] = (shape, nestingDepth);
                return shape;
            }
            finally { depth--; }
        }

        public Shape GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            if (reader == metadata)
            {
                var row = MetadataTokens.GetRowNumber(handle);
                if ((uint)row < (uint)resolvedTypeDefinitions.Length && resolvedTypeDefinitions[row] is { } cached)
                    return cached;
                var name = DefinitionTypeName(handle, 0);
                Demand(new(ownIdentity, ApiTargetKind.Type, name));
                var shape = new Shape(name, ownIdentity, true);
                if ((uint)row < (uint)resolvedTypeDefinitions.Length)
                    resolvedTypeDefinitions[row] = shape;
                return shape;
            }
            var otherName = DefinitionTypeName(handle, 0);
            Demand(new(ownIdentity, ApiTargetKind.Type, otherName));
            return new(otherName, ownIdentity, true);
        }

        private string DefinitionTypeName(TypeDefinitionHandle handle, int nesting)
        {
            if (nesting > 64) throw Invalid("Type nesting exceeds the profile limit.");
            var row = MetadataTokens.GetRowNumber(handle);
            if ((uint)row < (uint)definitionTypeNames.Length && definitionTypeNames[row] is { } cached)
            {
                if (nesting + definitionTypeDepths[row] > 64) throw Invalid("Type nesting exceeds the profile limit.");
                return cached;
            }
            var type = metadata.GetTypeDefinition(handle);
            var name = Identifier(type.Name);
            var parent = type.GetDeclaringType();
            int depthFromHere = 0;
            if (!parent.IsNil)
            {
                name = DefinitionTypeName(parent, nesting + 1) + "+" + name;
                var parentRow = MetadataTokens.GetRowNumber(parent);
                depthFromHere = (uint)parentRow < (uint)definitionTypeDepths.Length ? definitionTypeDepths[parentRow] + 1 : 1;
            }
            else
            {
                var ns = Identifier(type.Namespace);
                if (ns.Length > 0) name = ns + "." + name;
            }
            if (name.Length > 1024) throw Invalid("Qualified type names cannot exceed 1024 characters.");
            if ((uint)row < (uint)definitionTypeNames.Length)
            {
                definitionTypeNames[row] = name;
                definitionTypeDepths[row] = depthFromHere;
            }
            return name;
        }

        public Shape GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        {
            if (++depth > 64) throw Invalid("Type nesting exceeds the profile limit.");
            var outermost = activeSpecificationBytes == 0;
            try
            {
                var type = reader.GetTypeSpecification(handle);
                CheckEncodedSignature(type.Signature, kind: null);
                activeSpecificationBytes += reader.GetBlobReader(type.Signature).Length;
                if (activeSpecificationBytes > BoundedSignature.MaxNestedTypeSpecificationBytes)
                    throw Invalid("Nested type specifications exceed the profile limit.");
                return type.DecodeSignature(this, genericContext);
            }
            finally
            {
                if (outermost) activeSpecificationBytes = 0;
                depth--;
            }
        }

        private MethodSignature<Shape> DecodeMethod(BlobHandle handle)
        {
            CheckEncodedSignature(handle, SignatureKind.Method);
            var blob = metadata.GetBlobReader(handle);
            return new SignatureDecoder<Shape, object?>(this, metadata, null).DecodeMethodSignature(ref blob);
        }

        private ImmutableArray<Shape> CheckLocalSignature(StandaloneSignature signature)
        {
            // Generated initialization can contain many typed temporaries. Bound
            // its local signature independently of member and TypeSpec signatures.
            CheckEncodedSignature(signature.Signature, SignatureKind.LocalVariables);
            return signature.DecodeLocalSignature(this, null);
        }

        private static readonly Shape IntPtrDelegateShape = new("IntPtr", "primitive", false, "System.IntPtr");
        private static readonly Shape?[] PrimitiveShapes = BuildPrimitiveShapes();

        private static Shape?[] BuildPrimitiveShapes()
        {
            var table = new Shape?[32];
            foreach (var code in Enum.GetValues<PrimitiveTypeCode>())
            {
                if (code is PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr or PrimitiveTypeCode.TypedReference) continue;
                var idx = (int)code;
                if ((uint)idx < (uint)table.Length)
                    table[idx] = new(code.ToString(), "primitive", false, "System." + code);
            }
            return table;
        }

        public Shape GetPrimitiveType(PrimitiveTypeCode code)
        {
            if (code == PrimitiveTypeCode.IntPtr && decodingDelegateConstructor)
                return IntPtrDelegateShape;
            if (code is PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr or PrimitiveTypeCode.TypedReference)
                throw Invalid($"Unsafe/native signature type '{code}' is unsupported.");
            var idx = (int)code;
            if ((uint)idx < (uint)PrimitiveShapes.Length && PrimitiveShapes[idx] is { } cached)
                return cached;
            return new(code.ToString(), "primitive", false, "System." + code);
        }
        public Shape GetArrayType(Shape elementType, ArrayShape shape) => shape.Rank is >= 1 and <= 32
            ? elementType with { EncodedName = elementType.SignatureName + "[" + new string(',', shape.Rank - 1) + "]", IsByRef = false }
            : throw Invalid("Array rank exceeds the managed array limit.");
        public Shape GetSZArrayType(Shape elementType) =>
            elementType with { EncodedName = elementType.SignatureName + "[]", IsByRef = false };
        public Shape GetByReferenceType(Shape elementType) =>
            elementType with { EncodedName = elementType.SignatureName + "&", IsByRef = true };
        public Shape GetPointerType(Shape elementType) => decodingStaticByteSpanConstructor && elementType.SignatureName == "System.Void"
            ? elementType with { EncodedName = "System.Void*" }
            : throw Invalid("Pointer signatures are unsupported.");
        public Shape GetFunctionPointerType(MethodSignature<Shape> signature) => throw Invalid("Function-pointer signatures are unsupported.");
        public Shape GetGenericInstantiation(Shape genericType, ImmutableArray<Shape> typeArguments) =>
            genericType with { EncodedName = genericType.SignatureName + "<" + string.Join(",", typeArguments.Select(type => type.SignatureName)) + ">" };
        public Shape GetGenericMethodParameter(object? genericContext, int index) => new("!!" + index, ownIdentity, true);
        public Shape GetGenericTypeParameter(object? genericContext, int index) => new("!" + index, ownIdentity, true);
        public Shape GetModifiedType(Shape modifier, Shape unmodifiedType, bool isRequired)
        {
            if (!modifier.InModifier.IsNil)
            {
                if (isRequired && unmodifiedType.IsByRef)
                    readonlyByRefModifiers[modifier.InModifier] = true;
                else
                    _ = ResolveTypeReference(metadata, modifier.InModifier);
            }
            return unmodifiedType;
        }
        public Shape GetPinnedType(Shape elementType) => throw Invalid("Pinned locals are unsupported.");

        private static void CheckSignature(MethodSignature<Shape> signature, bool property = false)
        {
            if (signature.Header.CallingConvention != SignatureCallingConvention.Default || signature.Header.HasExplicitThis ||
                signature.RequiredParameterCount != signature.ParameterTypes.Length)
                throw Invalid("Vararg, explicit-this and unmanaged calling conventions are unsupported.");
            if (signature.Header.Kind != (property ? SignatureKind.Property : SignatureKind.Method))
                throw Invalid("Unexpected method/property signature kind.");
        }


        private static readonly HashSet<string> TrustedDelegateNames = new(StringComparer.Ordinal)
        {
            "System.Action", "System.Predicate`1", "System.Comparison`1", "System.Converter`2",
            "System.EventHandler", "System.EventHandler`1",
            "System.Action`1", "System.Action`2", "System.Action`3", "System.Action`4", "System.Action`5",
            "System.Action`6", "System.Action`7", "System.Action`8", "System.Action`9", "System.Action`10",
            "System.Action`11", "System.Action`12", "System.Action`13", "System.Action`14", "System.Action`15",
            "System.Action`16",
            "System.Func`1", "System.Func`2", "System.Func`3", "System.Func`4", "System.Func`5",
            "System.Func`6", "System.Func`7", "System.Func`8", "System.Func`9", "System.Func`10",
            "System.Func`11", "System.Func`12", "System.Func`13", "System.Func`14", "System.Func`15",
            "System.Func`16", "System.Func`17",
            // 官方 GameSparkCore DelayOnce/DelayRepeat/DelayLoop、GameSystemUI ShopWindow 与
            // GameCore.Timers.Timer.Elapsed 的作者回调都直接构造该 BCL 委托；只承认这一个精确类型，
            // 不放开 System.Timers 的定时器创建或线程能力。
            "System.Timers.ElapsedEventHandler"
        };

        /// <summary>Trusted BCL identity by exact simple name plus the .NET public key token.</summary>
        private static bool IsTrustedBclAssembly(string identity)
        {
            try
            {
                var name = new AssemblyName(identity);
                var token = name.GetPublicKeyToken();
                if (token is null || token.Length != 8) return false;
                var hex = Convert.ToHexString(token).ToLowerInvariant();
                return name.Name switch
                {
                    "System.Private.CoreLib" => hex == "7cec85d7bea7798e",
                    "System.Runtime" => hex == "b03f5f7f11d50a3a",
                    // ElapsedEventHandler 在 .NET 9+ 的 System.ComponentModel.TypeConverter 中。
                    "System.ComponentModel.TypeConverter" => hex == "b03f5f7f11d50a3a",
                    _ => false
                };
            }
            catch (Exception) { return false; }
        }

        private HashSet<int> CollectManagedDelegateConstructors()
        {
            var tokens = new HashSet<int>();
            CollectOwnedDelegateDefinitions(tokens);
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (member.GetKind() != MemberReferenceKind.Method) continue;
                bool constructor = Identifier(member.Name) == ".ctor";
                if (!constructor)
                {
                    if (trustedDelegateProviders is not null) CollectMethodGenericStandardMember(handle, member);
                    continue;
                }
                if (IsTrustedStandardDelegate(member.Parent))
                {
                    if (trustedDelegateProviders is not null)
                        CollectStandardDelegateConstructor(handle, member);
                }
                else if (!CollectTrustedDelegateConstructor(handle, member)) continue;
                decodingDelegateConstructor = true;
                MethodSignature<Shape> signature;
                try { signature = DecodeMethod(member.Signature); }
                catch (InvalidDataException error)
                {
                    throw Invalid($"Invalid managed delegate constructor signature: {error.Message}");
                }
                finally { decodingDelegateConstructor = false; }
                CheckSignature(signature);
                // A known BCL delegate constructor has exactly this ordinary instance signature.
                // Reject malformed lookalikes even if their signature omits the native-int slot.
                if (signature.Header.RawValue != 0x20 || signature.GenericParameterCount != 0 ||
                    signature.ReturnType.SignatureName != "System.Void" || signature.ParameterTypes.Length != 2 ||
                    signature.ParameterTypes[0].SignatureName != "System.Object" ||
                    signature.ParameterTypes[1].SignatureName != "System.IntPtr")
                    throw Invalid("Standard managed delegate constructors require instance void(object, native int).");
                tokens.Add(MetadataTokens.GetToken(handle));
            }
            return tokens;
        }

        /// <summary>Recognizes the fixed set of standard BCL delegate types. Provider and local
        /// definitions are independently proven from their owned metadata.</summary>
        private bool IsTrustedStandardDelegate(EntityHandle parent)
        {
            if (parent.Kind is not (HandleKind.TypeReference or HandleKind.TypeSpecification)) return false;
            if (IsArrayMemberParent(parent)) return false;
            // Type() decodes a specification strictly (the scoped IntPtr flag is off here), so generic
            // arguments never receive the delegate-constructor exception.
            var shape = Type(parent);
            if (shape.Private) return false;
            // A generic instantiation renders as "Ns.Name<args>"; compare the generic definition name.
            var name = shape.Name;
            var generic = name.IndexOf('<');
            if (generic >= 0) name = name[..generic];
            return IsTrustedBclAssembly(shape.Assembly) && TrustedDelegateNames.Contains(name);
        }

        private HashSet<int> RelaxStackSpanProof(byte[] bytes, MethodDefinitionHandle caller, string reason)
        {
            var proof = new HashSet<int>();
            var decoded = DecodeLookupInstructions(bytes);
            foreach (var ins in decoded)
            {
                if (ins.Name is "cpblk" or "initblk")
                    throw Invalid($"IL opcode '{ins.Name}' is unsupported at IL offset {ins.Offset}.");
                if (ins.Name == "localloc")
                    proof.Add(ins.Offset);
                else if (ins.Name == "newobj" &&
                    (stackSpanWidths.ContainsKey(ins.Value) || relaxedStackSpanConstructors.Contains(ins.Value)))
                    proof.Add(ins.Offset);
            }
            var m = metadata.GetMethodDefinition(caller);
            onRelaxedProof?.Invoke($"[relaxed-proof] stackalloc {DefinitionTypeName(m.GetDeclaringType(), 0)}::{Identifier(m.Name)}: {reason}");
            return proof;
        }

        private bool TryInstructionSize(ushort value, byte[] bytes, int operandOffset, out int size)
        {
            size = 0;
            if (!GameplayCapabilityOpcodes.TryGet(value, out var opcode)) return false;
            size = opcode.Operand switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => SwitchSize(bytes, operandOffset),
                OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod or
                    OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                _ => -1
            };
            return size >= 0;
        }

        private void CheckInstructions(byte[] bytes, HashSet<int> delegateConstructors, ImmutableArray<ExceptionRegion> regions,
            ImmutableArray<Shape> locals, MethodDefinitionHandle caller)
        {
            // Pass 1: collect branch/switch targets so a newobj can never be reached by a jump.
            var branchTargets = reusableBranchTargets;
            branchTargets.Clear();
            if (reusableInstructionStartMarks.Length < bytes.Length)
                reusableInstructionStartMarks = new int[Math.Max(bytes.Length, Math.Max(256, reusableInstructionStartMarks.Length * 2))];
            if (++instructionStartMarkEpoch == int.MaxValue)
            {
                Array.Clear(reusableInstructionStartMarks);
                instructionStartMarkEpoch = 1;
            }
            var markEpoch = instructionStartMarkEpoch;
            var startMarks = reusableInstructionStartMarks;
            var hasStackAllocation = false;
            {
                var scan = 0;
                while (scan < bytes.Length)
                {
                    var at = scan;
                    startMarks[at] = markEpoch;
                    ushort value = bytes[scan++];
                    if (value == 0xfe)
                    {
                        if (scan >= bytes.Length) throw Invalid($"Truncated IL opcode at IL offset {at}.");
                        value = (ushort)(0xfe00 | bytes[scan++]);
                    }
                    hasStackAllocation |= value == 0xfe0f;
                    if (!GameplayCapabilityOpcodes.TryGet(value, out var pass1Opcode))
                        throw Invalid($"Unknown IL opcode 0x{value:X4} at IL offset {at}.");
                    var step = pass1Opcode.Operand switch
                    {
                        OperandType.InlineNone => 0,
                        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                        OperandType.InlineVar => 2,
                        OperandType.InlineI8 or OperandType.InlineR => 8,
                        OperandType.InlineSwitch => SwitchSize(bytes, scan),
                        OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod or
                            OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                        _ => -1
                    };
                    if (step < 0)
                        throw Invalid($"Unsupported IL operand encoding at IL offset {at}.");
                    if (step > bytes.Length - scan)
                        throw Invalid($"Truncated IL operand at IL offset {scan}.");
                    if (value == 0x45) // switch: int32 count followed by count int32 targets
                    {
                        var count = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(scan, 4));

                        for (var i = 0; i < count; i++)
                            branchTargets.Add(scan + step + System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(scan + 4 + i * 4, 4)));
                    }
                    else if (value is >= 0x2B and <= 0x37 || value is >= 0x38 and <= 0x44 || value is 0xDD or 0xDE)
                    {
                        var delta = step == 1 ? (sbyte)bytes[scan] : System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(scan, 4));
                        branchTargets.Add(scan + step + delta);
                    }
                    scan += step;
                }
                if (branchTargets.Count != 0)
                {
                    foreach (var target in branchTargets)
                    {
                        if (target < 0 || target >= bytes.Length || startMarks[target] != markEpoch)
                            throw Invalid($"Branch/switch target {target} is not a valid instruction start.");
                    }
                }
            }
            var offset = 0;
            HashSet<int>? stackProof = null;
            if (hasStackAllocation)
            {
                if (stackSpanWidths.Count > 0)
                {
                    try { stackProof = ProveStackSpans(bytes, branchTargets, regions, locals, caller); }
                    catch (InvalidDataException error) when (relaxStructuralProofs)
                    {
                        stackProof = RelaxStackSpanProof(bytes, caller, error.Message);
                    }
                }
                else if (relaxStructuralProofs)
                {
                    stackProof = RelaxStackSpanProof(bytes, caller, "Unverified stackalloc element type.");
                }
            }
            List<LookupInstruction>? delegateInstructions = null;
            ushort previousValue = 0;
            var previousEnd = -1;
            var previousStart = -1;
            var beforePreviousStart = -1;
            var thirdPreviousStart = -1;
            while (offset < bytes.Length)
            {
                var start = offset;
                ushort value = bytes[offset++];
                if (value == 0xfe)
                {
                    if (offset == bytes.Length) throw Invalid($"Truncated IL opcode at IL offset {start}.");
                    value = (ushort)(0xfe00 | bytes[offset++]);
                }
                if (!GameplayCapabilityOpcodes.TryGet(value, out var opcode)) throw Invalid($"Unknown IL opcode at IL offset {start}.");
                // Values checked against the checked-in catalog; no reflection at runtime.
                if (value == 0x0029 /* calli */ || value == 0x0027 /* jmp */ ||
                    value == 0x00D0 /* ldtoken */ && !allowReflectionTypeTokens || value == 0x00C6 /* mkrefany */ ||
                    value == 0xFE1D /* refanytype */ || value == 0x00C2 /* refanyval */ ||
                    (value is 0xFE0F or 0xFE17 or 0xFE18) && stackProof?.Contains(start) != true)
                    throw Invalid($"IL opcode '{opcode.Name}' is unsupported at IL offset {start}.");
                var size = opcode.Operand switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => SwitchSize(bytes, offset),
                    OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod or
                        OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                    _ => throw Invalid("Unsupported IL operand encoding.")
                };
                if (size > bytes.Length - offset) throw Invalid($"Truncated IL operand at IL offset {offset}.");
                if (opcode.Operand == OperandType.InlineType && (readonlyByRefModifiers.Count != 0 || unmanagedConstraintMarkers.Count != 0))
                {
                    var type = MetadataTokens.EntityHandle(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4)));
                    if (type.Kind == HandleKind.TypeReference && (readonlyByRefModifiers.ContainsKey((TypeReferenceHandle)type) ||
                        unmanagedConstraintMarkers.Contains((TypeReferenceHandle)type)))
                        _ = Type(type);
                }
                int? delegateCallerArity = null;
                if (size == 4 && opcode.Operand is OperandType.InlineMethod or OperandType.InlineTok)
                {
                    var memberToken = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));
                    delegateCallerArity = ValidateMethodGenericStandardMember(memberToken, caller);
                    if (allowReflectionTypeTokens)
                        CheckStaticSpanInitializerUse(bytes, value, start, previousStart, memberToken, branchTargets, regions);
                    if (stackProof?.Contains(start) == true)
                        provenStaticByteSpanConstructors.Add(memberToken);
                    else if (staticByteSpanConstructors.ContainsKey(memberToken))
                        CheckStaticByteSpanConstruction(bytes, value, start, offset + size, thirdPreviousStart,
                            beforePreviousStart, previousStart, memberToken, branchTargets, regions, locals);
                    else if (stackSpanWidths.ContainsKey(memberToken) || relaxedStackSpanConstructors.Contains(memberToken))
                        throw Invalid("Span pointer constructor without a proven stack allocation.");
                }
                if (value == 0x00D0 /* ldtoken */)
                {
                    int token = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));
                    var handle = MetadataTokens.EntityHandle(token);
                    if (handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                        _ = Type(handle);
                    else if (handle.Kind != HandleKind.FieldDefinition ||
                        (!IsStaticArrayInitializer(bytes, beforePreviousStart, previousStart, start,
                            (FieldDefinitionHandle)handle, branchTargets, regions) &&
                         !IsStaticSpanInitializer(bytes, start, (FieldDefinitionHandle)handle, branchTargets, regions)))
                        throw Invalid($"Unsupported metadata token 0x{token:X8} at IL_{start:X4}: expected a type or a compiler data initializer field.");
                }
                // Any instruction carrying a method/token operand is checked against the admitted set.
                if (delegateConstructors.Count != 0 && size == 4 &&
                    GameplayCapabilityOpcodes.ByValue.TryGetValue(value, out var guarded) &&
                    guarded.Operand is OperandType.InlineMethod or OperandType.InlineTok)
                {
                    var token = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));
                    DemandOwnedDelegateMember(token);
                    if (delegateConstructors.Contains(token))
                    {
                        if (value != 0x0073)
                            throw Invalid($"Admitted delegate constructor token used by opcode 0x{value:X4} at IL offset {start}; only newobj is allowed.");
                        if (!(previousValue == 0xFE06 || previousValue == 0xFE07) || previousEnd != start)
                            throw Invalid($"Delegate construction at IL offset {start} is not directly preceded by ldftn/ldvirtftn.");
                        if (branchTargets.Contains(start))
                            throw Invalid($"Delegate construction at IL offset {start} is a branch/switch target.");
                        if (trustedConstructors.TryGetValue(token, out var trustedConstructor))
                            ValidateTrustedHandler(MetadataTokens.EntityHandle(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(
                                bytes.AsSpan(start - 4, 4))), trustedConstructor, caller, token, start, delegateCallerArity,
                                bytes, previousValue == 0xFE06 ? previousStart : -1,
                                branchTargets, regions, ref delegateInstructions);
                        foreach (var region in regions)
                        {
                            if (region.TryOffset < 0 || region.TryLength < 0 || region.HandlerOffset < 0 || region.HandlerLength < 0 ||
                                (long)region.TryOffset + region.TryLength > bytes.Length ||
                                (long)region.HandlerOffset + region.HandlerLength > bytes.Length)
                                throw Invalid("Exception region ranges are outside the method body.");
                            if (start == region.TryOffset || start == region.TryOffset + region.TryLength ||
                                start == region.HandlerOffset || start == region.HandlerOffset + region.HandlerLength ||
                                (region.Kind == ExceptionRegionKind.Filter && start == region.FilterOffset))
                                throw Invalid($"Delegate construction at IL offset {start} is an exception-region boundary.");
                        }
                    }
                }
                thirdPreviousStart = beforePreviousStart;
                beforePreviousStart = previousStart;
                previousStart = start;
                previousEnd = offset + size;
                previousValue = value;
                offset += size;
            }
        }

        private static int SwitchSize(byte[] bytes, int offset)
        {
            if (bytes.Length - offset < 4) throw Invalid($"Truncated IL switch at IL offset {offset}.");
            var count = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));
            if (count < 0 || count > (bytes.Length - offset - 4) / 4) throw Invalid($"Invalid IL switch target count at IL offset {offset}.");
            return checked(4 + count * 4);
        }
    }
}
