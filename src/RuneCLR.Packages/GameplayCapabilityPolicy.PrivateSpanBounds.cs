using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.Emit;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly Dictionary<(MethodDefinitionHandle Method, int Argument), int?> privateSpanBounds = [];
        private readonly Dictionary<(MethodDefinitionHandle Method, int Local), int?> privateSpanLocals = [];

        private bool TryPrivateSpanLength(List<LookupInstruction> ops, int alloc, HashSet<int> blocks,
            ImmutableArray<Shape> locals, MethodDefinitionHandle method, out int maximum, out int first)
        {
            first = alloc - 7; maximum = 0;
            if (first < 0 || Slot(ops[alloc - 5], "stloc") is not (>= 0 and var temporary) ||
                (uint)temporary >= locals.Length || locals[temporary].SignatureName != "System.Int32" ||
                Slot(ops[alloc - 4], "ldloc") != temporary || Slot(ops[alloc + 1], "ldloc") != temporary ||
                ops[first].Name is not ("ldarga" or "ldarga.s") || ops[first + 1].Name != "call" ||
                blocks.Contains(ops[first + 1].Offset) || blocks.Contains(ops[first + 2].Offset)) return false;
            var definition = metadata.GetMethodDefinition(method);
            var signature = EvidenceDecoder.Method(definition.Signature);
            int argument = ops[first].Value;
            if (signature.Header != 0 || (uint)argument >= signature.Parameters.Length ||
                !IsKnownSpan(signature.Parameters[argument], out var item) ||
                !IsSpanHeaderRead(ops[first + 1], signature.Parameters[argument], "get_Length")) return false;
            var bound = PrivateSpanArgumentBound(method, argument, item, 0);
            if (bound is null) return false;
            maximum = bound.Value; return true;
        }

        private bool IsKnownSpan(Node type, out Node element)
        {
            element = null!;
            if (type is not { Kind: NodeKind.Generic, Children: [_, var item] } ||
                !SpanOf(type, item, writable: true) && !SpanOf(type, item)) return false;
            element = item; return true;
        }

        private bool IsSpanHeaderRead(LookupInstruction op, Node expected, string name)
        {
            if (op.Name != "call" || MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.MemberReference } handle) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
            if (member.GetKind() != MemberReferenceKind.Method || !metadata.StringComparer.Equals(member.Name, name) ||
                !SameStackValue(EvidenceDecoder.Type(member.Parent), expected)) return false;
            var signature = EvidenceDecoder.Method(member.Signature);
            if (signature.Header != 0x20 || signature.Arity != 0) return false;
            var variable = new Node(NodeKind.TypeParameter, "0", "", []);
            return name switch
            {
                "get_Length" => signature.Parameters.IsEmpty && IsInt(signature.Return),
                "get_IsEmpty" => signature.Parameters.IsEmpty && signature.Return is { Kind: NodeKind.Primitive, Name: "System.Boolean" },
                "get_Item" => signature.Parameters is [var index] && IsInt(index) &&
                    (signature.Return.Unmodified is { Kind: NodeKind.ByRef, Children: [var value] } && value.Same(variable)),
                "Slice" => signature.Parameters.Length is 1 or 2 && signature.Parameters.All(IsInt) &&
                    (SpanOf(signature.Return, variable, writable: true) || SpanOf(signature.Return, variable)),
                _ => false
            };
        }

        private bool SpanAddressUsesAreHeaderReads(List<LookupInstruction> ops, Func<LookupInstruction, bool> address, Node type)
        {
            foreach (var (op, i) in ops.Select((op, i) => (op, i)))
            {
                if (!address(op)) continue;
                int call = i + 1;
                // A borrowed Span header may only reach exact framework readers.
                // Element mutation does not change the immutable header/extent.
                while (call < ops.Count && call <= i + 8 && ops[call].Name != "call")
                {
                    if (!TryGetInteger(ops[call], out _) && Slot(ops[call], "ldloc") < 0 &&
                        ops[call].Name is not ("add" or "sub")) return false;
                    call++;
                }
                if (call >= ops.Count || call > i + 8 ||
                    !new[] { "get_Length", "get_IsEmpty", "get_Item", "Slice" }.Any(name => IsSpanHeaderRead(ops[call], type, name))) return false;
            }
            return true;
        }

        private int? PrivateSpanArgumentBound(MethodDefinitionHandle method, int argument, Node element, int depth)
        {
            if (depth > 8 || !RequiredAuthorReflection.HasActiveAdmissionGuard(apiPolicy)) return null;
            var key = (method, argument);
            if (privateSpanBounds.TryGetValue(key, out var cached)) return cached;
            privateSpanBounds[key] = null; // Cyclic call graphs remain unproven.
            var definition = metadata.GetMethodDefinition(method);
            if ((definition.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static | MethodAttributes.Virtual |
                    MethodAttributes.Abstract | MethodAttributes.PinvokeImpl)) != (MethodAttributes.Private | MethodAttributes.Static) ||
                definition.ImplAttributes != MethodImplAttributes.IL || definition.RelativeVirtualAddress == 0 ||
                definition.GetGenericParameters().Count != 0 || metadata.GetTypeDefinition(definition.GetDeclaringType()).GetGenericParameters().Count != 0) return null;
            var signature = EvidenceDecoder.Method(definition.Signature);
            if (argument != signature.Parameters.Length - 1 || signature.Header != 0) return null;
            var parameter = signature.Parameters[argument];
            var body = pe.GetMethodBody(definition.RelativeVirtualAddress);
            var instructions = DecodeLookupInstructions(body.GetILBytes()!);
            if (instructions.Any(op => Slot(op, "starg") == argument) ||
                !SpanAddressUsesAreHeaderReads(instructions, op => Slot(op, "ldarga") == argument, parameter)) return null;

            var aliases = new HashSet<int> { MetadataTokens.GetToken(method) };
            var owner = EvidenceDecoder.Type(definition.GetDeclaringType());
            foreach (var h in metadata.MemberReferences)
            {
                signatureWork.Charge(0);
                var member = metadata.GetMemberReference(h);
                if (member.GetKind() == MemberReferenceKind.Method && metadata.StringComparer.Equals(member.Name, metadata.GetString(definition.Name)) &&
                    SameStackValue(EvidenceDecoder.Type(member.Parent), owner) && signature.Same(EvidenceDecoder.Method(member.Signature), SameRuntimeType))
                    aliases.Add(MetadataTokens.GetToken(h));
            }
            for (int row = 1; row <= metadata.GetTableRowCount(TableIndex.MethodSpec); row++)
                if (aliases.Contains(MetadataTokens.GetToken(metadata.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row)).Method))) return null;
            int maximum = 0, calls = 0;
            foreach (var caller in metadata.MethodDefinitions)
            {
                var callDefinition = metadata.GetMethodDefinition(caller);
                if (callDefinition.RelativeVirtualAddress == 0) continue;
                var frame = pe.GetMethodBody(callDefinition.RelativeVirtualAddress);
                var bytes = frame.GetILBytes()!; signatureWork.Charge(bytes.Length);
                var ops = DecodeLookupInstructions(bytes);
                for (int i = 0; i < ops.Count; i++)
                {
                    var op = ops[i];
                    if (op.Operand is not (OperandType.InlineMethod or OperandType.InlineTok) || !aliases.Contains(op.Value)) continue;
                    // Private alone is insufficient. The attached origin guard
                    // refuses reflection delegate factories; Span cannot be
                    // boxed for reflective Invoke. Reject every IL address/token
                    // escape as well as unknown or recursive direct entries.
                    if (op.Name != "call" || caller == method || ++calls > 64 || !frame.LocalVariablesInitialized) return null;
                    var bound = SpanExpressionBound(caller, frame, ops, i - 1, parameter, depth + 1);
                    if (bound is null) return null;
                    maximum = Math.Max(maximum, bound.Value);
                }
            }
            return privateSpanBounds[key] = calls == 0 ? null : maximum;
        }

        private int? SpanExpressionBound(MethodDefinitionHandle method, MethodBodyBlock body, List<LookupInstruction> ops,
            int end, Node type, int depth)
        {
            if (end < 0 || depth > 8) return null;
            int local = Slot(ops[end], "ldloc");
            if (local >= 0) return SpanLocalBound(method, body, ops, local, type, depth);
            if (IsSpanHeaderRead(ops[end], type, "Slice") && end >= 3 &&
                Slot(ops[end - 3], "ldloca") is >= 0 and var source &&
                TryGetInteger(ops[end - 2], out var start) && start >= 0 &&
                TryGetInteger(ops[end - 1], out var length) && length >= 0 && length <= MaxLayoutSize)
            {
                var locals = DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature));
                if ((uint)source < locals.Length && locals[source].Same(type) && !HasInteriorEntry(ops, body, end - 3, end))
                    return length; // Slice either throws or returns exactly this length.
            }
            return null;
        }

        private int? SpanLocalBound(MethodDefinitionHandle method, MethodBodyBlock body, List<LookupInstruction> ops, int slot, Node type, int depth)
        {
            if (depth > 8 || body.LocalSignature.IsNil || !body.LocalVariablesInitialized) return null;
            var key = (method, slot);
            if (privateSpanLocals.TryGetValue(key, out var cached)) return cached;
            privateSpanLocals[key] = null;
            var locals = DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature));
            if ((uint)slot >= locals.Length || !locals[slot].Same(type) || !IsKnownSpan(type, out var element) ||
                ScalarLayout(element.Name) is not { } layout ||
                !SpanAddressUsesAreHeaderReads(ops, op => Slot(op, "ldloca") == slot, type)) return null;
            int maximum = 0; bool written = false;
            for (int i = 0; i < ops.Count; i++)
            {
                signatureWork.Charge(0);
                if (Slot(ops[i], "stloc") != slot) continue;
                written = true;
                int? bound = null;
                if (i > 0 && Slot(ops[i - 1], "ldloc") is >= 0)
                    bound = SpanExpressionBound(method, body, ops, i - 1, type, depth + 1);
                else if (i >= 5 && ops[i - 1].Name == "newobj" && ops[i - 3].Name == "localloc" && ops[i - 4].Name == "conv.u" &&
                    TryGetInteger(ops[i - 2], out var count) && count >= 0 && count <= MaxLayoutSize / layout.Size &&
                    TryGetInteger(ops[i - 5], out var bytes) && bytes == count * layout.Size && !HasInteriorEntry(ops, body, i - 5, i))
                {
                    var handle = MetadataTokens.EntityHandle(ops[i - 1].Value);
                    if (handle.Kind == HandleKind.MemberReference)
                    {
                        var constructor = metadata.GetMemberReference((MemberReferenceHandle)handle);
                        if (metadata.StringComparer.Equals(constructor.Name, ".ctor") && SameStackValue(EvidenceDecoder.Type(constructor.Parent), type) &&
                            metadata.GetBlobBytes(constructor.Signature).AsSpan().SequenceEqual(new byte[] { 0x20, 2, 1, 0x0f, 1, 8 })) bound = count;
                    }
                }
                if (bound is null) return null;
                maximum = Math.Max(maximum, bound.Value);
            }
            return privateSpanLocals[key] = written ? maximum : 0;
        }

        private static bool HasInteriorEntry(List<LookupInstruction> ops, MethodBodyBlock body, int first, int last)
        {
            int start = ops[first].Offset, end = ops[last].Offset;
            foreach (var op in ops)
            {
                if (op.Operand is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget)
                { int target = op.End + op.Value; if (target > start && target <= end) return true; }
                if (op.Operand == OperandType.InlineSwitch) return true;
            }
            return body.ExceptionRegions.Any(region =>
                new[] { region.TryOffset, region.TryOffset + region.TryLength, region.HandlerOffset, region.HandlerOffset + region.HandlerLength }
                    .Any(offset => offset > start && offset <= end));
        }
    }
}
