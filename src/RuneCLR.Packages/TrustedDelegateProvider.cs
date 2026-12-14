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
public sealed class TrustedDelegateProvider
{
    public string AssemblyIdentity { get; }
    public string ImageSha256 { get; }
    public ImmutableArray<string> DelegateTypeNames { get; }
    internal ImmutableDictionary<string, Definition> Definitions { get; }
    private readonly ImmutableDictionary<string, ImmutableArray<string>> referenceParents;

    private TrustedDelegateProvider(string identity, string hash, ImmutableDictionary<string, Definition> definitions,
        ImmutableDictionary<string, ImmutableArray<string>> referenceParents)
    {
        AssemblyIdentity = identity;
        ImageSha256 = hash;
        Definitions = definitions;
        this.referenceParents = referenceParents;
        DelegateTypeNames = definitions.Keys.Order(StringComparer.Ordinal).ToImmutableArray();
    }

    /// <summary>Selects actual delegate TypeDefs from trusted provider bytes, not from author claims.
    /// Provider native methods are not subjected to author intake. Selected delegates must themselves
    /// have ordinary managed runtime constructor/Invoke definitions and supported signatures.</summary>
    public static TrustedDelegateProvider Create(ReadOnlyMemory<byte> providerImage, params string[] delegateTypeNames)
    {
        ArgumentNullException.ThrowIfNull(delegateTypeNames);
        if (providerImage.IsEmpty || providerImage.Length > ManagedAssemblyInspector.MaximumImageBytes)
            throw new InvalidDataException("A trusted delegate provider must be a bounded managed image.");
        if (delegateTypeNames.Length is < 1 or > 256)
            throw new ArgumentException("Select between 1 and 256 delegate definitions.", nameof(delegateTypeNames));
        var names = delegateTypeNames.ToArray();
        if (names.Any(n => string.IsNullOrWhiteSpace(n) || n.Length > 1024) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new ArgumentException("Delegate definition names must be nonempty, bounded and unique.", nameof(delegateTypeNames));
        var snapshot = providerImage.ToArray();
        try
        {
            using var pe = new PEReader(ImmutableArray.CreateRange(snapshot));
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
                ReadReferenceParents(reader, decoder));
        }
        catch (Exception e) when (e is BadImageFormatException or ArgumentException or InvalidOperationException or
            IndexOutOfRangeException or OverflowException)
        { throw Error("Malformed trusted delegate metadata: " + e.GetType().Name); }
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
        var byReferences = invoke.Parameters.Where(node => node.Kind == NodeKind.ByRef).ToArray();
        return begin.Parameters.Length == invoke.Parameters.Length + 2 &&
            invoke.Parameters.Zip(begin.Parameters).All(pair => pair.First.Same(pair.Second)) &&
            IsFrameworkClass(begin.Return, "System.IAsyncResult") &&
            IsFrameworkClass(begin.Parameters[^2], "System.AsyncCallback") &&
            begin.Parameters[^1] is { Kind: NodeKind.Primitive, Name: "System.Object" } &&
            end.Parameters.Length == byReferences.Length + 1 &&
            byReferences.Zip(end.Parameters).All(pair => pair.First.Same(pair.Second)) &&
            IsFrameworkClass(end.Parameters[^1], "System.IAsyncResult") &&
            end.Return.Same(invoke.Return);
    }

    private static bool IsFrameworkClass(Node node, string name) =>
        node.Kind == NodeKind.Named && node.Name == name && node.SignatureKind == (byte)SignatureTypeKind.Class
        && HasFrameworkIdentity(node.Assembly);

