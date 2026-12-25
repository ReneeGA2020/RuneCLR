using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly HashSet<int> floatSpanConstructors = [];
        private readonly Dictionary<int, int> stackSpanWidths = [];
        private readonly HashSet<string> authorStackTypes = new(StringComparer.Ordinal);

        private static int ElementWidth(SignatureTypeCode code) => code switch
        {
            SignatureTypeCode.Byte or SignatureTypeCode.SByte or SignatureTypeCode.Boolean => 1,
            SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 or SignatureTypeCode.Char => 2,
            SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 or SignatureTypeCode.Single => 4,
            SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 or SignatureTypeCode.Double => 8,
            _ => 0
        };

        // A proof covers instructions, never the entire MemberRef. The only
        // consumer of the fresh pointer is an exact Span constructor, possibly
        // preceded by bounded writes to duplicates of that same pointer.
        private HashSet<int> ProveStackSpans(byte[] bytes, HashSet<int> targets, ImmutableArray<ExceptionRegion> regions,
            ImmutableArray<Shape> locals, MethodDefinitionHandle caller)
        {
            const int maxBytesPerInvocation = 4096;
            var method = metadata.GetMethodDefinition(caller);
            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            var signature = DecodeMethod(method.Signature);
            if (!body.LocalVariablesInitialized || authorStackTypes.Contains(signature.ReturnType.Name) ||
                signature.ReturnType.IsByRef || signature.ReturnType.Name is "System.Span`1" or "System.ReadOnlySpan`1")
                throw Invalid("Unsupported localloc lifetime or uninitialized frame.");
            bool hasByRefParameters = signature.ParameterTypes.Any(p => p.IsByRef);
            var verifiedConstructors = new HashSet<int>();
            Dictionary<int, TrustedDelegateProvider.Node>? spanLocals = null;
            var proof = new HashSet<int>();
            var instructions = DecodeLookupInstructions(bytes);
            var remaining = maxBytesPerInvocation;
            var blocks = new HashSet<int>(targets);
            var loops = new List<(int Start, int End)>();
            foreach (var op in instructions)
            {
                void Edge(int to)
                {
                    if (to <= op.Offset) loops.Add((to, op.Offset));
                }
                if (op.Operand is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget)
                    Edge(op.End + op.Value);
                if (op.Operand == OperandType.InlineSwitch)
                    for (var pos = op.Offset + 5; pos < op.End; pos += 4)
                        Edge(op.End + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos)));
            }
            foreach (var region in regions)
            {
                blocks.Add(region.TryOffset);
                blocks.Add(region.TryOffset + region.TryLength);
                blocks.Add(region.HandlerOffset);
                blocks.Add(region.HandlerOffset + region.HandlerLength);
                if (region.Kind == ExceptionRegionKind.Filter) blocks.Add(region.FilterOffset);
            }
            for (int i = 0; i < instructions.Count; i++)
            {
                var op = instructions[i];
                if (op.Name != "localloc") continue;
                if (verifiedValueSpanConstructors.Count != 0 && i >= 4 && instructions[i - 2].Name == "sizeof" &&
                    instructions[i - 1].Name == "mul.ovf.un" && DescribeStackValue(instructions[i - 2].Value) is { } element)
                {
                    if (hasByRefParameters && !HasVerifiedValueOutputs(method))
                        throw Invalid("Unsupported localloc lifetime or uninitialized frame.");
                    if (!regions.IsEmpty || loops.Any(l => l.Start <= op.Offset && op.Offset <= l.End))
                        throw Invalid("Repeated or handler localloc is unsupported.");
                    if (instructions[i - 3].Name != "conv.u" || i + 3 >= instructions.Count ||
                        instructions[i + 2].Name != "newobj" ||
                        (!verifiedValueSpanConstructors.TryGetValue(instructions[i + 2].Value, out var destination) ||
                         !SameStackValue(destination.Type, element.Type)) ||
                        instructions[i + 3].Name is not ("stloc" or "stloc.s" or "stloc.0" or "stloc.1" or "stloc.2" or "stloc.3"))
                        throw Invalid("Unproven verified value stack span construction.");
                    int firstChecked = i - 4;
                    bool fixedExtent = TryGetInteger(instructions[firstChecked], out int size);
                    if (fixedExtent
                        ? !TryGetInteger(instructions[i + 1], out int verifiedLength) || verifiedLength != size
                        : !TryBoundValueSpanLength(instructions, i, blocks, locals, EvidenceDecoder.Method(method.Signature),
                            out size, out firstChecked) && !TryReadonlyLength(instructions, i, blocks, locals, caller, out size, out firstChecked) &&
                            !TryPrivateSpanLength(instructions, i, blocks, locals, caller, out size, out firstChecked))
                        throw Invalid("Unproven verified value stack span length.");
                    if (size < 0 || size > remaining / element.Layout.Size)
                        throw Invalid("Stack allocation exceeds the method byte budget.");
                    int local = Slot(instructions[i + 3], "stloc");
                    spanLocals ??= VerifiedSpanLocals(body);
                    if (!spanLocals.TryGetValue(local, out var localType) || !SameStackValue(localType, element.Type))
                        throw Invalid("A verified value stack span requires an exact local destination.");
                    for (int k = firstChecked + 1; k <= i + 3; k++)
                        if (blocks.Contains(instructions[k].Offset))
                            throw Invalid("Control flow enters a verified stack span construction.");
                    int charged = AlignValue(size * element.Layout.Size, StackAllocationAlignment);
                    if (charged > remaining) throw Invalid("Stack allocation exceeds the method byte budget.");
                    remaining -= charged;
                    proof.Add(op.Offset);
                    proof.Add(instructions[i + 2].Offset);
                    verifiedConstructors.Add(instructions[i + 2].Offset);
                    i += 2;
                    continue;
                }
                if (hasByRefParameters)
                    throw Invalid("Unsupported localloc lifetime or uninitialized frame.");
                if (loops.Any(l => l.Start <= op.Offset && op.Offset <= l.End) ||
                    regions.Any(r => op.Offset >= (r.Kind == ExceptionRegionKind.Filter ? r.FilterOffset : r.HandlerOffset)
                        && op.Offset < r.HandlerOffset + r.HandlerLength))
                    throw Invalid("Repeated or handler localloc is unsupported.");

                var first = i - 2;
                var scale = 1;
                if (i >= 4 && instructions[i - 1].Name == "mul.ovf.un" &&
                    TryGetInteger(instructions[i - 2], out scale) && scale is 2 or 4 or 8)
                    first -= 2;
                if (first < 0 || instructions[first + 1].Name != "conv.u")
                    throw Invalid("Unproven localloc extent.");
                var count = instructions[first];
                var constant = TryGetInteger(count, out var max);
                var slot = Slot(count, "ldloc");
                if (!constant)
                {
                    // Roslyn materializes a length once and reloads the same
                    // int32 local for the allocation and element count.
                    if (slot < 0 || slot >= locals.Length || locals[slot].SignatureName != "System.Int32" ||
                        first < 2 || Slot(instructions[first - 1], "stloc") != slot)
                        throw Invalid("Unbounded localloc length.");
                    first -= 2;
                    if (instructions[first].Name == "conv.u1") max = byte.MaxValue;
                    else if (instructions[first].Name == "and" && first > 0 &&
                        TryGetInteger(instructions[first - 1], out max)) first--;
                    else if (first >= 3 && instructions[first - 1].Name is "bgt.un" or "bgt.un.s" or "bge.un" or "bge.un.s"
                        && TryGetInteger(instructions[first - 2], out max)
                        && SameIntLoad(instructions[first - 3], instructions[first], locals, signature))
                    {
                        // Unsigned comparison excludes negative lengths. The checked value
                        // is immediately reloaded on fall-through. No branch, switch or
                        // exception boundary may skip the check or enter that reload.
                        if (instructions[first - 1].Name.StartsWith("bge", StringComparison.Ordinal))
                            max = max > 0 ? max - 1 : -1;
                        first -= 3;
                    }
                    else if (!TryGetInteger(instructions[first], out max)) throw Invalid("Unbounded localloc length.");
                }
                if (max < 0 || max > remaining / scale) throw Invalid("Stack allocation exceeds the method byte budget.");
                var extent = max * scale;
                remaining -= extent;
                int next = i + 1;
                if (constant && !TryFloatStackWrites(instructions, ref next, extent, body, method))
                    CheckStackWrites(instructions, ref next, extent, proof, body);
                if (next + 1 >= instructions.Count || instructions[next + 1].Name != "newobj" ||
                    !stackSpanWidths.TryGetValue(instructions[next + 1].Value, out var width) ||
                    (constant ? !TryGetInteger(instructions[next], out int length) || length < 0 ||
                        length > extent / width || length * width != extent
                        : width != scale || Slot(instructions[next], "ldloc") != slot))
                    throw Invalid("localloc requires matching byte extent and Span element count.");
                for (int k = first + 1; k <= next + 1; k++)
                    if (blocks.Contains(instructions[k].Offset))
                        throw Invalid("Control flow enters a stack span construction.");
                proof.Add(op.Offset);
                proof.Add(instructions[next + 1].Offset);
                i = next + 1;
            }
            if (verifiedConstructors.Count != 0)
                ProveValueSpanLocalUses(instructions, locals, blocks, verifiedConstructors, spanLocals!,
                    DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature)),
                    EvidenceDecoder.Method(method.Signature), method.GetDeclaringType());
            return proof;
        }

        private static bool SameIntLoad(LookupInstruction left, LookupInstruction right,
            ImmutableArray<Shape> locals, MethodSignature<Shape> method)
        {
            var index = Slot(left, "ldloc");
            if (index >= 0)
                return index < locals.Length && index == Slot(right, "ldloc") && locals[index].SignatureName == "System.Int32";
            index = Slot(left, "ldarg");
            if (index < 0 || index != Slot(right, "ldarg")) return false;
            if (method.Header.IsInstance) index--;
            return index >= 0 && index < method.ParameterTypes.Length &&
                method.ParameterTypes[index].SignatureName == "System.Int32";
        }

        private static int Slot(LookupInstruction op, string operation)
        {
            if (op.Name == operation || op.Name == operation + ".s") return op.Value;
            if (op.Name.Length == operation.Length + 2 && op.Name.StartsWith(operation + ".", StringComparison.Ordinal)
                && op.Name[^1] is >= '0' and <= '3') return op.Name[^1] - '0';
            return -1;
        }

        // Roslyn emits one dup per element, with no displacement for the first,
        // a byte displacement for the second and a scaled index thereafter.
        // Model only the RHS above the destination. The enclosing proof checks
        // the budget, constructor length and every branch and EH boundary.
        private bool TryFloatStackWrites(List<LookupInstruction> ops, ref int next, int extent,
            MethodBodyBlock body, MethodDefinition method)
        {
            int i = next;
            if (floatSpanConstructors.Count == 0 || extent == 0 || extent % sizeof(float) != 0 || i >= ops.Count || ops[i].Name != "dup") return false;
            var locals = body.LocalSignature.IsNil ? ImmutableArray<Node>.Empty :
                DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature));
            var arguments = EvidenceDecoder.Method(method.Signature).Parameters;
            if ((method.Attributes & System.Reflection.MethodAttributes.Static) == 0)
                arguments = arguments.Insert(0, EvidenceDecoder.Type(method.GetDeclaringType()));
            var element = RuntimeType(typeof(float));
            for (int index = 0; index < extent / sizeof(float); index++)
            {
                if (i >= ops.Count || ops[i++].Name != "dup") return false;
                if (index >= 2 && (i + 1 >= ops.Count || !TryGetInteger(ops[i++], out int slot) ||
                    slot != index || ops[i++].Name != "conv.i")) return false;
                if (index > 0 && (i + 2 >= ops.Count || !TryGetInteger(ops[i++], out int width) ||
                    width != sizeof(float) || index >= 2 && ops[i++].Name != "mul" || ops[i++].Name != "add")) return false;
                int end = i;
                while (end < ops.Count && ops[end].Name != "stind.r4")
                {
                    var op = ops[end++];
                    if (op.Name is not ("ldc.r4" or "add" or "sub" or "mul" or "div" or "conv.r4" or
                        "call" or "callvirt" or "ldloca" or "ldloca.s" or "ldarga" or "ldarga.s") &&
                        !TryGetInteger(op, out _) && Slot(op, "ldloc") < 0 && Slot(op, "ldarg") < 0) return false;
                }
                if (end == ops.Count || !ConsumeInlineStore(ops, ref i, element, locals, arguments, []) || i != end + 1)
                    return false;
            }
            if (i + 1 >= ops.Count || !floatSpanConstructors.Contains(ops[i + 1].Value)) return false;
            next = i;
            return true;
        }

        private void CheckStackWrites(List<LookupInstruction> ops, ref int next, int extent,
            HashSet<int> proof, MethodBodyBlock body)
        {
            while (next < ops.Count && ops[next].Name == "dup")
            {
                int start = ++next;
                if (TryStackSpanDataCopy(ops, start, extent, body, out int copy))
                {
                    proof.Add(ops[copy].Offset);
                    next = copy + 1;
                    continue;
                }
                if (start + 2 < ops.Count && TryGetInteger(ops[start + 1], out int size) && size >= 0 && size <= extent)
                {
                    var end = start + 2;
                    if (ops[start].Name == "ldsflda")
                    {
                        var handle = MetadataTokens.EntityHandle(ops[start].Value);
                        if (ops[end].Name == "unaligned." && ops[end].Value == 1) end++;
                        if (end >= ops.Count || ops[end].Name != "cpblk" || handle.Kind != HandleKind.FieldDefinition ||
                            size > CompilerDataSize((FieldDefinitionHandle)handle))
                            throw Invalid("Stack initializer must copy bounded owned data.");
                    }
                    else if (!TryGetInteger(ops[start], out _) || ops[end].Name != "initblk")
                        end = -1;
                    if (end >= 0)
                    {
                        proof.Add(ops[end].Offset);
                        next = end + 1;
                        continue;
                    }
                }
                var offset = 0;
                if (next + 1 < ops.Count && ops[next + 1].Name == "add" && TryGetInteger(ops[next], out offset))
                    next += 2;
                if (next + 1 >= ops.Count || !TryGetInteger(ops[next], out _))
                    throw Invalid("Unsupported stack initializer.");
                int width = ops[next + 1].Name switch { "stind.i1" => 1, "stind.i2" => 2, "stind.i4" => 4, _ => 0 };
                if (width == 0 || offset < 0 || offset > extent - width || offset % width != 0)
                    throw Invalid("Stack initializer outside the allocated range.");
                next += 2;
            }
        }

        // The fresh allocation is still on the stack. Track this source from
        // a read-only RVA span, through its temporary, to its first element.
        // The caller checks every control-flow entry through the Span constructor.
        private bool TryStackSpanDataCopy(List<LookupInstruction> ops, int start, int extent,
            MethodBodyBlock body, out int end)
        {
            end = 0;
            if (start > ops.Count - 8 || ops[start].Name != "ldtoken" ||
                MetadataTokens.EntityHandle(ops[start].Value) is not { Kind: HandleKind.FieldDefinition } field ||
                ops[start + 1].Name != "call" ||
                MetadataTokens.EntityHandle(ops[start + 1].Value) is not { Kind: HandleKind.MethodSpecification } source ||
                !TryStaticSpanInitializer(source, out _, out var width) || width == 0 ||
                Slot(ops[start + 2], "stloc") is not (>= 0) ||
                ops[start + 3].Name is not ("ldloca" or "ldloca.s") ||
                ops[start + 3].Value != Slot(ops[start + 2], "stloc") ||
                !TryGetInteger(ops[start + 4], out int index) || index != 0 ||
                ops[start + 5].Name != "call" ||
                MetadataTokens.EntityHandle(ops[start + 5].Value) is not { Kind: HandleKind.MemberReference } getter ||
                !TryGetInteger(ops[start + 6], out int count) || count <= 0 || count > extent)
                return false;

            var fieldHandle = (FieldDefinitionHandle)field;
            var size = CompilerDataSize(fieldHandle);
            var rva = metadata.GetFieldDefinition(fieldHandle).GetRelativeVirtualAddress();
            if (size < count || size % width != 0 || rva % width != 0 || count % width != 0 ||
                !pe.PEHeaders.SectionHeaders.Any(section =>
                    rva >= section.VirtualAddress &&
                    (long)rva - section.VirtualAddress + size <= section.SizeOfRawData &&
                    (section.SectionCharacteristics & System.Reflection.PortableExecutable.SectionCharacteristics.MemWrite) == 0))
                return false;

            var member = metadata.GetMemberReference((MemberReferenceHandle)getter);
            var arguments = EvidenceDecoder.MethodArguments(metadata.GetMethodSpecification((MethodSpecificationHandle)source));
            if (arguments is not [var element] || member.GetKind() != MemberReferenceKind.Method ||
                !SpanOf(EvidenceDecoder.Type(member.Parent), element) ||
                !IsInlineItem(member, EvidenceDecoder.Method(member.Signature), writable: false) ||
                body.LocalSignature.IsNil)
                return false;
            var locals = DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature));
            int local = ops[start + 3].Value;
            if (local >= locals.Length || !SpanOf(locals[local], element))
                return false;

            end = start + 7;
            if (ops[end].Name == "unaligned.")
            {
                int alignment = ops[end++].Value;
                if (alignment is not (1 or 2 or 4) || rva % alignment != 0 || end >= ops.Count)
                    return false;
            }
            return ops[end].Name == "cpblk";
        }
    }
}
