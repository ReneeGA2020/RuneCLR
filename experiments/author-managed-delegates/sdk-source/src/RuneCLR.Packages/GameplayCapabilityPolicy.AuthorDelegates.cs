using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly Dictionary<string, Definition> authorDelegates = new(StringComparer.Ordinal);
        private readonly HashSet<int> authorConstructorTokens = new();

        private void CollectAuthorDelegates(HashSet<int> tokens)
        {
            // Only the full managed-delegate route opts into author declarations. Nothing is
            // registered as a trusted provider, and no author-supplied proof is consulted.
            if (trustedDelegateProviders is null) return;
            var decoder = EvidenceDecoder;
            foreach (var handle in metadata.TypeDefinitions)
            {
                var type = metadata.GetTypeDefinition(handle);
                if (type.BaseType.IsNil) continue;
                var parent = decoder.Type(type.BaseType);
                if (parent.Kind != NodeKind.Named || parent.Name != "System.MulticastDelegate" || !IsBcl(parent.Assembly)) continue;
                var definition = ReadDefinition(metadata, decoder, handle);
                var declaring = decoder.Type(handle);
                DemandEvidenceType(declaring);
                authorDelegates.Add(declaring.Name, definition);
                foreach (var (name, shape) in definition.Methods)
                    Demand(new(ownIdentity, ApiTargetKind.Method, declaring.Name, name,
                        new(shape.Return.Display, shape.Parameters.Select(n => n.Display).ToImmutableArray(), 0, true)));
                foreach (var part in definition.Methods["Invoke"].Types) DemandEvidenceType(part);
                var ctor = type.GetMethods().Single(h => metadata.GetString(metadata.GetMethodDefinition(h).Name) == ".ctor");
                var token = MetadataTokens.GetToken(ctor);
                tokens.Add(token);
                authorConstructorTokens.Add(token);
                trustedConstructors.Add(token, definition.Methods["Invoke"]);
            }
        }

        private bool AuthorDefinition(EntityHandle parent, out Definition definition, out ImmutableArray<Node> arguments)
        {
            definition = null!;
            arguments = default;
            if (authorDelegates.Count == 0 || parent.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)) return false;
            var type = EvidenceDecoder.Type(parent);
            var root = type.Kind == NodeKind.Generic ? type.Children[0] : type;
            if (!StringComparer.OrdinalIgnoreCase.Equals(root.Assembly, ownIdentity) || !authorDelegates.TryGetValue(root.Name, out definition!)) return false;
            if (type.Kind == NodeKind.Generic) arguments = type.Children.RemoveAt(0);
            else if (definition.Arity == 0) arguments = [];
            if (!arguments.IsDefault && arguments.Length != definition.Arity) throw Invalid("Author delegate generic arity mismatch.");
            if (!arguments.IsDefault) foreach (var argument in arguments) DemandEvidenceType(argument);
            return true;
        }

        private bool CollectAuthorDelegateConstructor(MemberReferenceHandle handle, MemberReference member)
        {
            if (!AuthorDefinition(member.Parent, out var definition, out var arguments)) return false;
            if (!definition.Methods[".ctor"].Same(EvidenceDecoder.Method(member.Signature)))
                throw Invalid("Author delegate constructor signature differs from its definition.");
            trustedConstructors.Add(MetadataTokens.GetToken(handle), definition.Methods["Invoke"].Substitute(arguments));
            authorConstructorTokens.Add(MetadataTokens.GetToken(handle));
            return true;
        }

        private void ValidateAuthorMember(MemberReference member, string name)
        {
            if (!AuthorDefinition(member.Parent, out var definition, out _)) return;
            if (member.GetKind() != MemberReferenceKind.Method || !definition.Methods.TryGetValue(name, out var shape) ||
                !shape.Same(EvidenceDecoder.Method(member.Signature)))
                throw Invalid("Author delegate member signature differs from its definition.");
        }

        private bool AuthorHandlerCompatible(MethodShape invoke, MethodShape handler)
        {
            if (invoke.Arity != handler.Arity || invoke.Parameters.Length != handler.Parameters.Length) return false;
            return ReferenceConversion(handler.Return, invoke.Return) &&
                invoke.Parameters.Zip(handler.Parameters).All(p => ReferenceConversion(p.First, p.Second));
        }

        // Bounded metadata-only reference variance. Exact value/ref/generic slots remain exact.
        // Unknown external hierarchies are not guessed or loaded into the host.
        private bool ReferenceConversion(Node from, Node to, int depth = 0, HashSet<string>? visited = null)
        {
            if (from.Same(to)) return true;
            if (depth >= 64 || !KnownReference(from)) return false;
            if (to.Kind == NodeKind.Primitive && to.Name == "System.Object") return true;
            if (from.Kind != NodeKind.Named || from.Assembly != ownIdentity) return false;
            visited ??= new(StringComparer.Ordinal);
            if (!visited.Add(from.Name)) return false;
            var handle = metadata.TypeDefinitions.FirstOrDefault(h => EvidenceDecoder.Type(h).Name == from.Name);
            if (handle.IsNil) return false;
            var type = metadata.GetTypeDefinition(handle);
            if (!type.BaseType.IsNil && ReferenceConversion(EvidenceDecoder.Type(type.BaseType), to, depth + 1, visited)) return true;
            return type.GetInterfaceImplementations().Any(h =>
                ReferenceConversion(EvidenceDecoder.Type(metadata.GetInterfaceImplementation(h).Interface), to, depth + 1, visited));
        }

        private bool KnownReference(Node node)
        {
            if (node.Kind == NodeKind.Primitive) return node.Name is "System.Object" or "System.String";
            if (node.Kind is NodeKind.Array or NodeKind.SzArray) return true;
            if (node.Kind != NodeKind.Named || node.Assembly != ownIdentity) return false;
            var handle = metadata.TypeDefinitions.FirstOrDefault(h => EvidenceDecoder.Type(h).Name == node.Name);
            if (handle.IsNil) return false;
            var type = metadata.GetTypeDefinition(handle);
            if ((type.Attributes & TypeAttributes.Interface) != 0) return true;
            if (type.BaseType.IsNil) return false;
            var parent = EvidenceDecoder.Type(type.BaseType);
            return !(IsBcl(parent.Assembly) && parent.Name is "System.ValueType" or "System.Enum");
        }
    }
}