    private static ImmutableDictionary<string, ImmutableArray<string>> ReadReferenceParents(MetadataReader reader, Decoder decoder)
    {
        var result = ImmutableDictionary.CreateBuilder<string, ImmutableArray<string>>(StringComparer.Ordinal);
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            if (type.GetGenericParameters().Count != 0) continue;
            var baseType = type.BaseType;
            if (baseType.Kind == HandleKind.TypeReference)
            {
                var parent = decoder.Type(baseType);
                if (parent.Name is "System.ValueType" or "System.Enum") continue;
            }
            var parents = ImmutableArray.CreateBuilder<string>();
            if (!baseType.IsNil && baseType.Kind == HandleKind.TypeDefinition)
                parents.Add(decoder.Type(baseType).Name);
            foreach (var implemented in type.GetInterfaceImplementations())
            {
                var iface = reader.GetInterfaceImplementation(implemented).Interface;
                if (iface.Kind == HandleKind.TypeDefinition)
                    parents.Add(decoder.Type(iface).Name);
            }
            if (parents.Count != 0) result.Add(decoder.Type(handle).Name, parents.ToImmutable());
        }
        return result.ToImmutable();
    }

    internal bool HasReferenceConversion(string source, string target)
    {
        var pending = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { source };
        pending.Enqueue(source);
        while (pending.TryDequeue(out var type) && visited.Count <= 256)
        {
            if (!referenceParents.TryGetValue(type, out var parents)) continue;
            foreach (var parent in parents)
            {
                if (parent == target) return true;
                if (visited.Add(parent)) pending.Enqueue(parent);
            }
        }
        return false;
    }

    internal sealed record Definition(int Arity, ImmutableDictionary<string, MethodShape> Methods);
    internal enum NodeKind { Primitive, Named, TypeParameter, MethodParameter, Generic, SzArray, Array, ByRef }
    internal sealed record Node(NodeKind Kind, string Name, string Assembly, ImmutableArray<Node> Children, byte SignatureKind = 0)
    {
        internal TypeDefinitionHandle DefinitionHandle { get; init; }
        internal string Display => Kind switch
        {
            NodeKind.TypeParameter => "!" + Name, NodeKind.MethodParameter => "!!" + Name,
            NodeKind.Generic => Children[0].Display + "<" + string.Join(",", Children.Skip(1).Select(n => n.Display)) + ">",
            NodeKind.SzArray => Children[0].Display + "[]", NodeKind.Array => Children[0].Display + Name,
            NodeKind.ByRef => Children[0].Display + "&", _ => Name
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
        internal void CheckSafe(int typeArity)
        {
            if (Name is "System.IntPtr" or "System.UIntPtr" or "System.TypedReference" ||
                Kind == NodeKind.MethodParameter || Kind == NodeKind.TypeParameter &&
                (!int.TryParse(Name, out var index) || index < 0 || index >= typeArity))
                throw Error("Unsafe or out-of-range trusted delegate signature type.");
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

    internal sealed class Decoder(MetadataReader reader, string identity) : ISignatureTypeProvider<Node, object?>
    {
        private int depth;
        private int activeSpecificationBytes;
        private static Node Leaf(NodeKind kind, string name, string assembly = "") => new(kind, name, assembly, []);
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
            BoundedSignature.Check(reader, blob, SignatureKind.Method);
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
            BoundedSignature.Check(reader, method);
            return method.DecodeSignature(this, null);
        }

        internal Node Field(MemberReference member)
        {
            BoundedSignature.Check(reader, member.Signature, SignatureKind.Field);
            return member.DecodeFieldSignature(this, null);
        }

        public Node GetPrimitiveType(PrimitiveTypeCode code) => Leaf(NodeKind.Primitive, "System." + code);
        public Node GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind)
        {
            var t = r.GetTypeDefinition(h);
            var outer = t.GetDeclaringType();
            var name = r.GetString(t.Name);
            if (!outer.IsNil) name = Type(outer).Name + "+" + name;
            else if (r.GetString(t.Namespace) is { Length: > 0 } ns) name = ns + "." + name;
            return Leaf(NodeKind.Named, name, identity) with { SignatureKind = kind, DefinitionHandle = h };
        }
        public Node GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind)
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
        public Node GetTypeFromSpecification(MetadataReader r, object? context, TypeSpecificationHandle h, byte kind)
        {
            if (++depth > 64) throw Error("Type specification nesting exceeds 64.");
            var outermost = activeSpecificationBytes == 0;
            try
            {
                var blob = r.GetTypeSpecification(h).Signature;
                BoundedSignature.Check(r, blob, kind: null);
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
        public Node GetArrayType(Node t, ArrayShape s) => s.Rank is >= 1 and <= 32 && s.LowerBounds.IsEmpty && s.Sizes.IsEmpty
            ? new(NodeKind.Array, "[" + new string(',', s.Rank - 1) + "]", "", [t]) : throw Error("Unsupported array bounds.");
        public Node GetByReferenceType(Node t) => new(NodeKind.ByRef, "", "", [t]);
        public Node GetModifiedType(Node m, Node t, bool required) => throw Error("Modified delegate signature types are unsupported.");
        public Node GetPinnedType(Node t) => throw Error("Pinned delegate signatures are unsupported.");
        public Node GetPointerType(Node t) => throw Error("Pointer delegate signatures are unsupported.");
        public Node GetFunctionPointerType(MethodSignature<Node> s) => throw Error("Function-pointer delegate signatures are unsupported.");
    }
}
