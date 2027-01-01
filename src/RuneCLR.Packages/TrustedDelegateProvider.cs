using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace RuneCLR.Packages;

/// <summary>Host-owned definition evidence for selected delegates in one trusted framework image.
/// Creation reads metadata only. The host must bind the recorded hash/identity to its actual provider;
/// this object neither authenticates the bytes nor loads them. It stores no reflection objects.</summary>
public sealed partial class TrustedDelegateProvider
{
    public string AssemblyIdentity { get; }
    public string ImageSha256 { get; }
    public ImmutableArray<string> DelegateTypeNames { get; }
    internal ImmutableDictionary<string, Definition> Definitions { get; }
    internal ImmutableDictionary<string, ReferenceType> ReferenceTypes { get; }
    internal ImmutableDictionary<string, StackValueDefinition> StackValues { get; }
    internal ImmutableDictionary<(string Owner, string Name), Node> ValueGetters { get; }

    private TrustedDelegateProvider(string identity, string hash, ImmutableDictionary<string, Definition> definitions,
        ImmutableDictionary<string, ReferenceType> referenceTypes,
        ImmutableDictionary<string, StackValueDefinition>? stackValues = null,
        ImmutableDictionary<(string Owner, string Name), Node>? valueGetters = null)
    {
        AssemblyIdentity = identity;
        ImageSha256 = hash;
        Definitions = definitions;
        ReferenceTypes = referenceTypes;
        StackValues = stackValues ?? ImmutableDictionary<string, StackValueDefinition>.Empty;
        ValueGetters = valueGetters ?? ImmutableDictionary<(string, string), Node>.Empty;
        DelegateTypeNames = definitions.Keys.Order(StringComparer.Ordinal).ToImmutableArray();
    }

    /// <summary>Selects actual delegate TypeDefs from trusted provider bytes, not from author claims.
    /// Provider native methods are not subjected to author intake. Selected delegates must themselves
    /// have ordinary managed runtime constructor/Invoke definitions and supported signatures.</summary>
    public static TrustedDelegateProvider Create(ReadOnlyMemory<byte> providerImage, params string[] delegateTypeNames)
    {
        ArgumentNullException.ThrowIfNull(delegateTypeNames);
        if (delegateTypeNames.Length is < 1 or > 256)
            throw new ArgumentException("Select between 1 and 256 delegate definitions.", nameof(delegateTypeNames));
        return ReadProvider(providerImage, delegateTypeNames);
    }

    /// <summary>Supplies type relationships for delegate conversions from a host-verified image.
    /// No delegate constructors or methods are selected, even if the image defines delegates.
    /// The host must verify and bind the image just as it does for Create.</summary>
    public static TrustedDelegateProvider CreateReferenceOnly(ReadOnlyMemory<byte> providerImage)
        => ReadProvider(providerImage, []);

