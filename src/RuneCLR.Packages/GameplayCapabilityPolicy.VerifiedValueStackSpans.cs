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
        private sealed record ByValueCall(Node? Receiver, MethodShape Signature);
        private readonly Dictionary<(int, bool), ByValueCall?> verifiedByValueCalls = [];
        private readonly Dictionary<int, ByValueCall?> runtimeValueCalls = [];

        private ByValueCall? CheckRuntimeValueCall(LookupInstruction op)
        {
            if (op.Name != "call" || MetadataTokens.EntityHandle(op.Value) is not
                { Kind: HandleKind.MemberReference } handle) return null;
            if (runtimeValueCalls.TryGetValue(op.Value, out var prior)) return prior;
            return runtimeValueCalls[op.Value] = Inspect();

            ByValueCall? Inspect()
            {
                var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (member.GetKind() != MemberReferenceKind.Method ||
                    VerifiedRuntimeType(EvidenceDecoder.Type(member.Parent)) is not { } owner ||
                    ResolveRuntimeValueLayout(owner, 0) is null) return null;
                var shape = EvidenceDecoder.Method(member.Signature);
                if (shape.Header is not (0 or 0x20) || shape.Arity != 0 || ResolveValueLayout(shape.Return) is null ||
                    shape.Parameters.Any(p => ResolveValueLayout(p) is null)) return null;
                var name = metadata.GetString(member.Name);
                bool instance = shape.Header == 0x20;
                var flags = BindingFlags.Public | BindingFlags.DeclaredOnly |
                    (instance ? BindingFlags.Instance : BindingFlags.Static);
                var matches = owner.GetMethods(flags)
                    .Where(method => method.Name == name && !method.IsGenericMethod &&
                        Matches(method.ReturnParameter, shape.Return) &&
                        method.GetParameters() is var parameters && parameters.Length == shape.Parameters.Length &&
                        parameters.Zip(shape.Parameters).All(pair => Matches(pair.First, pair.Second)))
                    .Take(2).Count();
                return matches == 1 ? new(instance ? RuntimeType(owner) : null, shape) : null;
            }

            bool Matches(ParameterInfo actual, Node expected)
            {
                if (actual.GetRequiredCustomModifiers().Length != 0 ||
                    actual.GetOptionalCustomModifiers().Length != 0) return false;
                return expected.Kind == NodeKind.Primitive
                    ? actual.ParameterType.IsPrimitive && actual.ParameterType.FullName == expected.Name
                    : ReferenceEquals(actual.ParameterType, VerifiedRuntimeType(expected));
            }
        }

        private ByValueCall? CheckByValueCall(LookupInstruction instruction)
        {
            bool virtualCall = instruction.Name == "callvirt";
            var key = (instruction.Value, virtualCall);
            if (verifiedByValueCalls.TryGetValue(key, out var previous)) return previous;
            var token = MetadataTokens.EntityHandle(instruction.Value);
            var result = token.Kind switch
            {
                HandleKind.MethodDefinition => Inspect(metadata, pe, EvidenceDecoder, (MethodDefinitionHandle)token),
                HandleKind.MemberReference => WithPeerMethod((MemberReferenceHandle)token, Inspect),
                _ => null
            };
            return verifiedByValueCalls[key] = result;

            ByValueCall? Inspect(MetadataReader reader, System.Reflection.PortableExecutable.PEReader image,
                Decoder decoder, MethodDefinitionHandle handle)
            {
                var method = reader.GetMethodDefinition(handle);
                if ((method.Attributes & (MethodAttributes.Abstract | MethodAttributes.PinvokeImpl)) != 0 ||
                    method.ImplAttributes != MethodImplAttributes.IL || method.RelativeVirtualAddress == 0 ||
                    reader.GetString(method.Name) is ".ctor" or ".cctor")
                    return null;
                var owner = method.GetDeclaringType();
                var type = reader.GetTypeDefinition(owner);
                bool instance = (method.Attributes & MethodAttributes.Static) == 0;
                if (type.GetGenericParameters().Count != 0 || virtualCall && (!instance ||
                    (method.Attributes & (MethodAttributes.Virtual | MethodAttributes.Final)) == MethodAttributes.Virtual &&
                    (type.Attributes & TypeAttributes.Sealed) == 0))
                    return null;
                var signature = decoder.Method(method.Signature);
                if (signature.Arity != 0 || signature.Header != (instance ? 0x20 : 0) ||
                    ResolveValueLayout(signature.Return) is null ||
                    signature.Parameters.Any(parameter => ResolveValueLayout(parameter) is null))
                    return null;
                var receiver = instance ? decoder.Type(owner) with { SignatureKind = (byte)SignatureTypeKind.Class } : null;
                if (receiver is not null && !IsInlineReference(receiver) && !IsScopedOwnReceiver(receiver)) return null;
                var body = image.GetMethodBody(method.RelativeVirtualAddress);
                if (body.Size > 1024 || !body.ExceptionRegions.IsEmpty ||
                    DecodeLookupInstructions(body.GetILBytes()!).Any(op =>
                        op.Name is "localloc" or "calli" or "jmp" or "cpblk" or "initblk" or "tail."))
                    return null;
                // The method's own image still undergoes ordinary admission.
                // No destination address is present in its receiver or arguments.
                return new(receiver, signature);
            }
        }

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
            MethodShape caller, TypeDefinitionHandle owner)
        {
            var arguments = (caller.Header & 0x20) == 0 ? caller.Parameters :
                caller.Parameters.Insert(0, EvidenceDecoder.Type(owner) with { SignatureKind = (byte)SignatureTypeKind.Class });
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
                        !IsReadOnlyParameterCopy(i, destination) && !IsValueConstructorCopy(i, destination) && !IsSplitDestination(i, destination)))
                    throw Invalid($"A verified value span cannot escape its local copies at IL_{op.Offset:X4}.");
                if (!spanLocals.TryGetValue(Slot(op, "ldloca"), out var element)) continue;
                if (i + 1 < ops.Count && ops[i + 1].Name == "call" &&
                    verifiedValueSpanLengths.TryGetValue(ops[i + 1].Value, out var lengthType) &&
                    SameStackValue(lengthType, element) && SafeInterior(i, i + 1)) continue;
                int accessor = FindSpanIndexCall(ops, i + 1, localTypes, arguments);
                if (accessor < 0 || accessor + 1 >= ops.Count ||
                    !verifiedValueSpanItems.TryGetValue(ops[accessor].Value, out var itemType) || !SameStackValue(itemType, element))
                    throw Invalid("A verified value span address must be used by its bounded indexer.");
                int end = accessor + 1;
                if (ops[end].Name != "ldobj" || !MatchesStackValue(ops[end].Value, element))
                    end = FindVerifiedValueStore(ops, end, localTypes, arguments, element);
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

            bool IsValueConstructorCopy(int load, Node element)
            {
                if (load + 2 >= ops.Count || !SafeInterior(load, load + 2) ||
                    ops[load + 1].Name != "call" || MetadataTokens.EntityHandle(ops[load + 1].Value) is not
                        { Kind: HandleKind.MemberReference } conversionHandle) return false;
                var conversion = metadata.GetMemberReference((MemberReferenceHandle)conversionHandle);
                var variable = new Node(NodeKind.TypeParameter, "0", "", []);
                var signature = EvidenceDecoder.Method(conversion.Signature);
                return metadata.StringComparer.Equals(conversion.Name, "op_Implicit") &&
                    SpanOf(EvidenceDecoder.Type(conversion.Parent), element, writable: true) &&
                    signature is { Header: 0, Arity: 0, Parameters: [var source] } &&
                    SpanOf(source, variable, writable: true) && SpanOf(signature.Return, variable) &&
                    IsReadonlyValueSpanConstructor(ops[load + 2], element);
            }

            bool IsSplitDestination(int load, Node element)
            {
                if (load + 3 >= ops.Count || !SafeInterior(load, load + 3) || VerifiedRuntimeType(element) != typeof(Range) ||
                    !TryGetInteger(ops[load + 1], out var separator) || separator is < char.MinValue or > char.MaxValue ||
                    !TryGetInteger(ops[load + 2], out _) || ops[load + 3].Name != "call" ||
                    MetadataTokens.EntityHandle(ops[load + 3].Value) is not { Kind: HandleKind.MemberReference } handle) return false;
                var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (VerifiedRuntimeType(EvidenceDecoder.Type(member.Parent)) != typeof(MemoryExtensions) ||
                    !metadata.StringComparer.Equals(member.Name, "Split")) return false;
                var signature = EvidenceDecoder.Method(member.Signature);
                return signature is { Header: 0, Arity: 0, Parameters: [var source, var destination, var character, var options] } &&
                    IsInt(signature.Return) && SpanOf(source, RuntimeType(typeof(char))) && SpanOf(destination, element, writable: true) &&
                    character is { Kind: NodeKind.Primitive, Name: "System.Char" } && VerifiedRuntimeType(options) == typeof(StringSplitOptions);
            }

            bool IsReadOnlyParameterCopy(int load, Node element)
            {
                if (load == 0 || ops[load - 1].Name is not ("ldarga" or "ldarga.s") ||
                    !SafeInterior(load - 1, load + 1)) return false;
                int argument = ops[load - 1].Value - ((caller.Header & 0x20) != 0 ? 1 : 0);
                return (uint)argument < caller.Parameters.Length && SpanOf(caller.Parameters[argument], element) &&
                    IsInlineCopy(ops[load + 1], element, writable: false);
            }

        }

        private bool IsReadonlyValueSpanConstructor(LookupInstruction call, Node element)
        {
            if (call.Name != "newobj" || MetadataTokens.EntityHandle(call.Value) is not { Kind: HandleKind.MethodDefinition } handle) return false;
            var method = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
            if (!metadata.StringComparer.Equals(method.Name, ".ctor") || method.ImplAttributes != MethodImplAttributes.IL ||
                method.RelativeVirtualAddress == 0 || (method.Attributes & (MethodAttributes.Static | MethodAttributes.PinvokeImpl)) != 0 ||
                ResolveValueLayout(EvidenceDecoder.Type(method.GetDeclaringType())) is null) return false;
            var signature = EvidenceDecoder.Method(method.Signature);
            if (signature is not { Header: 0x20, Arity: 0, Parameters: [var parameter] } || !SpanOf(parameter, element)) return false;
            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            if (!body.ExceptionRegions.IsEmpty || body.Size > 2048) return false;
            var ops = DecodeLookupInstructions(body.GetILBytes()!);
            var locals = body.LocalSignature.IsNil ? [] : DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature));
            for (int i = 0; i < ops.Count; i++)
            {
                signatureWork.Charge(0);
                if (Slot(ops[i], "ldarg") == 1 || Slot(ops[i], "starg") == 1) return false;
                if (Slot(ops[i], "ldarga") != 1) continue;
                if (i + 1 < ops.Count && ops[i + 1].Name == "call" &&
                    MetadataTokens.EntityHandle(ops[i + 1].Value) is { Kind: HandleKind.MemberReference } lengthHandle)
                {
                    var length = metadata.GetMemberReference((MemberReferenceHandle)lengthHandle);
                    if (metadata.StringComparer.Equals(length.Name, "get_Length") && SpanOf(EvidenceDecoder.Type(length.Parent), element) &&
                        EvidenceDecoder.Method(length.Signature) is { Header: 0x20, Arity: 0, Parameters: [], Return: var result } && IsInt(result)) continue;
                }
                int index = i;
                // No span or element address is forwarded: the only other use
                // copies a bounds-checked readonly element immediately by value.
                if (!TryReadValueParameter(ops, ref index, locals, signature.Parameters.Insert(0, EvidenceDecoder.Type(method.GetDeclaringType())), out _)) return false;
            }
            return true;
        }

        // An index expression may produce only one Int32 above the receiver.
        // The bound runtime indexer still checks its numerical range.
        private static int FindSpanIndexCall(List<LookupInstruction> ops, int start, ImmutableArray<Node> locals,
            ImmutableArray<Node> arguments)
        {
            int depth = 0;
            for (int i = start; i < ops.Count && i - start < 16; i++)
            {
                var op = ops[i];
                if (op.Name == "call") return depth == 1 ? i : -1;
                if (InlineLoad(op, locals, arguments) is { } item && IsInt(item)) depth++;
                else if (op.Name is "add" or "sub" or "mul" && depth >= 2) depth--;
                else return -1;
            }
            return -1;
        }

        private int FindVerifiedValueStore(List<LookupInstruction> ops, int start, ImmutableArray<Node> locals,
            ImmutableArray<Node> arguments, Node element)
        {
            int end = start;
            if (ConsumeInlineStore(ops, ref end, element, locals, arguments, [])) return end - 1;
            var values = new List<Node>();
            for (int i = start; i < ops.Count && i - start < 64; i++)
            {
                var op = ops[i];
                if (InlineLoad(op, locals, arguments) is { } value &&
                    (ResolveValueLayout(value) is not null || IsInlineReference(value) || IsScopedOwnReceiver(value)))
                    values.Add(value);
                else if (TryReadValueParameter(ops, ref i, locals, arguments, out var indexed))
                    values.Add(indexed);
                else if (op.Name == "ldfld" && values.Count != 0 &&
                    MetadataTokens.EntityHandle(op.Value) is { Kind: HandleKind.FieldDefinition } fieldToken)
                {
                    var field = metadata.GetFieldDefinition((FieldDefinitionHandle)fieldToken);
                    if ((field.Attributes & FieldAttributes.Static) != 0 ||
                        field.GetDeclaringType() != values[^1].DefinitionHandle ||
                        !IsScopedOwnReceiver(values[^1])) return -1;
                    CheckEncodedSignature(field.Signature, SignatureKind.Field);
                    var fieldType = field.DecodeSignature(EvidenceDecoder, null);
                    if (ResolveValueLayout(fieldType) is null && !IsInlineReference(fieldType)) return -1;
                    values[^1] = fieldType;
                }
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
                else if (op.Name is "call" or "callvirt" && CheckByValueCall(op) is { } call &&
                    call.Signature.Parameters.Length + (call.Receiver is null ? 0 : 1) <= values.Count)
                {
                    int first = values.Count - call.Signature.Parameters.Length;
                    if (!call.Signature.Parameters.Zip(values.Skip(first)).All(pair => SameStackValue(pair.Second, pair.First)))
                        return -1;
                    if (call.Receiver is { } receiver && (!(IsInlineReference(values[--first]) || IsScopedOwnReceiver(values[first])) ||
                        !SameStackValue(values[first], receiver))) return -1;
                    values.RemoveRange(first, values.Count - first);
                    values.Add(call.Signature.Return);
                }
                else if (op.Name == "stobj" && values.Count == 1 && SameStackValue(values[0], element) &&
                    MatchesStackValue(op.Value, element))
                    return i;
                else return -1;
            }
            return -1;
        }

        // The destination is below the modeled operand stack. A separate
        // readonly parameter's indexer may contribute a value, never a byref.
        private bool TryReadValueParameter(List<LookupInstruction> ops, ref int index,
            ImmutableArray<Node> locals, ImmutableArray<Node> arguments, out Node value)
        {
            value = null!;
            if (index > ops.Count - 4 || ops[index].Name is not ("ldarga" or "ldarga.s") ||
                (uint)ops[index].Value >= arguments.Length ||
                arguments[ops[index].Value] is not { Kind: NodeKind.Generic, Children: [_, var element] } source ||
                !SpanOf(source, element) || ResolveValueLayout(element) is null ||
                InlineLoad(ops[index + 1], locals, arguments) is not { } idx || !IsInt(idx) ||
                ops[index + 2].Name != "call" ||
                MetadataTokens.EntityHandle(ops[index + 2].Value) is not { Kind: HandleKind.MemberReference } token)
                return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)token);
            if (member.GetKind() != MemberReferenceKind.Method || !SpanOf(EvidenceDecoder.Type(member.Parent), element) ||
                !IsInlineItem(member, EvidenceDecoder.Method(member.Signature), writable: false)) return false;
            var read = ops[index + 3];
            if (InlineAccess(element) is { } scalar ? read.Name != scalar.Load :
                read.Name != "ldobj" || !MatchesStackValue(read.Value, element)) return false;
            value = element;
            index += 3;
            return true;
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
