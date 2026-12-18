using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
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
                    if (instructions[i - 3].Name != "conv.u" ||
                        !TryGetInteger(instructions[i - 4], out int size) || size < 0 || size > remaining / element.Layout.Size ||
                        i + 3 >= instructions.Count ||
                        !TryGetInteger(instructions[i + 1], out int verifiedLength) || verifiedLength != size ||
                        instructions[i + 2].Name != "newobj" ||
                        (!verifiedValueSpanConstructors.TryGetValue(instructions[i + 2].Value, out var destination) ||
                         !SameStackValue(destination.Type, element.Type)) ||
                        instructions[i + 3].Name is not ("stloc" or "stloc.s" or "stloc.0" or "stloc.1" or "stloc.2" or "stloc.3"))
                        throw Invalid("Unproven verified value stack span construction.");
                    int local = Slot(instructions[i + 3], "stloc");
                    spanLocals ??= VerifiedSpanLocals(body);
                    if (!spanLocals.TryGetValue(local, out var localType) || !SameStackValue(localType, element.Type))
                        throw Invalid("A verified value stack span requires an exact local destination.");
                    for (int k = i - 3; k <= i + 3; k++)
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
                if (constant) CheckStackWrites(instructions, ref next, extent, proof);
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
                ProveValueSpanLocalUses(instructions, locals, blocks, verifiedConstructors, spanLocals!, metadata.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(EvidenceDecoder, null));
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

        private void CheckStackWrites(List<LookupInstruction> ops, ref int next, int extent, HashSet<int> proof)
        {
            while (next < ops.Count && ops[next].Name == "dup")
            {
                int start = ++next;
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
    }
}