    private static TrustedDelegateProvider ReadProvider(ReadOnlyMemory<byte> providerImage, string[] delegateTypeNames)
    {
        if (providerImage.IsEmpty || providerImage.Length > ManagedAssemblyInspector.MaximumImageBytes)
            throw new InvalidDataException("A trusted delegate provider must be a bounded managed image.");
        var names = delegateTypeNames.ToArray();
        if (names.Any(n => string.IsNullOrWhiteSpace(n) || n.Length > 1024) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new ArgumentException("Delegate definition names must be nonempty, bounded and unique.", nameof(delegateTypeNames));
        var snapshot = ManagedAssemblyInspector.CopyOrReuseBackingArray(providerImage);
        try
        {
            using var pe = ManagedAssemblyInspector.OpenOwnedPEReader(snapshot);
            if (!pe.HasMetadata) throw Error("Provider has no managed metadata.");
            var reader = pe.GetMetadataReader(MetadataReaderOptions.None);
            if (!reader.IsAssembly) throw Error("Provider must be an assembly.");
            var identity = Identity(reader);
            var decoder = new Decoder(reader, identity);
            var definitions = ImmutableDictionary.CreateBuilder<string, Definition>(StringComparer.Ordinal);
            var selected = names.ToHashSet(StringComparer.Ordinal);
            foreach (var handle in reader.TypeDefinitions)
            {
                var node = decoder.Type(handle);
                if (!selected.Contains(node.Name)) continue;
                definitions.Add(node.Name, ReadDefinition(reader, handle, decoder, node.Name));
            }
            if (definitions.Count != selected.Count) throw Error("A selected delegate definition was not found in the provider.");
            return new(identity, Convert.ToHexString(SHA256.HashData(snapshot)).ToLowerInvariant(), definitions.ToImmutable(),
                ReadReferenceTypes(reader, decoder), ReadStackValues(reader, decoder), ReadValueGetters(reader, decoder));
        }
        catch (Exception e) when (e is BadImageFormatException or ArgumentException or InvalidOperationException or
            IndexOutOfRangeException or OverflowException)
        { throw Error("Malformed trusted delegate metadata: " + e.GetType().Name); }
    }


    private static ImmutableDictionary<(string Owner, string Name), Node> ReadValueGetters(
        MetadataReader reader, Decoder decoder)
    {
        var result = ImmutableDictionary.CreateBuilder<(string, string), Node>();
        var ambiguous = new HashSet<(string, string)>();
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public ||
                type.GetGenericParameters().Count != 0) continue;
            foreach (var property in type.GetProperties())
            {
                var getter = reader.GetPropertyDefinition(property).GetAccessors().Getter;
                if (getter.IsNil) continue;
                var method = reader.GetMethodDefinition(getter);
                if ((method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static |
                        MethodAttributes.Virtual | MethodAttributes.Abstract | MethodAttributes.PinvokeImpl))
                    != MethodAttributes.Public || method.ImplAttributes != MethodImplAttributes.IL ||
                    method.RelativeVirtualAddress == 0) continue;
                var signature = reader.GetBlobReader(method.Signature);
                if (signature.Length is < 3 or > 7 || signature.ReadByte() != 0x20 ||
                    signature.ReadByte() != 0 || signature.ReadByte() is not
                        ((byte)SignatureTypeKind.ValueType or (byte)SignatureTypeCode.Single or (byte)SignatureTypeCode.Double))
                    continue;
                var shape = decoder.Method(method.Signature);
                if (shape is not { Header: 0x20, Arity: 0, Parameters: [], Return: var value } ||
                    value.Kind is not (NodeKind.Named or NodeKind.Primitive)) continue;
                var key = (decoder.Type(handle).Name, reader.GetString(method.Name));
                if (result.ContainsKey(key))
                {
                    result.Remove(key);
                    ambiguous.Add(key);
                }
                else if (!ambiguous.Contains(key))
                    result.Add(key, value);
            }
        }
        return result.ToImmutable();
    }

    internal static TrustedDelegateProvider FromAuthorImage(ReadOnlyMemory<byte> image)
    {
        if (image.IsEmpty || image.Length > ManagedAssemblyInspector.MaximumImageBytes)
            throw Error("Private delegate evidence exceeds the managed image limit.");
        var bytes = ManagedAssemblyInspector.CopyOrReuseBackingArray(image);
        // Definition evidence is metadata, not admission. The host checks every private image's
        // actual role, restrictions and content before publishing the author closure.
        try
        {
            using var pe = ManagedAssemblyInspector.OpenOwnedPEReader(bytes);
            if (!pe.HasMetadata)
                throw Error("Private delegate evidence requires a bounded managed assembly.");
            var reader = pe.GetMetadataReader(MetadataReaderOptions.None);
            if (!reader.IsAssembly)
                throw Error("Private delegate evidence requires a bounded managed assembly.");
            var identity = Identity(reader);
            var decoder = new Decoder(reader, identity);
            var definitions = ImmutableDictionary.CreateBuilder<string, Definition>(StringComparer.Ordinal);
            foreach (var handle in reader.TypeDefinitions)
            {
                if (!HasStandardDelegateBase(reader, reader.GetTypeDefinition(handle))) continue;
                var name = decoder.Type(handle).Name;
                definitions.Add(name, ReadDefinition(reader, handle, decoder, name));
            }
            return new(identity, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), definitions.ToImmutable(),
                ReadReferenceTypes(reader, decoder), ReadStackValues(reader, decoder));
        }
        catch (Exception e) when (e is BadImageFormatException or ArgumentException or InvalidOperationException or
            IndexOutOfRangeException or OverflowException)
        {
            throw Error("Private delegate evidence requires a bounded managed assembly.");
        }
    }

    internal sealed record StackValueDefinition(Node BaseType, int Pack, ImmutableArray<Node> Fields);

    internal static ImmutableDictionary<string, StackValueDefinition> ReadStackValues(MetadataReader reader, Decoder decoder)
    {
        var result = ImmutableDictionary.CreateBuilder<string, StackValueDefinition>(StringComparer.Ordinal);
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            if ((type.Attributes & TypeAttributes.LayoutMask) != TypeAttributes.SequentialLayout ||
                (type.Attributes & TypeAttributes.Sealed) == 0 || type.BaseType.Kind != HandleKind.TypeReference ||
                type.GetGenericParameters().Count != 0) continue;
            var parent = decoder.Type(type.BaseType);
            if (parent.Name != "System.ValueType" || !HasFrameworkIdentity(parent.Assembly)) continue;
            var layout = type.GetLayout();
            if (layout.Size != 0 || type.GetCustomAttributes().Any(attribute =>
                AttributeName(reader, reader.GetCustomAttribute(attribute).Constructor) is
                    "InlineArrayAttribute" or "IsByRefLikeAttribute"))
                continue;
            var fields = ImmutableArray.CreateBuilder<Node>();
            try
            {
                foreach (var fieldHandle in type.GetFields())
                {
                    var field = reader.GetFieldDefinition(fieldHandle);
                    if ((field.Attributes & FieldAttributes.Static) != 0) continue;
                    BoundedSignature.Check(reader, field.Signature, SignatureKind.Field);
                    fields.Add(field.DecodeSignature(decoder, null));
                }
            }
            catch (InvalidDataException)
            {
                continue;
            }
            if (fields.Count != 0)
                result.Add(decoder.Type(handle).Name, new(parent, layout.PackingSize, fields.ToImmutable()));
        }
        return result.ToImmutable();

        static string? AttributeName(MetadataReader reader, EntityHandle constructor)
        {
            EntityHandle owner = constructor.Kind switch
            {
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
                _ => default
            };
            return owner.Kind switch
            {
                HandleKind.TypeReference => reader.GetString(reader.GetTypeReference((TypeReferenceHandle)owner).Name),
                HandleKind.TypeDefinition => reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)owner).Name),
                _ => null
            };
        }
    }

    internal static bool HasStandardDelegateBase(MetadataReader reader, TypeDefinition type)
    {
        if (type.BaseType.IsNil || type.BaseType.Kind != HandleKind.TypeReference) return false;
        var parent = reader.GetTypeReference((TypeReferenceHandle)type.BaseType);
        return parent.ResolutionScope.Kind == HandleKind.AssemblyReference &&
            reader.StringComparer.Equals(parent.Namespace, "System") &&
            reader.StringComparer.Equals(parent.Name, "MulticastDelegate") &&
            HasFrameworkIdentity(Reference(reader, (AssemblyReferenceHandle)parent.ResolutionScope));
    }

    internal static Definition ReadDefinition(MetadataReader reader, TypeDefinitionHandle handle, Decoder decoder, string name)
    {
        var type = reader.GetTypeDefinition(handle);
        if (!HasStandardDelegateBase(reader, type) ||
            (type.Attributes & (TypeAttributes.Sealed | TypeAttributes.Interface | TypeAttributes.Abstract)) != TypeAttributes.Sealed ||
            type.GetFields().Count != 0 || type.GetInterfaceImplementations().Count != 0 ||
            type.GetMethodImplementations().Count != 0)
            throw Error("Selected type is not a sealed standard-shaped managed delegate: " + name);
        var arity = type.GetGenericParameters().Count;
        var parameters = type.GetGenericParameters().Select(reader.GetGenericParameter).ToArray();
        if (!parameters.Select(p => p.Index).Order().SequenceEqual(Enumerable.Range(0, arity)))
            throw Error("Inconsistent delegate generic parameters.");
        var methods = ImmutableDictionary.CreateBuilder<string, MethodShape>(StringComparer.Ordinal);
        foreach (var methodHandle in type.GetMethods())
        {
            var method = reader.GetMethodDefinition(methodHandle);
            var memberName = reader.GetString(method.Name);
            if (memberName is not (".ctor" or "Invoke" or "BeginInvoke" or "EndInvoke") || methods.ContainsKey(memberName) ||
                (method.Attributes & (MethodAttributes.Static | MethodAttributes.PinvokeImpl | MethodAttributes.Abstract)) != 0 ||
                (method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public ||
                method.ImplAttributes != MethodImplAttributes.Runtime || method.RelativeVirtualAddress != 0)
                throw Error("Unsupported managed delegate method definition: " + name + "." + memberName);
            var shape = decoder.Method(method.Signature);
            if (shape.Header != 0x20 || shape.Arity != 0 ||
                memberName != ".ctor" && (method.Attributes & (MethodAttributes.Virtual | MethodAttributes.NewSlot)) !=
                    (MethodAttributes.Virtual | MethodAttributes.NewSlot))
                throw Error("Delegate methods require ordinary instance runtime signatures.");
            if (memberName == ".ctor")
            {
                if (!shape.CanonicalConstructor ||
                    (method.Attributes & (MethodAttributes.SpecialName | MethodAttributes.RTSpecialName)) !=
                        (MethodAttributes.SpecialName | MethodAttributes.RTSpecialName))
                    throw Error("Delegate constructor requires instance void(object, native int) and constructor flags.");
            }
            else foreach (var part in shape.Types) part.CheckSafe(arity);
            methods.Add(memberName, shape);
        }
        if (!methods.ContainsKey(".ctor") || !methods.ContainsKey("Invoke"))
            throw Error("Delegate constructor or Invoke definition is missing.");
        var invoke = methods["Invoke"];
        var hasBegin = methods.TryGetValue("BeginInvoke", out var begin);
        var hasEnd = methods.TryGetValue("EndInvoke", out var end);
        if (hasBegin != hasEnd || hasBegin && !HasStandardAsyncSignatures(invoke, begin!, end!))
            throw Error("Delegate BeginInvoke and EndInvoke do not match the Invoke signature.");
        return new(arity, methods.ToImmutable());
    }

    private static bool HasStandardAsyncSignatures(MethodShape invoke, MethodShape begin, MethodShape end)
    {
        var byReferences = invoke.Parameters.Where(node => node.Unmodified.Kind == NodeKind.ByRef).ToArray();
        return begin.Parameters.Length == invoke.Parameters.Length + 2 &&
            invoke.Parameters.Zip(begin.Parameters).All(pair => pair.First.Unmodified.Same(pair.Second.Unmodified)) &&
            IsFrameworkClass(begin.Return, "System.IAsyncResult") &&
            IsFrameworkClass(begin.Parameters[^2], "System.AsyncCallback") &&
            begin.Parameters[^1] is { Kind: NodeKind.Primitive, Name: "System.Object" } &&
            end.Parameters.Length == byReferences.Length + 1 &&
            byReferences.Zip(end.Parameters).All(pair => pair.First.Unmodified.Same(pair.Second.Unmodified)) &&
            IsFrameworkClass(end.Parameters[^1], "System.IAsyncResult") &&
            end.Return.Unmodified.Same(invoke.Return.Unmodified);
    }

    private static bool IsFrameworkClass(Node node, string name) =>
        node.Kind == NodeKind.Named && node.Name == name && node.SignatureKind == (byte)SignatureTypeKind.Class
        && HasFrameworkIdentity(node.Assembly);

    internal sealed record ReferenceType(ImmutableArray<GenericParameterAttributes> Parameters, ImmutableArray<Node> Parents, bool IsInterface, bool IsValueType);

    internal static ImmutableDictionary<string, ReferenceType> ReadReferenceTypes(MetadataReader reader, Decoder decoder)
    {
        var result = ImmutableDictionary.CreateBuilder<string, ReferenceType>(StringComparer.Ordinal);
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            var baseType = type.BaseType;
            var valueType = false;
            if (baseType.Kind == HandleKind.TypeReference)
            {
                var parent = decoder.Type(baseType);
                valueType = parent.Name is "System.ValueType" or "System.Enum" && HasFrameworkIdentity(parent.Assembly);
            }
            var parents = ImmutableArray.CreateBuilder<Node>();
            if (!baseType.IsNil) parents.Add(decoder.Type(baseType));
            foreach (var implemented in type.GetInterfaceImplementations())
            {
                var iface = reader.GetInterfaceImplementation(implemented).Interface;
                parents.Add(decoder.Type(iface));
            }
            var parameters = type.GetGenericParameters().Select(reader.GetGenericParameter).OrderBy(p => p.Index)
                .Select(p => p.Attributes).ToImmutableArray();
            result.Add(decoder.Type(handle).Name, new(parameters, parents.ToImmutable(),
                (type.Attributes & TypeAttributes.Interface) != 0, valueType));
        }
        return result.ToImmutable();
    }

    internal sealed record Definition(int Arity, ImmutableDictionary<string, MethodShape> Methods);

    internal static MethodShape RuntimeInvoke(Type type)
    {
        if (!type.IsSealed || type.BaseType != typeof(MulticastDelegate)) throw Error("Expected a runtime delegate definition.");
        var invoke = type.GetMethod("Invoke", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        Node Parameter(ParameterInfo parameter)
        {
            var node = RuntimeType(parameter.ParameterType);
            foreach (var modifier in parameter.GetRequiredCustomModifiers())
            {
                if (modifier != typeof(System.Runtime.InteropServices.InAttribute) || node.Kind != NodeKind.ByRef)
                    throw Error("Unsupported runtime delegate signature modifier.");
                node = new(NodeKind.Modified, "modreq", "", [RuntimeType(modifier), node]);
            }
            if (parameter.GetOptionalCustomModifiers().Length != 0) throw Error("Unsupported runtime delegate optional modifier.");
            return node;
        }
        return new(0x20, 0, Parameter(invoke.ReturnParameter), invoke.GetParameters().Select(Parameter).ToImmutableArray());
    }

    internal static Node RuntimeType(Type type)
    {
        if (type.IsByRef) return new(NodeKind.ByRef, "", "", [RuntimeType(type.GetElementType()!)]);
        if (type.IsPointer || type.IsFunctionPointer) throw Error("Native runtime delegate signatures are unsupported.");
        if (type.IsArray)
        {
            var element = RuntimeType(type.GetElementType()!);
            return type.IsSZArray ? new(NodeKind.SzArray, "", "", [element])
                : new(NodeKind.Array, "[" + new string(',', type.GetArrayRank() - 1) + "]", "", [element]);
        }
        if (type.IsGenericParameter) return new(NodeKind.TypeParameter,
            type.GenericParameterPosition.ToString(System.Globalization.CultureInfo.InvariantCulture), "", []);
        if (type.IsConstructedGenericType) return new(NodeKind.Generic, "", "",
            type.GetGenericArguments().Select(RuntimeType).ToImmutableArray().Insert(0, RuntimeType(type.GetGenericTypeDefinition())));
        if (type.IsPrimitive || type == typeof(void) || type == typeof(object) || type == typeof(string) || type == typeof(TypedReference))
            return new(NodeKind.Primitive, type.FullName!, "", []);
        return new(NodeKind.Named, type.FullName!, type.Assembly.FullName!, [],
            (byte)(type.IsValueType ? SignatureTypeKind.ValueType : SignatureTypeKind.Class));
    }
    internal enum NodeKind { Primitive, Named, TypeParameter, MethodParameter, Generic, SzArray, Array, ByRef, Modified }
    internal sealed record Node(NodeKind Kind, string Name, string Assembly, ImmutableArray<Node> Children, byte SignatureKind = 0)
    {
        internal TypeDefinitionHandle DefinitionHandle { get; init; }
        internal Node Unmodified => Kind == NodeKind.Modified ? Children[1] : this;
        internal string Display => Kind switch
        {
            NodeKind.TypeParameter => "!" + Name, NodeKind.MethodParameter => "!!" + Name,
            NodeKind.Generic => Children[0].Display + "<" + string.Join(",", Children.Skip(1).Select(n => n.Display)) + ">",
            NodeKind.SzArray => Children[0].Display + "[]", NodeKind.Array => Children[0].Display + Name,
            NodeKind.ByRef => Children[0].Display + "&", NodeKind.Modified => Children[1].Display, _ => Name
        };
        internal bool Same(Node other, Func<Node, Node, bool>? equivalent = null) => Kind == other.Kind && Name == other.Name &&
            SignatureKind == other.SignatureKind &&
            (StringComparer.OrdinalIgnoreCase.Equals(Assembly, other.Assembly) || equivalent?.Invoke(this, other) == true) &&
            Children.Length == other.Children.Length && Children.Zip(other.Children).All(p => p.First.Same(p.Second, equivalent));
        internal Node Substitute(ImmutableArray<Node> types, ImmutableArray<Node> methods = default)
        {
            if (Kind == NodeKind.TypeParameter || Kind == NodeKind.MethodParameter)
            {
                var args = Kind == NodeKind.TypeParameter ? types : methods;
                var index = int.Parse(Name, System.Globalization.CultureInfo.InvariantCulture);
                if (args.IsDefault) return this;
                if (index < 0 || index >= args.Length) throw Error("Generic signature argument is out of range.");
                return args[index];
            }
            return this with { Children = Children.Select(n => n.Substitute(types, methods)).ToImmutableArray() };
        }
        internal void CheckSafe(int typeArity, bool includeChildren = true)
        {
            if (Name is "System.IntPtr" or "System.UIntPtr" or "System.TypedReference" ||
                Kind == NodeKind.MethodParameter || Kind == NodeKind.TypeParameter &&
                (!int.TryParse(Name, out var index) || index < 0 || index >= typeArity))
                throw Error("Unsafe or out-of-range trusted delegate signature type.");
            if (includeChildren)
                foreach (var child in Children) child.CheckSafe(typeArity);
        }
    }
    internal sealed record MethodShape(byte Header, int Arity, Node Return, ImmutableArray<Node> Parameters)
    {
        internal IEnumerable<Node> Types => Parameters.Prepend(Return);
        internal bool CanonicalConstructor => Header == 0x20 && Arity == 0 && Return.Kind == NodeKind.Primitive &&
            Return.Name == "System.Void" && Parameters.Length == 2 && Parameters[0].Kind == NodeKind.Primitive &&
            Parameters[0].Name == "System.Object" && Parameters[1].Kind == NodeKind.Primitive && Parameters[1].Name == "System.IntPtr";
        internal bool Same(MethodShape other, Func<Node, Node, bool>? equivalent = null) =>
            Header == other.Header && Arity == other.Arity && Return.Same(other.Return, equivalent) &&
            Parameters.Length == other.Parameters.Length && Parameters.Zip(other.Parameters).All(p => p.First.Same(p.Second, equivalent));
        internal MethodShape Substitute(ImmutableArray<Node> types, ImmutableArray<Node> methods = default) =>
            this with { Return = Return.Substitute(types, methods), Parameters = Parameters.Select(n => n.Substitute(types, methods)).ToImmutableArray() };
    }

    internal static InvalidDataException Error(string message) => new("Trusted delegate metadata: " + message);
    internal static bool IsBcl(string identity)
    {
        var name = new AssemblyName(identity);
        var token = Convert.ToHexString(name.GetPublicKeyToken() ?? []).ToLowerInvariant();
        return name.Name == "System.Runtime" && token == "b03f5f7f11d50a3a" ||
            name.Name == "System.Private.CoreLib" && token == "7cec85d7bea7798e";
    }
    internal static bool HasFrameworkIdentity(string identity)
    {
        var name = new AssemblyName(identity);
        return name.Version is not null && string.IsNullOrEmpty(name.CultureName)
            && name.ContentType == AssemblyContentType.Default
            && (name.Flags & AssemblyNameFlags.Retargetable) == 0 && IsBcl(identity);
    }
    internal static string Identity(MetadataReader reader)
    {
        var d = reader.GetAssemblyDefinition();
        var name = new AssemblyName { Name = reader.GetString(d.Name), Version = d.Version, CultureName = reader.GetString(d.Culture),
            Flags = (AssemblyNameFlags)(d.Flags & AssemblyFlags.Retargetable),
            ContentType = (d.Flags & AssemblyFlags.WindowsRuntime) != 0 ? AssemblyContentType.WindowsRuntime : AssemblyContentType.Default };
        var key = reader.GetBlobBytes(d.PublicKey);
        if (key.Length == 0) name.SetPublicKeyToken([]); else name.SetPublicKey(key);
        return name.FullName!;
    }
    internal static string Reference(MetadataReader reader, AssemblyReferenceHandle handle)
    {
        var d = reader.GetAssemblyReference(handle);
        var name = new AssemblyName { Name = reader.GetString(d.Name), Version = d.Version, CultureName = reader.GetString(d.Culture),
            Flags = (AssemblyNameFlags)(d.Flags & AssemblyFlags.Retargetable),
            ContentType = (d.Flags & AssemblyFlags.WindowsRuntime) != 0 ? AssemblyContentType.WindowsRuntime : AssemblyContentType.Default };
        var key = reader.GetBlobBytes(d.PublicKeyOrToken);
        if ((d.Flags & AssemblyFlags.PublicKey) != 0) name.SetPublicKey(key); else name.SetPublicKeyToken(key);
        return name.FullName!;
    }

    internal sealed class Decoder(MetadataReader reader, string identity, BoundedSignature.WorkBudget? signatureWork = null)
        : ISignatureTypeProvider<Node, object?>
    {
        private int depth;
        private int activeSpecificationBytes;
        private string?[]? assemblyRefCache;
        private string?[]? typeDefNameCache;
        private Node?[]? typeRefCache;
        private static Node Leaf(NodeKind kind, string name, string assembly = "") => new(kind, name, assembly, []);

        private string CachedReference(MetadataReader r, AssemblyReferenceHandle handle)
        {
            if (r != reader) return Reference(r, handle);
            var row = MetadataTokens.GetRowNumber(handle);
            assemblyRefCache ??= new string?[r.GetTableRowCount(TableIndex.AssemblyRef) + 1];
            if ((uint)row < (uint)assemblyRefCache.Length)
            {
                if (assemblyRefCache[row] is { } cached) return cached;
                var computed = Reference(r, handle);
                assemblyRefCache[row] = computed;
                return computed;
            }
            return Reference(r, handle);
        }
        internal Node Type(EntityHandle handle)
        {
            if (++depth > 64) throw Error("Type nesting exceeds 64.");
            try
            {
                var node = handle.Kind switch
                {
                    HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
                    HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
                    HandleKind.TypeSpecification => GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)handle, 0),
                    _ => throw Error("Unsupported type scope.")
                };
                if (node.Display.Length > 4096) throw Error("Signature type is oversized.");
                return node;
            }
            finally { depth--; }
        }
        internal MethodShape Method(BlobHandle blob)
        {
            BoundedSignature.Check(reader, blob, SignatureKind.Method, budget: signatureWork);
            var signature = new SignatureDecoder<Node, object?>(this, reader, null);
            var bytes = reader.GetBlobReader(blob);
            var method = signature.DecodeMethodSignature(ref bytes);
            if (method.RequiredParameterCount != method.ParameterTypes.Length ||
                method.Header.CallingConvention != SignatureCallingConvention.Default || method.Header.HasExplicitThis)
                throw Error("Unsupported or trailing method signature data.");
            return new(method.Header.RawValue, method.GenericParameterCount, method.ReturnType, method.ParameterTypes);
        }
        internal ImmutableArray<Node> MethodArguments(MethodSpecification method)
        {
            BoundedSignature.Check(reader, method, signatureWork);
            return method.DecodeSignature(this, null);
        }

        internal Node Field(MemberReference member)
        {
            BoundedSignature.Check(reader, member.Signature, SignatureKind.Field, budget: signatureWork);
            return member.DecodeFieldSignature(this, null);
        }

        private static readonly Node?[] PrimitiveNodes = BuildPrimitiveNodes();
        private static Node?[] BuildPrimitiveNodes()
        {
            var table = new Node?[32];
            foreach (var code in Enum.GetValues<PrimitiveTypeCode>())
            {
                var idx = (int)code;
                if ((uint)idx < (uint)table.Length)
                    table[idx] = Leaf(NodeKind.Primitive, "System." + code);
            }
            return table;
        }
        public Node GetPrimitiveType(PrimitiveTypeCode code)
        {
            var idx = (int)code;
            return (uint)idx < (uint)PrimitiveNodes.Length && PrimitiveNodes[idx] is { } cached
                ? cached : Leaf(NodeKind.Primitive, "System." + code);
        }
        public Node GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind)
        {
            string name;
            if (r == reader)
            {
                var row = MetadataTokens.GetRowNumber(h);
                typeDefNameCache ??= new string?[r.GetTableRowCount(TableIndex.TypeDef) + 1];
                if ((uint)row < (uint)typeDefNameCache.Length && typeDefNameCache[row] is { } cachedName)
                {
                    name = cachedName;
                }
                else
                {
                    var t = r.GetTypeDefinition(h);
                    var outer = t.GetDeclaringType();
                    name = r.GetString(t.Name);
                    if (!outer.IsNil) name = Type(outer).Name + "+" + name;
                    else if (r.GetString(t.Namespace) is { Length: > 0 } ns) name = ns + "." + name;
                    if ((uint)row < (uint)typeDefNameCache.Length) typeDefNameCache[row] = name;
                }
            }
            else
            {
                var t = r.GetTypeDefinition(h);
                var outer = t.GetDeclaringType();
                name = r.GetString(t.Name);
                if (!outer.IsNil) name = Type(outer).Name + "+" + name;
                else if (r.GetString(t.Namespace) is { Length: > 0 } ns) name = ns + "." + name;
            }
            return Leaf(NodeKind.Named, name, identity) with { SignatureKind = kind, DefinitionHandle = h };
        }
        public Node GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind)
        {
            if (r == reader)
            {
                var row = MetadataTokens.GetRowNumber(h);
                typeRefCache ??= new Node?[r.GetTableRowCount(TableIndex.TypeRef) + 1];
                if ((uint)row < (uint)typeRefCache.Length && typeRefCache[row] is { } cached)
                    return kind == 0 ? cached : cached with { SignatureKind = kind };
                var t = r.GetTypeReference(h);
                var name = r.GetString(t.Name);
                Node node;
                if (t.ResolutionScope.Kind == HandleKind.TypeReference)
                {
                    var outer = Type(t.ResolutionScope);
                    node = Leaf(NodeKind.Named, outer.Name + "+" + name, outer.Assembly);
                }
                else if (t.ResolutionScope.Kind == HandleKind.AssemblyReference)
                {
                    if (r.GetString(t.Namespace) is { Length: > 0 } ns) name = ns + "." + name;
                    node = Leaf(NodeKind.Named, name, CachedReference(r, (AssemblyReferenceHandle)t.ResolutionScope));
                }
                else throw Error("Type reference requires assembly scope.");
                if ((uint)row < (uint)typeRefCache.Length) typeRefCache[row] = node;
                return kind == 0 ? node : node with { SignatureKind = kind };
            }
            else
            {
                var t = r.GetTypeReference(h);
                var name = r.GetString(t.Name);
                if (t.ResolutionScope.Kind == HandleKind.TypeReference)
                {
                    var outer = Type(t.ResolutionScope);
                    return Leaf(NodeKind.Named, outer.Name + "+" + name, outer.Assembly) with { SignatureKind = kind };
                }
                if (t.ResolutionScope.Kind != HandleKind.AssemblyReference) throw Error("Type reference requires assembly scope.");
                if (r.GetString(t.Namespace) is { Length: > 0 } ns) name = ns + "." + name;
                return Leaf(NodeKind.Named, name, Reference(r, (AssemblyReferenceHandle)t.ResolutionScope)) with { SignatureKind = kind };
            }
        }
        public Node GetTypeFromSpecification(MetadataReader r, object? context, TypeSpecificationHandle h, byte kind)
        {
            if (++depth > 64) throw Error("Type specification nesting exceeds 64.");
            var outermost = activeSpecificationBytes == 0;
            try
            {
                var blob = r.GetTypeSpecification(h).Signature;
                BoundedSignature.Check(r, blob, kind: null, budget: signatureWork);
                var bytes = r.GetBlobReader(blob);
                activeSpecificationBytes += bytes.Length;
                if (activeSpecificationBytes > BoundedSignature.MaxNestedTypeSpecificationBytes)
                    throw Error("Nested type specifications exceed the profile limit.");
                return new SignatureDecoder<Node, object?>(this, r, null).DecodeType(ref bytes);
            }
            finally
            {
                if (outermost) activeSpecificationBytes = 0;
                depth--;
            }
        }
        public Node GetGenericInstantiation(Node type, ImmutableArray<Node> args) => new(NodeKind.Generic, "", "", args.Insert(0, type));
        public Node GetGenericTypeParameter(object? c, int index) => Leaf(NodeKind.TypeParameter, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        public Node GetGenericMethodParameter(object? c, int index) => Leaf(NodeKind.MethodParameter, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        public Node GetSZArrayType(Node t) => new(NodeKind.SzArray, "", "", [t]);
        // C# emits explicit zero lower bounds for rectangular arrays such as int[,].
        public Node GetArrayType(Node t, ArrayShape s) => s.Rank is >= 1 and <= 32 && s.Sizes.IsEmpty
            && (s.LowerBounds.IsEmpty || (s.Rank > 1 && s.LowerBounds.Length == s.Rank && s.LowerBounds.All(bound => bound == 0)))
            ? new(NodeKind.Array, "[" + new string(',', s.Rank - 1) + "]", "", [t]) : throw Error("Unsupported array bounds.");
        public Node GetByReferenceType(Node t) => new(NodeKind.ByRef, "", "", [t]);
        public Node GetModifiedType(Node m, Node t, bool required)
        {
            if (required && m.Kind == NodeKind.Named && m.Name == "System.Runtime.InteropServices.InAttribute" &&
                HasFrameworkIdentity(m.Assembly) && t.Kind == NodeKind.ByRef)
                return new(NodeKind.Modified, "modreq", "", [m, t]);
            if (required && m.Kind == NodeKind.Named && m.Name == "System.Runtime.CompilerServices.IsExternalInit" &&
                HasFrameworkIdentity(m.Assembly) && t is { Kind: NodeKind.Primitive, Name: "System.Void" })
                return new(NodeKind.Modified, "modreq", "", [m, t]);
            throw Error("Unsupported delegate signature modifier; only framework readonly managed-reference and init-return modifiers are supported.");
        }
        public Node GetPinnedType(Node t) => throw Error("Pinned delegate signatures are unsupported.");
        public Node GetPointerType(Node t) => throw Error("Pointer delegate signatures are unsupported.");
        public Node GetFunctionPointerType(MethodSignature<Node> s) => throw Error("Function-pointer delegate signatures are unsupported.");
    }
}
