using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private static readonly bool s_verifiedValueStackAbi =
            OperatingSystem.IsAndroid()
                ? RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                : (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) &&
                  RuntimeInformation.ProcessArchitecture == Architecture.X64;
        private readonly Dictionary<int, StackValue> verifiedValueSpanConstructors = [];
        private readonly Dictionary<int, Node> verifiedValueSpanItems = [];
        private readonly Dictionary<int, Node> verifiedValueSpanLengths = [];

        private bool HasVerifiedValueOutputs(MethodDefinition method)
        {
            var shape = EvidenceDecoder.Method(method.Signature);
            var outputIndices = method.GetParameters()
                .Select(h => metadata.GetParameter(h))
                .Where(p => p.SequenceNumber > 0 &&
                    (p.Attributes & (ParameterAttributes.In | ParameterAttributes.Out)) == ParameterAttributes.Out)
                .Select(p => (int)p.SequenceNumber - 1).ToHashSet();
            for (int i = 0; i < shape.Parameters.Length; i++)
            {
                var node = shape.Parameters[i].Unmodified;
                if (node.Kind == NodeKind.ByRef && (!outputIndices.Contains(i) ||
                    node.Children[0].SignatureKind != (byte)SignatureTypeKind.ValueType ||
                    ResolveValueLayout(node.Children[0]) is null))
                    return false;
            }
            return true;
        }

        private Dictionary<int, Node> VerifiedSpanLocals(MethodBodyBlock body)
        {
            if (body.LocalSignature.IsNil) return [];
            var sig = metadata.GetStandaloneSignature(body.LocalSignature);
            var nodes = DecodeEvidenceLocals(sig);
            return nodes.Select((node, i) => (node, i))
                .Where(x => x.node.Kind == NodeKind.Generic && x.node.Children.Length == 2 &&
                    VerifiedRuntimeType(x.node.Children[0]) == typeof(Span<>) &&
                    x.node.Children[1].SignatureKind == (byte)SignatureTypeKind.ValueType &&
                    ResolveValueLayout(x.node.Children[1]) is not null)
                .ToDictionary(x => x.i, x => x.node.Children[1]);
        }

        private bool TryBoundValueSpanLength(List<LookupInstruction> ops, int alloc, HashSet<int> blocks,
            ImmutableArray<Shape> locals, MethodShape caller, out int maximum, out int guard)
        {
            maximum = 0;
            guard = alloc - 9;
            if (guard < 0) return false;
            int source = Slot(ops[guard], "ldloc");
            int temporary = Slot(ops[alloc - 4], "ldloc");
            var branch = ops[guard + 2];
            if ((uint)source >= locals.Length || (uint)temporary >= locals.Length || source == temporary ||
                locals[source].SignatureName != "System.Int32" || locals[temporary].SignatureName != "System.Int32" ||
                !TryGetInteger(ops[guard + 1], out maximum) || maximum < 0 ||
                branch.Name is not ("bgt" or "bgt.s" or "bgt.un" or "bgt.un.s") ||
                branch.End + (long)branch.Value <= ops[alloc + 3].Offset ||
                Slot(ops[guard + 3], "ldloc") != source || Slot(ops[guard + 4], "stloc") != temporary ||
                Slot(ops[alloc + 1], "ldloc") != temporary)
                return false;
            if (branch.Name is "bgt.un" or "bgt.un.s") return true;

            // A signed upper bound suffices only for a local containing the
            // nonnegative result of the actual readonly Span length accessor.
            int definition = -1;
            for (int i = 0; i < ops.Count; i++)
            {
                if (Slot(ops[i], "ldloca") == source) return false;
                if (Slot(ops[i], "stloc") != source) continue;
                if (definition >= 0 || i < 2 || i >= guard) return false;
                definition = i;
            }
            if (definition < 0 || blocks.Contains(ops[definition].Offset) ||
                blocks.Contains(ops[definition - 1].Offset) ||
                ops[definition - 2].Name is not ("ldarga" or "ldarga.s") ||
                ops[definition - 1].Name != "call" ||
                MetadataTokens.EntityHandle(ops[definition - 1].Value) is not
                    { Kind: HandleKind.MemberReference } handle) return false;
            int argument = ops[definition - 2].Value - ((caller.Header & 0x20) != 0 ? 1 : 0);
            if ((uint)argument >= caller.Parameters.Length ||
                caller.Parameters[argument] is not { Kind: NodeKind.Generic, Children: [_, var element] } parameter ||
                !SpanOf(parameter, element)) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
            if (member.GetKind() != MemberReferenceKind.Method ||
                !metadata.StringComparer.Equals(member.Name, "get_Length") ||
                !SpanOf(EvidenceDecoder.Type(member.Parent), element)) return false;
            var shape = EvidenceDecoder.Method(member.Signature);
            return shape is { Header: 0x20, Arity: 0, Parameters: [] } && IsInt(shape.Return);
        }

        private void CollectVerifiedValueSpanMembers()
        {
            if (trustedDelegateProviders is null || resolveVerifiedRuntime is null || !s_verifiedValueStackAbi) return;
            foreach (var h in metadata.MemberReferences)
            {
                var m = metadata.GetMemberReference(h);
                if (m.GetKind() != MemberReferenceKind.Method || m.Parent.Kind != HandleKind.TypeSpecification) continue;
                var parent = (TypeSpecificationHandle)m.Parent;
                var sig = metadata.GetBlobReader(metadata.GetTypeSpecification(parent).Signature);
                if (sig.ReadByte() != 0x15 || sig.ReadByte() != 0x11) continue;
                var span = sig.ReadTypeHandle();
                if (!IsFrameworkTypeReference(span, "System", "Span`1") ||
                    VerifiedRuntimeType(EvidenceDecoder.Type(span)) != typeof(Span<>) ||
                    sig.ReadCompressedInteger() != 1 || sig.ReadByte() != 0x11 ||
                    DescribeStackValue(MetadataTokens.GetToken(sig.ReadTypeHandle())) is not { } element || sig.RemainingBytes != 0) continue;
                var signature = metadata.GetBlobBytes(m.Signature).AsSpan();
                var token = MetadataTokens.GetToken(h);
                switch (metadata.GetString(m.Name))
                {
                    case ".ctor" when signature.SequenceEqual(new byte[] { 0x20, 2, 1, 0x0f, 1, 8 }):
                        stackSpanWidths.Add(token, element.Layout.Size);
                        verifiedValueSpanConstructors.Add(token, element);
                        break;
                    case "get_Item" when signature.SequenceEqual(new byte[] { 0x20, 1, 0x10, 0x13, 0, 8 }):
                        verifiedValueSpanItems.Add(token, element.Type);
                        break;
                    case "get_Length" when signature.SequenceEqual(new byte[] { 0x20, 0, 8 }):
                        verifiedValueSpanLengths.Add(token, element.Type);
                        break;
                }
            }
        }

        private void ProveValueSpanLocalUses(List<LookupInstruction> ops, ImmutableArray<Shape> locals, HashSet<int> blocks,
            HashSet<int> verifiedConstructors, Dictionary<int, Node> spanLocals, ImmutableArray<Node> localTypes,
            MethodShape caller)
        {
            bool SpanLocal(int index) => spanLocals.ContainsKey(index);
            bool SameLocal(int index, Node expected) =>
                spanLocals.TryGetValue(index, out var actual) && SameStackValue(actual, expected);
            bool SafeInterior(int first, int last)
            {
                for (int i = first + 1; i <= last; ++i)
                    if (blocks.Contains(ops[i].Offset)) return false;
                return true;
            }

            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                if (SpanLocal(Slot(op, "stloc")))
                {
                    var expected = spanLocals[Slot(op, "stloc")];
                    if (i == 0 || blocks.Contains(op.Offset) ||
                        (!verifiedConstructors.Contains(ops[i - 1].Offset) &&
                         !SameLocal(Slot(ops[i - 1], "ldloc"), expected) &&
                         !IsFreshArrayConversion(i, expected)))
                        throw Invalid("A verified value span local requires a proven construction or local copy.");
                }
                if (spanLocals.TryGetValue(Slot(op, "ldloc"), out var destination) &&
                    (i + 1 >= ops.Count || !SpanLocal(Slot(ops[i + 1], "stloc")) &&
                        !IsReadOnlyParameterCopy(i, destination)))
                    throw Invalid("A verified value span cannot escape its local copies.");
                if (!spanLocals.TryGetValue(Slot(op, "ldloca"), out var element)) continue;
                if (i + 1 < ops.Count && ops[i + 1].Name == "call" &&
                    verifiedValueSpanLengths.TryGetValue(ops[i + 1].Value, out var lengthType) &&
                    SameStackValue(lengthType, element) && SafeInterior(i, i + 1)) continue;
                if (i + 3 >= ops.Count || !IsIndex(ops[i + 1]) || ops[i + 2].Name != "call" ||
                    (!verifiedValueSpanItems.TryGetValue(ops[i + 2].Value, out var itemType) || !SameStackValue(itemType, element)))
                    throw Invalid("A verified value span address must be used by its bounded indexer.");
                int end = i + 3;
                if (ops[end].Name != "ldobj" || !MatchesStackValue(ops[end].Value, element))
                    end = FindVerifiedValueStore(ops, end, localTypes, element);
                if (end < 0 || !SafeInterior(i, end))
                    throw Invalid("A verified value span element must be read or written by value.");
            }

            bool IsFreshArrayConversion(int store, Node element)
            {
                if (store < 2 || ops[store - 2].Name != "newarr" ||
                    !MatchesStackValue(ops[store - 2].Value, element) || !SafeInterior(store - 2, store) ||
                    ops[store - 1].Name != "call" || MetadataTokens.EntityHandle(ops[store - 1].Value) is not
                        { Kind: HandleKind.MemberReference } handle) return false;
                var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (member.GetKind() != MemberReferenceKind.Method ||
                    !metadata.StringComparer.Equals(member.Name, "op_Implicit") ||
                    !SpanOf(EvidenceDecoder.Type(member.Parent), element, writable: true)) return false;
                var method = EvidenceDecoder.Method(member.Signature);
                var generic = new Node(NodeKind.TypeParameter, "0", "", []);
                return method is { Header: 0, Arity: 0, Parameters: [{ Kind: NodeKind.SzArray, Children: [var item] }] } &&
                    item.Same(generic) && SpanOf(method.Return, generic, writable: true);
            }

            bool IsReadOnlyParameterCopy(int load, Node element)
            {
                if (load == 0 || ops[load - 1].Name is not ("ldarga" or "ldarga.s") ||
                    !SafeInterior(load - 1, load + 1)) return false;
                int argument = ops[load - 1].Value - ((caller.Header & 0x20) != 0 ? 1 : 0);
                return (uint)argument < caller.Parameters.Length && SpanOf(caller.Parameters[argument], element) &&
                    IsInlineCopy(ops[load + 1], element, writable: false);
            }

            bool IsIndex(LookupInstruction instruction)
            {
                int slot = Slot(instruction, "ldloc");
                return TryGetInteger(instruction, out _) ||
                    slot >= 0 && slot < locals.Length && locals[slot].SignatureName == "System.Int32";
            }
        }

        private int FindVerifiedValueStore(List<LookupInstruction> ops, int start, ImmutableArray<Node> locals, Node element)
        {
            var values = new List<Node>();
            for (int i = start; i < ops.Count && i - start < 32; i++)
            {
                var op = ops[i];
                int local = Slot(op, "ldloc");
                if (local >= 0 && local < locals.Length && ResolveValueLayout(locals[local]) is not null)
                    values.Add(locals[local]);
                else if (op.Name == "ldc.r4")
                    values.Add(new(NodeKind.Primitive, "System.Single", "", []));
                else if (op.Name == "ldc.r8")
                    values.Add(new(NodeKind.Primitive, "System.Double", "", []));
                else if (TryGetInteger(op, out _))
                    values.Add(new(NodeKind.Primitive, "System.Int32", "", []));
                else if (op.Name is "add" or "sub" or "mul" or "div" && values.Count >= 2 &&
                    values[^1].Kind == NodeKind.Primitive && values[^1].Same(values[^2]))
                    values.RemoveAt(values.Count - 1);
                else if (op.Name == "newobj" && TryVerifiedValueConstructor(op.Value, out var constructed, out var signature) &&
                    signature.Parameters.Length <= values.Count &&
                    signature.Parameters.Zip(values.Skip(values.Count - signature.Parameters.Length))
                        .All(pair => SameStackValue(pair.Second, pair.First)))
                {
                    values.RemoveRange(values.Count - signature.Parameters.Length, signature.Parameters.Length);
                    values.Add(constructed);
                }
                else if (op.Name == "stobj" && values.Count == 1 && SameStackValue(values[0], element) &&
                    MatchesStackValue(op.Value, element))
                    return i;
                else return -1;
            }
            return -1;
        }

        private bool TryVerifiedValueConstructor(int token, out Node type, out MethodShape signature)
        {
            type = null!;
            signature = null!;
            var h = MetadataTokens.EntityHandle(token);
            EntityHandle owner;
            StringHandle name;
            BlobHandle blob;
            if (h.Kind == HandleKind.MemberReference)
            {
                var member = metadata.GetMemberReference((MemberReferenceHandle)h);
                if (member.GetKind() != MemberReferenceKind.Method) return false;
                (owner, name, blob) = (member.Parent, member.Name, member.Signature);
            }
            else if (h.Kind == HandleKind.MethodDefinition)
            {
                var method = metadata.GetMethodDefinition((MethodDefinitionHandle)h);
                (owner, name, blob) = (method.GetDeclaringType(), method.Name, method.Signature);
            }
            else return false;
            if (!metadata.StringComparer.Equals(name, ".ctor") ||
                DescribeStackValue(MetadataTokens.GetToken(owner)) is not { } value) return false;
            signature = EvidenceDecoder.Method(blob);
            type = value.Type;
            return signature.Header == 0x20 && signature.Arity == 0 && signature.Return.Name == "System.Void" &&
                signature.Parameters.All(parameter => ResolveValueLayout(parameter) is not null);
        }
    }
}
