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
            OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()
                ? RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                : OperatingSystem.IsMacOS()
                    ? RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.X64
                    : (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) &&
                      RuntimeInformation.ProcessArchitecture == Architecture.X64;
        private readonly Dictionary<int, StackValue> verifiedValueSpanConstructors = [];
        private readonly Dictionary<int, Node> verifiedValueSpanItems = [];
        private readonly Dictionary<int, Node> verifiedValueSpanLengths = [];
        private readonly Dictionary<int, Node> verifiedValueSpanClears = [];
        private readonly Dictionary<int, (Node Element, int ArgCount)> verifiedValueSpanSlices = [];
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

        private Dictionary<int, Node> VerifiedSpanLocals(MethodBodyBlock body)
        {
            if (body.LocalSignature.IsNil) return [];
            var sig = metadata.GetStandaloneSignature(body.LocalSignature);
            var nodes = DecodeEvidenceLocals(sig);
            return nodes.Select((node, i) => (node, i))
                .Where(x => x.node.Kind == NodeKind.Generic && x.node.Children.Length == 2 &&
                    VerifiedRuntimeType(x.node.Children[0]) is var spanDef && (spanDef == typeof(Span<>) || spanDef == typeof(ReadOnlySpan<>)) &&
                    (x.node.Children[1].Kind == NodeKind.Generic ? x.node.Children[1].Children[0].SignatureKind : x.node.Children[1].SignatureKind) == (byte)SignatureTypeKind.ValueType &&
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
                var parentNode = EvidenceDecoder.Type(parent);
                if (parentNode.Kind != NodeKind.Generic || parentNode.Children.Length != 2 ||
                    VerifiedRuntimeType(parentNode.Children[0]) is not { } spanDef ||
                    (spanDef != typeof(Span<>) && spanDef != typeof(ReadOnlySpan<>))) continue;
                var elemNode = parentNode.Children[1];
                var elemSigKind = elemNode.Kind == NodeKind.Generic ? elemNode.Children[0].SignatureKind : elemNode.SignatureKind;
                if (elemSigKind != (byte)SignatureTypeKind.ValueType ||
                    ResolveValueLayout(elemNode) is not { } elemLayout) continue;
                var element = new StackValue(elemNode, elemLayout);
                var signature = metadata.GetBlobBytes(m.Signature).AsSpan();
                var token = MetadataTokens.GetToken(h);
                switch (metadata.GetString(m.Name))
                {
                    case ".ctor" when signature.SequenceEqual(new byte[] { 0x20, 2, 1, 0x0f, 1, 8 }):
                        stackSpanWidths.Add(token, element.Layout.Size);
                        verifiedValueSpanConstructors.Add(token, element);
                        break;
                    case "get_Item":
                    {
                        var itemSig = EvidenceDecoder.Method(m.Signature);
                        var retInner = itemSig.Return.Unmodified is { Kind: NodeKind.ByRef, Children: [var r0] } ? r0 : null;
                        if (itemSig.Header == 0x20 && itemSig.Arity == 0 &&
                            itemSig.Parameters.Length == 1 && IsInt(itemSig.Parameters[0]) &&
                            retInner is { Kind: NodeKind.TypeParameter, Name: "0" })
                            verifiedValueSpanItems.Add(token, element.Type);
                        break;
                    }
                    case "get_Length" when signature.SequenceEqual(new byte[] { 0x20, 0, 8 }):
                        verifiedValueSpanLengths.Add(token, element.Type);
                        break;
                    case "Clear" when signature.SequenceEqual(new byte[] { 0x20, 0, 1 }):
                        verifiedValueSpanClears.Add(token, element.Type);
                        break;
                    case "Slice":
                    {
                        var sliceSig = EvidenceDecoder.Method(m.Signature);
                        if (sliceSig.Header == 0x20 && sliceSig.Arity == 0 &&
                            sliceSig.Parameters.Length is 1 or 2 &&
                            sliceSig.Parameters.All(IsInt) &&
                            sliceSig.Return.Kind == NodeKind.Generic && sliceSig.Return.Children.Length == 2 &&
                            VerifiedRuntimeType(sliceSig.Return.Children[0]) == spanDef &&
                            sliceSig.Return.Children[1] is { Kind: NodeKind.TypeParameter, Name: "0" })
                            verifiedValueSpanSlices.Add(token, (element.Type, sliceSig.Parameters.Length));
                        break;
                    }
                }
            }
        }

        private void ProveValueSpanLocalUses(List<LookupInstruction> ops, byte[] ilBytes, ImmutableArray<ExceptionRegion> bodyExceptionRegions,
            ImmutableArray<Shape> locals, HashSet<int> blocks,
            HashSet<int> verifiedConstructors, Dictionary<int, Node> spanLocals, ImmutableArray<Node> localTypes,
            MethodShape caller, TypeDefinitionHandle owner)
        {
            var arguments = (caller.Header & 0x20) == 0 ? caller.Parameters :
                caller.Parameters.Insert(0, EvidenceDecoder.Type(owner) with { SignatureKind = (byte)SignatureTypeKind.Class });
            bool SpanLocal(int index) => spanLocals.ContainsKey(index);
            bool SameLocal(int index, Node expected) =>
                spanLocals.TryGetValue(index, out var actual) && SameStackValue(actual, expected);
            // Map each branch target offset to ALL source instruction offsets that jump to it.
            // Internal forward diamonds whose incoming edges all originate inside (first, last)
            // never allow external control flow to enter a verified span access.
            var incomingEdges = new Dictionary<int, List<int>>();
            var exceptionOffsets = new HashSet<int>();
            foreach (var region in bodyExceptionRegions)
            {
                exceptionOffsets.Add(region.TryOffset);
                exceptionOffsets.Add(region.TryOffset + region.TryLength);
                exceptionOffsets.Add(region.HandlerOffset);
                exceptionOffsets.Add(region.HandlerOffset + region.HandlerLength);
                if (region.Kind == ExceptionRegionKind.Filter) exceptionOffsets.Add(region.FilterOffset);
            }
            for (int idx = 0; idx < ops.Count; idx++)
            {
                var ins = ops[idx];
                if (ins.Operand is System.Reflection.Emit.OperandType.InlineBrTarget or
                    System.Reflection.Emit.OperandType.ShortInlineBrTarget)
                {
                    int dest = ins.End + ins.Value;
                    if (!incomingEdges.TryGetValue(dest, out var list)) incomingEdges[dest] = list = [];
                    list.Add(ins.Offset);
                }
                else if (ins.Operand == System.Reflection.Emit.OperandType.InlineSwitch)
                {
                    // Treat switch targets as non-internal.
                    for (int pos = ins.Offset + 5; pos < ins.End; pos += 4)
                    {
                        int dest = ins.End + System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(ilBytes.AsSpan(pos));
                        if (!incomingEdges.TryGetValue(dest, out var list)) incomingEdges[dest] = list = [];
                        list.Add(-1);
                    }
                }
            }

            bool SafeInterior(int first, int last)
            {
                int startOff = ops[first].Offset;
                int endOff = ops[last].Offset;
                for (int k = first + 1; k <= last; ++k)
                {
                    int off = ops[k].Offset;
                    if (!blocks.Contains(off)) continue;
                    if (exceptionOffsets.Contains(off)) return false;
                    if (!incomingEdges.TryGetValue(off, out var sources) || sources.Count == 0) return false;
                    foreach (int src in sources)
                        if (src < startOff || src >= endOff) return false;
                }
                return true;
            }

            var verifiedSlices = new HashSet<int>();
            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                if (SpanLocal(Slot(op, "stloc")))
                {
                    var expected = spanLocals[Slot(op, "stloc")];
                    if (i == 0 || blocks.Contains(op.Offset) ||
                        (!verifiedConstructors.Contains(ops[i - 1].Offset) &&
                         !verifiedSlices.Contains(ops[i - 1].Offset) &&
                         !SameLocal(Slot(ops[i - 1], "ldloc"), expected) &&
                         !IsFreshArrayConversion(i, expected)))
                        throw Invalid("A verified value span local requires a proven construction or local copy.");
                }
                if (spanLocals.TryGetValue(Slot(op, "ldloc"), out var destination) &&
                    (i + 1 >= ops.Count || !SpanLocal(Slot(ops[i + 1], "stloc")) &&
                        !IsReadOnlyParameterCopy(i, destination) && !IsValueConstructorCopy(i, destination) &&
                        !IsSplitDestination(i, destination) && !IsVerifiedValueSpanConsumerCall(i, destination)))
                    throw Invalid($"A verified value span cannot escape its local copies at IL_{op.Offset:X4}.");
                if (!spanLocals.TryGetValue(Slot(op, "ldloca"), out var element)) continue;
                if (i + 1 < ops.Count && ops[i + 1].Name == "call" &&
                    verifiedValueSpanLengths.TryGetValue(ops[i + 1].Value, out var lengthType) &&
                    SameStackValue(lengthType, element) && SafeInterior(i, i + 1)) continue;
                if (i + 1 < ops.Count && ops[i + 1].Name == "call" &&
                    verifiedValueSpanClears.TryGetValue(ops[i + 1].Value, out var clearType) &&
                    SameStackValue(clearType, element) && SafeInterior(i, i + 1)) continue;
                if (TryFindVerifiedSpanSliceCall(i, element, out int sliceCall))
                {
                    if (sliceCall + 1 < ops.Count && SameLocal(Slot(ops[sliceCall + 1], "stloc"), element) &&
                        SafeInterior(i, sliceCall + 1))
                    {
                        verifiedSlices.Add(ops[sliceCall].Offset);
                        continue;
                    }
                    if (IsVerifiedValueSpanConsumerCall(sliceCall, element))
                        continue;
                }
                int accessor = FindSpanIndexCall(ops, i + 1, localTypes, arguments);
                if (accessor < 0)
                    accessor = FindBranchingSpanIndexCall(ops, i, element, SafeInterior);
                if (accessor < 0 || accessor + 1 >= ops.Count ||
                    !verifiedValueSpanItems.TryGetValue(ops[accessor].Value, out var itemType) || !SameStackValue(itemType, element))
                    throw Invalid("A verified value span address must be used by its bounded indexer.");
                int end = accessor + 1;
                if (ops[end].Name != "ldobj" || !MatchesStackValue(ops[end].Value, element))
                {
                    end = FindVerifiedValueStore(ops, end, localTypes, arguments, element);
                    if (end < 0)
                        end = FindBranchingVerifiedValueStore(ops, accessor + 1, i, element, SafeInterior);
                }
                if (end < 0 || !SafeInterior(i, end))
                    throw Invalid("A verified value span element must be read or written by value.");
            }

            bool TryFindVerifiedSpanSliceCall(int ldlocaIndex, Node element, out int sliceIndex)
            {
                sliceIndex = -1;
                int depth = 0;
                int limit = Math.Min(ops.Count, ldlocaIndex + 16);
                for (int k = ldlocaIndex + 1; k < limit; k++)
                {
                    var cur = ops[k];
                    if (cur.Name == "call" &&
                        verifiedValueSpanSlices.TryGetValue(cur.Value, out var sliceInfo) &&
                        SameStackValue(sliceInfo.Element, element) &&
                        depth == sliceInfo.ArgCount && SafeInterior(ldlocaIndex, k))
                    {
                        sliceIndex = k;
                        return true;
                    }
                    if (cur.Operand is System.Reflection.Emit.OperandType.InlineBrTarget or
                        System.Reflection.Emit.OperandType.ShortInlineBrTarget or
                        System.Reflection.Emit.OperandType.InlineSwitch)
                        return false;
                    if (!TryInstructionStackEffect(cur, out int pop, out int push) || depth < pop)
                        return false;
                    depth = depth - pop + push;
                }
                return false;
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

            bool IsVerifiedValueSpanConsumerCall(int load, Node element)
            {
                // Allow passing a verified Span<T> (directly or via Span<T>.op_Implicit -> ReadOnlySpan<T>)
                // into a same-assembly method proven not to return or escape any byref/ref-struct.
                int pos = load + 1;
                bool writable = true;
                if (pos < ops.Count && ops[pos].Name == "call" &&
                    MetadataTokens.EntityHandle(ops[pos].Value) is { Kind: HandleKind.MemberReference } convHandle)
                {
                    var conv = metadata.GetMemberReference((MemberReferenceHandle)convHandle);
                    var variable = new Node(NodeKind.TypeParameter, "0", "", []);
                    var convSig = EvidenceDecoder.Method(conv.Signature);
                    if (metadata.StringComparer.Equals(conv.Name, "op_Implicit") &&
                        SpanOf(EvidenceDecoder.Type(conv.Parent), element, writable: true) &&
                        convSig is { Header: 0, Arity: 0, Parameters: [var src] } &&
                        SpanOf(src, variable, writable: true) && SpanOf(convSig.Return, variable))
                    {
                        writable = false;
                        pos++;
                    }
                }
                // Walk forward across straight-line argument-loading instructions to the consuming same-assembly call.
                for (int k = pos; k < ops.Count && k - load < 48; k++)
                {
                    var cur = ops[k];
                    if (blocks.Contains(cur.Offset)) return false;
                    if (cur.Operand is System.Reflection.Emit.OperandType.InlineBrTarget or
                        System.Reflection.Emit.OperandType.ShortInlineBrTarget or
                        System.Reflection.Emit.OperandType.InlineSwitch)
                        return false;
                    if (cur.Name is "ret" or "throw" or "rethrow" or "leave" or "leave.s" or "jmp" or "calli" or "tail.")
                        return false;
                    if (cur.Name is "stloc" or "stloc.s" or "stloc.0" or "stloc.1" or "stloc.2" or "stloc.3"
                        or "starg" or "starg.s" or "stfld" or "stsfld" or "stobj" or "stelem" or "stelem.ref")
                        return false;
                    if (cur.Name == "call" &&
                        MetadataTokens.EntityHandle(cur.Value) is { Kind: HandleKind.MethodDefinition } targetHandle)
                    {
                        if (VerifyNonEscapingValueSpanCallee((MethodDefinitionHandle)targetHandle, element, writable, 0))
                            return true;
                        // Could be a helper call computing a subsequent argument (e.g. MissingParts / get_Tables);
                        // only continue if it takes no Span/ReadOnlySpan parameter of this element type.
                        var helperSig = EvidenceDecoder.Method(metadata.GetMethodDefinition((MethodDefinitionHandle)targetHandle).Signature);
                        if (helperSig.Parameters.Any(p => SpanOf(p, element, writable: true) || SpanOf(p, element, writable: false)))
                            return false;
                    }
                }
                return false;
            }

        }

        private readonly Dictionary<(MethodDefinitionHandle, string, bool), bool> verifiedNonEscapingSpanCallees = [];

        private bool VerifyNonEscapingValueSpanCallee(MethodDefinitionHandle handle, Node element, bool writable, int depth)
        {
            if (depth > 4) return false;
            var key = (handle, element.Assembly + "/" + element.Name, writable);
            if (verifiedNonEscapingSpanCallees.TryGetValue(key, out var cached)) return cached;

            var method = metadata.GetMethodDefinition(handle);
            if ((method.Attributes & (MethodAttributes.Abstract | MethodAttributes.PinvokeImpl)) != 0 ||
                method.ImplAttributes != MethodImplAttributes.IL || method.RelativeVirtualAddress == 0)
                return verifiedNonEscapingSpanCallees[key] = false;
            var sig = EvidenceDecoder.Method(method.Signature);
            if (sig.Arity != 0) return verifiedNonEscapingSpanCallees[key] = false;

            // The callee must not return a byref or any ref-struct (Span/ReadOnlySpan),
            // nor accept any byref parameter of a ref-struct type (out/ref Span).
            if (IsByRefOrSpanLike(sig.Return)) return verifiedNonEscapingSpanCallees[key] = false;
            var spanArgSlots = new HashSet<int>();
            int argOffset = (sig.Header & 0x20) != 0 ? 1 : 0;
            for (int p = 0; p < sig.Parameters.Length; p++)
            {
                var param = sig.Parameters[p];
                if (param.Kind == NodeKind.ByRef && param.Children.Length == 1 && IsByRefOrSpanLike(param.Children[0]))
                    return verifiedNonEscapingSpanCallees[key] = false;
                if (SpanOf(param, element, writable: writable))
                    spanArgSlots.Add(p + argOffset);
            }
            if (spanArgSlots.Count == 0) return verifiedNonEscapingSpanCallees[key] = false;

            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            if (body.Size > 8192) return verifiedNonEscapingSpanCallees[key] = false;
            var il = body.GetILBytes()!;
            signatureWork.Charge(il.Length);
            var ops = DecodeLookupInstructions(il);
            // Optimistically mark true while recursing to break mutual recursion cleanly, then verify body.
            verifiedNonEscapingSpanCallees[key] = true;
            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                if (op.Name is "calli" or "jmp" or "cpblk" or "initblk" or "tail.")
                    return verifiedNonEscapingSpanCallees[key] = false;
                if (spanArgSlots.Contains(Slot(op, "starg")))
                    return verifiedNonEscapingSpanCallees[key] = false;
                if (spanArgSlots.Contains(Slot(op, "ldarg")))
                {
                    // Only allow forwarding the Span parameter to op_Implicit or another verified non-escaping same-assembly callee.
                    bool ok = false;
                    int scanStart = i + 1;
                    bool nextWritable = writable;
                    if (scanStart < ops.Count && ops[scanStart].Name == "call" &&
                        MetadataTokens.EntityHandle(ops[scanStart].Value) is { Kind: HandleKind.MemberReference } ch)
                    {
                        var cm = metadata.GetMemberReference((MemberReferenceHandle)ch);
                        if (metadata.StringComparer.Equals(cm.Name, "op_Implicit") &&
                            SpanOf(EvidenceDecoder.Type(cm.Parent), element, writable: true))
                        {
                            nextWritable = false;
                            scanStart++;
                        }
                    }
                    for (int k = scanStart; k < ops.Count && k - i < 32; k++)
                    {
                        var cur = ops[k];
                        if (cur.Name is "ret" or "throw" or "stfld" or "stsfld" or "stloc" or "stloc.s" or "stloc.0" or "stloc.1" or "stloc.2" or "stloc.3")
                            break;
                        if (cur.Name == "call" &&
                            MetadataTokens.EntityHandle(cur.Value) is { Kind: HandleKind.MethodDefinition } nextHandle)
                        {
                            if (VerifyNonEscapingValueSpanCallee((MethodDefinitionHandle)nextHandle, element, nextWritable, depth + 1))
                            {
                                ok = true;
                                break;
                            }
                        }
                    }
                    if (!ok) return verifiedNonEscapingSpanCallees[key] = false;
                }
            }
            return true;
        }

        private bool IsByRefOrSpanLike(Node node)
        {
            if (node.Kind == NodeKind.ByRef) return true;
            if (node is { Kind: NodeKind.Generic, Children: [var root, ..] })
            {
                var rt = VerifiedRuntimeType(root);
                if (rt is not null && rt.IsByRefLike) return true;
            }
            if (node.Kind == NodeKind.Named)
            {
                var rt = VerifiedRuntimeType(node);
                if (rt is not null && rt.IsByRefLike) return true;
                if (!node.DefinitionHandle.IsNil)
                {
                    var td = metadata.GetTypeDefinition(node.DefinitionHandle);
                    foreach (var ah in td.GetCustomAttributes())
                    {
                        var attr = metadata.GetCustomAttribute(ah);
                        if (attr.Constructor.Kind == HandleKind.MemberReference &&
                            IsRuntimeType(metadata.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent,
                                typeof(IsByRefLikeAttribute)))
                            return true;
                    }
                }
            }
            return false;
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
        // Verifies a bounded, forward-only index expression (including ternary `?:`) sitting
        // strictly above the Span<T>& receiver on the operand stack until `call Span<T>::get_Item`.
        private int FindBranchingSpanIndexCall(List<LookupInstruction> ops, int ldlocaIndex, Node element,
            Func<int, int, bool> safeInterior)
        {
            for (int callIdx = ldlocaIndex + 1; callIdx < ops.Count && callIdx - ldlocaIndex <= 48; callIdx++)
            {
                if (ops[callIdx].Name != "call" ||
                    !verifiedValueSpanItems.TryGetValue(ops[callIdx].Value, out var itemType) ||
                    !SameStackValue(itemType, element))
                    continue;
                if (safeInterior(ldlocaIndex, callIdx) && VerifyForwardValueRegion(ops, ldlocaIndex + 1, callIdx, expectedFinalDepth: 1))
                    return callIdx;
                return -1;
            }
            return -1;
        }

        // Verifies a bounded, forward-only value expression (including ternary `?:`) sitting
        // strictly above the `ref T` destination from `get_Item` until `stobj <element>`,
        // OR an instance by-value struct method call (e.g. `rects[i].IntersectsWith(other)`),
        // OR a direct field read (`ldfld`) on `element`.
        private int FindBranchingVerifiedValueStore(List<LookupInstruction> ops, int start, int ldlocaIndex,
            Node element, Func<int, int, bool> safeInterior)
        {
            if (start < ops.Count && ops[start].Name == "ldfld" &&
                TryReadElementField(metadata, EvidenceDecoder, element, MetadataTokens.EntityHandle(ops[start].Value), out _))
                return start;

            for (int endIdx = start; endIdx < ops.Count && endIdx - start <= 128; endIdx++)
            {
                var cur = ops[endIdx];
                if (cur.Name == "stobj" && MatchesStackValue(cur.Value, element))
                {
                    if (safeInterior(ldlocaIndex, endIdx) && VerifyForwardValueRegion(ops, start, endIdx, expectedFinalDepth: 1))
                        return endIdx;
                    return -1;
                }
                if (cur.Name == "call" &&
                    (CheckRuntimeValueCall(cur) ?? CheckByValueCall(cur)) is { Receiver: { } recv, Signature: var sig } &&
                    SameStackValue(recv, element) &&
                    safeInterior(ldlocaIndex, endIdx) &&
                    VerifyForwardValueRegion(ops, start, endIdx, expectedFinalDepth: sig.Parameters.Length))
                    return endIdx;
            }
            return -1;
        }

        // Proves via exact forward stack-depth simulation that instructions in [start, end)
        // never pop below depth 0 (so the Span& / element-ref underneath is untouched),
        // never jump backward or outside (start, end], never perform indirect/escape stores,
        // and arrive at `end` with exact operand stack depth `expectedFinalDepth`.
        private bool VerifyForwardValueRegion(List<LookupInstruction> ops, int start, int end, int expectedFinalDepth)
        {
            var offsetToIndex = new Dictionary<int, int>(end - start + 1);
            for (int k = start; k <= end; k++) offsetToIndex[ops[k].Offset] = k;

            var depths = new int[end - start + 1];
            Array.Fill(depths, -1);
            depths[0] = 0;

            for (int k = start; k < end; k++)
            {
                int d = depths[k - start];
                if (d < 0) return false;
                var op = ops[k];
                if (op.Name is "ret" or "throw" or "rethrow" or "leave" or "leave.s" or "endfinally" or "endfilter"
                    or "jmp" or "calli" or "tail." or "localloc" or "cpblk" or "initblk"
                    or "stobj" or "stfld" or "stsfld" or "stelem" or "stelem.ref"
                    or "stelem.i1" or "stelem.i2" or "stelem.i4" or "stelem.i8" or "stelem.r4" or "stelem.r8" or "stelem.i"
                    || op.Name.StartsWith("stind.", StringComparison.Ordinal))
                    return false;

                if (!TryInstructionStackEffect(op, out int pop, out int push)) return false;
                if (d < pop) return false; // Would consume the Span& or element-ref underneath!
                int nextD = d - pop + push;
                if (nextD < 0 || nextD > 64) return false;

                if (op.Operand is System.Reflection.Emit.OperandType.InlineBrTarget or
                    System.Reflection.Emit.OperandType.ShortInlineBrTarget)
                {
                    int targetOff = op.End + op.Value;
                    if (!offsetToIndex.TryGetValue(targetOff, out int targetIdx) || targetIdx <= k)
                        return false; // Backward or escaping branch
                    if (depths[targetIdx - start] >= 0 && depths[targetIdx - start] != nextD)
                        return false;
                    depths[targetIdx - start] = nextD;
                    if (op.Name is "br" or "br.s") continue; // Unconditional branch does not fall through
                }
                else if (op.Operand == System.Reflection.Emit.OperandType.InlineSwitch)
                {
                    return false;
                }

                int fallIdx = k + 1 - start;
                if (depths[fallIdx] >= 0 && depths[fallIdx] != nextD)
                    return false;
                depths[fallIdx] = nextD;
            }
            return depths[end - start] == expectedFinalDepth;
        }

        private bool TryInstructionStackEffect(LookupInstruction op, out int pop, out int push)
        {
            pop = 0; push = 0;
            switch (op.Name)
            {
                case "nop" or "br" or "br.s": return true;
                case "dup": pop = 1; push = 2; return true;
                case "pop": pop = 1; push = 0; return true;
                case "ldnull" or "ldstr" or "ldc.i4" or "ldc.i4.s" or "ldc.i4.m1"
                    or "ldc.i4.0" or "ldc.i4.1" or "ldc.i4.2" or "ldc.i4.3" or "ldc.i4.4"
                    or "ldc.i4.5" or "ldc.i4.6" or "ldc.i4.7" or "ldc.i4.8"
                    or "ldc.i8" or "ldc.r4" or "ldc.r8"
                    or "ldarg.0" or "ldarg.1" or "ldarg.2" or "ldarg.3" or "ldarg.s" or "ldarg"
                    or "ldarga.s" or "ldarga"
                    or "ldloc.0" or "ldloc.1" or "ldloc.2" or "ldloc.3" or "ldloc.s" or "ldloc"
                    or "ldloca.s" or "ldloca"
                    or "ldsfld" or "ldsflda" or "ldtoken" or "sizeof":
                    pop = 0; push = 1; return true;
                case "stloc.0" or "stloc.1" or "stloc.2" or "stloc.3" or "stloc.s" or "stloc"
                    or "brtrue" or "brtrue.s" or "brfalse" or "brfalse.s":
                    pop = 1; push = 0; return true;
                case "beq" or "beq.s" or "bne.un" or "bne.un.s"
                    or "bge" or "bge.s" or "bge.un" or "bge.un.s"
                    or "bgt" or "bgt.s" or "bgt.un" or "bgt.un.s"
                    or "ble" or "ble.s" or "ble.un" or "ble.un.s"
                    or "blt" or "blt.s" or "blt.un" or "blt.un.s":
                    pop = 2; push = 0; return true;
                case "neg" or "not" or "ldlen" or "ldfld" or "ldflda" or "ldobj" or "box" or "unbox.any"
                    or "castclass" or "isinst"
                    or "conv.i1" or "conv.u1" or "conv.i2" or "conv.u2" or "conv.i4" or "conv.u4"
                    or "conv.i8" or "conv.u8" or "conv.r4" or "conv.r8" or "conv.r.un" or "conv.i" or "conv.u"
                    or "conv.ovf.i4" or "conv.ovf.i4.un" or "conv.ovf.i8" or "conv.ovf.u4" or "conv.ovf.u8"
                    or "ldind.i1" or "ldind.u1" or "ldind.i2" or "ldind.u2" or "ldind.i4" or "ldind.u4"
                    or "ldind.i8" or "ldind.r4" or "ldind.r8" or "ldind.ref" or "ldind.i":
                    pop = 1; push = 1; return true;
                case "add" or "add.ovf" or "add.ovf.un" or "sub" or "sub.ovf" or "sub.ovf.un"
                    or "mul" or "mul.ovf" or "mul.ovf.un" or "div" or "div.un" or "rem" or "rem.un"
                    or "and" or "or" or "xor" or "shl" or "shr" or "shr.un"
                    or "ceq" or "cgt" or "cgt.un" or "clt" or "clt.un"
                    or "ldelem" or "ldelem.ref" or "ldelem.i1" or "ldelem.u1" or "ldelem.i2" or "ldelem.u2"
                    or "ldelem.i4" or "ldelem.u4" or "ldelem.i8" or "ldelem.r4" or "ldelem.r8" or "ldelem.i"
                    or "ldelema":
                    pop = 2; push = 1; return true;
                case "call" or "callvirt" or "newobj":
                {
                    var handle = MetadataTokens.EntityHandle(op.Value);
                    MethodShape sig;
                    if (handle.Kind == HandleKind.MethodDefinition)
                        sig = EvidenceDecoder.Method(metadata.GetMethodDefinition((MethodDefinitionHandle)handle).Signature);
                    else if (handle.Kind == HandleKind.MemberReference)
                        sig = EvidenceDecoder.Method(metadata.GetMemberReference((MemberReferenceHandle)handle).Signature);
                    else if (handle.Kind == HandleKind.MethodSpecification)
                    {
                        var ms = metadata.GetMethodSpecification((MethodSpecificationHandle)handle);
                        sig = ms.Method.Kind == HandleKind.MethodDefinition
                            ? EvidenceDecoder.Method(metadata.GetMethodDefinition((MethodDefinitionHandle)ms.Method).Signature)
                            : EvidenceDecoder.Method(metadata.GetMemberReference((MemberReferenceHandle)ms.Method).Signature);
                    }
                    else return false;
                    if (op.Name == "newobj")
                    {
                        pop = sig.Parameters.Length;
                        push = 1;
                    }
                    else
                    {
                        pop = sig.Parameters.Length + ((sig.Header & 0x20) != 0 ? 1 : 0);
                        push = sig.Return is { Kind: NodeKind.Primitive, Name: "System.Void" } ? 0 : 1;
                    }
                    return true;
                }
                default:
                    return false;
            }
        }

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
                else if (op.Name is "add" or "sub" or "mul" or "div" or "rem" or "and" or "or" or "xor" or "shl" or "shr" or "shr.un" &&
                    values.Count >= 2 && values[^1].Kind == NodeKind.Primitive && values[^1].Same(values[^2]))
                    values.RemoveAt(values.Count - 1);
                else if (op.Name == "neg" && values.Count >= 1 && values[^1].Kind == NodeKind.Primitive)
                    continue;
                else if (op.Name is "conv.i1" or "conv.u1" or "conv.i2" or "conv.u2" or "conv.i4" or "conv.u4"
                    or "conv.i8" or "conv.u8" or "conv.r4" or "conv.r8" &&
                    values.Count >= 1 && values[^1].Kind == NodeKind.Primitive)
                    values[^1] = RuntimeType(op.Name switch
                    {
                        "conv.i8" or "conv.u8" => typeof(long),
                        "conv.r4" => typeof(float),
                        "conv.r8" => typeof(double),
                        _ => typeof(int)
                    });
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
            if (value.Type.Kind == NodeKind.Generic)
                signature = signature.Substitute(value.Type.Children.RemoveAt(0));
            type = value.Type;
            return signature.Header == 0x20 && signature.Arity == 0 && signature.Return.Name == "System.Void" &&
                signature.Parameters.All(parameter => ResolveValueLayout(parameter) is not null);
        }

        private bool TryValueStackWrites(List<LookupInstruction> ops, int start, int count, StackValue element,
            HashSet<int> blocks, ImmutableArray<Node> localTypes, ImmutableArray<Node> arguments, out int end)
        {
            end = start;
            if (count <= 0 || count > 64) return false;
            int cursor = start;
            for (int slot = 0; slot < count; slot++)
            {
                if (cursor >= ops.Count || blocks.Contains(ops[cursor].Offset) || ops[cursor].Name != "dup")
                    return false;
                cursor++;
                if (slot == 1)
                {
                    if (cursor + 1 >= ops.Count || blocks.Contains(ops[cursor].Offset) || blocks.Contains(ops[cursor + 1].Offset) ||
                        ops[cursor].Name != "sizeof" || !MatchesStackValue(ops[cursor].Value, element.Type) ||
                        ops[cursor + 1].Name != "add")
                        return false;
                    cursor += 2;
                }
                else if (slot >= 2)
                {
                    if (cursor + 4 >= ops.Count ||
                        Enumerable.Range(cursor, 5).Any(k => blocks.Contains(ops[k].Offset)) ||
                        !TryGetInteger(ops[cursor], out int idx) || idx != slot ||
                        ops[cursor + 1].Name != "conv.i" ||
                        ops[cursor + 2].Name != "sizeof" || !MatchesStackValue(ops[cursor + 2].Value, element.Type) ||
                        ops[cursor + 3].Name != "mul" || ops[cursor + 4].Name != "add")
                        return false;
                    cursor += 5;
                }
                // Consume a straight-line value expression producing +1 value ending at stobj <element>.
                int depth = 0;
                int limit = Math.Min(ops.Count, cursor + 64);
                bool stored = false;
                while (cursor < limit)
                {
                    var ins = ops[cursor];
                    if (blocks.Contains(ins.Offset)) return false;
                    if (ins.Name == "stobj" && MatchesStackValue(ins.Value, element.Type) && depth == 1)
                    {
                        cursor++;
                        stored = true;
                        break;
                    }
                    // Allow only safe value-producing straight-line ops (no branches, no raw indirects, no escaped refs).
                    if (ins.Operand is System.Reflection.Emit.OperandType.InlineBrTarget or
                        System.Reflection.Emit.OperandType.ShortInlineBrTarget or
                        System.Reflection.Emit.OperandType.InlineSwitch)
                        return false;
                    if (ins.Name is "localloc" or "calli" or "jmp" or "cpblk" or "initblk" or "tail." or "ret" or "throw" or "rethrow")
                        return false;
                    if (ins.Name is "ldarga" or "ldarga.s" or "ldloca" or "ldloca.s")
                    {
                        // Only permitted when immediately consumed by a verified runtime/owned by-value instance call.
                        if (cursor + 1 >= limit) return false;
                        var next = ops[cursor + 1];
                        if (next.Name != "call" ||
                            (CheckRuntimeValueCall(next) is not { Receiver: not null } &&
                             CheckByValueCall(next) is not { Receiver: not null }))
                            return false;
                        // Receiver must match the arg/local type (a verified value type).
                        Node? srcType = ins.Name.StartsWith("ldarga", StringComparison.Ordinal)
                            ? ((uint)ins.Value < arguments.Length ? arguments[ins.Value] : null)
                            : ((uint)Slot(ins, "ldloca") < localTypes.Length ? localTypes[Slot(ins, "ldloca")] : null);
                        if (srcType is null || ResolveValueLayout(srcType) is null) return false;
                        var rv = CheckRuntimeValueCall(next) ?? CheckByValueCall(next)!;
                        if (!SameStackValue(srcType, rv.Receiver!) || rv.Signature.Parameters.Length != 0) return false;
                        depth += 1; // ldarga (+1) + 0-arg instance call (pops receiver, pushes return: 0) => net +1
                        cursor += 2;
                        continue;
                    }
                    if (!TryInstructionStackEffect(ins, out int pop, out int push) || depth < pop) return false;
                    if (ins.Name == "call" && CheckRuntimeValueCall(ins) is null && CheckByValueCall(ins) is null)
                        return false;
                    if (ins.Name == "newobj" && !TryVerifiedValueConstructor(ins.Value, out _, out _))
                        return false;
                    if (ins.Name is "callvirt" or "stloc" or "stloc.s" or "stloc.0" or "stloc.1" or "stloc.2" or "stloc.3" or
                        "starg" or "starg.s" or "stfld" or "stsfld" or "stelem" or "stelem.ref" or "stelem.i4" or "stelem.r4" or "stelem.r8" or
                        "stind.i1" or "stind.i2" or "stind.i4" or "stind.i8" or "stind.r4" or "stind.r8" or "stind.ref" or "stobj")
                        return false;
                    depth = depth - pop + push;
                    cursor++;
                }
                if (!stored) return false;
            }
            end = cursor;
            return true;
        }
    }
}
