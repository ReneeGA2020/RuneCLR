using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly Dictionary<int, SignatureTypeCode> scalarSpanConstructors = [];
        private readonly Dictionary<int, int> stackSpanWidths = [];
        private readonly HashSet<string> authorStackTypes = new(StringComparer.Ordinal);
        private readonly HashSet<TypeDefinitionHandle> authorStackTypeHandles = [];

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
                signature.ReturnType.IsByRef || signature.ReturnType.Name is "System.Span`1" or "System.ReadOnlySpan`1" ||
                signature.ParameterTypes.Any(p => p.IsByRef) && !HasSafeStackSpanByRefParameters(method))
                throw Invalid("Unsupported localloc lifetime or uninitialized frame.");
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
                    if (loops.Any(l => l.Start <= op.Offset && op.Offset <= l.End) ||
                        regions.Any(r => op.Offset >= (r.Kind == ExceptionRegionKind.Filter ? r.FilterOffset : r.HandlerOffset)
                            && op.Offset < r.HandlerOffset + r.HandlerLength))
                        throw Invalid("Repeated or handler localloc is unsupported.");
                    if (instructions[i - 3].Name != "conv.u")
                        throw Invalid("Unproven verified value stack span construction.");
                    int firstChecked = i - 4;
                    bool fixedExtent = TryGetInteger(instructions[firstChecked], out int size);
                    int lenIndex = i + 1;
                    if (fixedExtent && i + 1 < instructions.Count && instructions[i + 1].Name == "dup")
                    {
                        var callerSig = EvidenceDecoder.Method(method.Signature);
                        var callerArgs = (callerSig.Header & 0x20) == 0 ? callerSig.Parameters :
                            callerSig.Parameters.Insert(0, EvidenceDecoder.Type(method.GetDeclaringType()) with { SignatureKind = (byte)SignatureTypeKind.Class });
                        if (!TryValueStackWrites(instructions, i + 1, size, element, blocks,
                            body.LocalSignature.IsNil ? [] : DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature)),
                            callerArgs, out lenIndex))
                            throw Invalid("Unproven verified value stack span construction.");
                    }
                    int newobjIndex = lenIndex + 1;
                    int stlocIndex = lenIndex + 2;
                    bool hasImplicitReadOnly = false;
                    if (newobjIndex + 2 < instructions.Count && instructions[newobjIndex].Name == "newobj" &&
                        instructions[newobjIndex + 1].Name == "call" &&
                        MetadataTokens.EntityHandle(instructions[newobjIndex + 1].Value) is { Kind: HandleKind.MemberReference } impHandle)
                    {
                        var impMember = metadata.GetMemberReference((MemberReferenceHandle)impHandle);
                        if (impMember.GetKind() == MemberReferenceKind.Method &&
                            metadata.StringComparer.Equals(impMember.Name, "op_Implicit") &&
                            SpanOf(EvidenceDecoder.Type(impMember.Parent), element.Type, writable: true))
                        {
                            var impSig = EvidenceDecoder.Method(impMember.Signature).Substitute([element.Type]);
                            if (impSig.Header == 0 && impSig.Arity == 0 && impSig.Parameters.Length == 1 &&
                                SpanOf(impSig.Parameters[0], element.Type, writable: true) &&
                                SpanOf(impSig.Return, element.Type, writable: false))
                            {
                                hasImplicitReadOnly = true;
                                stlocIndex = newobjIndex + 2;
                            }
                        }
                    }
                    if (stlocIndex >= instructions.Count ||
                        instructions[newobjIndex].Name != "newobj" ||
                        (!verifiedValueSpanConstructors.TryGetValue(instructions[newobjIndex].Value, out var destination) ||
                         !SameStackValue(destination.Type, element.Type)) ||
                        instructions[stlocIndex].Name is not ("stloc" or "stloc.s" or "stloc.0" or "stloc.1" or "stloc.2" or "stloc.3"))
                        throw Invalid("Unproven verified value stack span construction.");
                    if (fixedExtent
                        ? !TryGetInteger(instructions[lenIndex], out int verifiedLength) || verifiedLength != size
                        : !TryBoundValueSpanLength(instructions, i, blocks, locals, EvidenceDecoder.Method(method.Signature),
                            out size, out firstChecked) && !TryReadonlyLength(instructions, i, blocks, locals, caller, out size, out firstChecked) &&
                            !TryPrivateSpanLength(instructions, i, blocks, locals, caller, out size, out firstChecked) &&
                            !TryStaticReadonlyValueSpanLength(instructions, i, locals, out size, out firstChecked))
                        throw Invalid("Unproven verified value stack span length.");
                    if (size < 0 || size > remaining / element.Layout.Size)
                        throw Invalid("Stack allocation exceeds the method byte budget.");
                    int local = Slot(instructions[stlocIndex], "stloc");
                    spanLocals ??= VerifiedSpanLocals(body);
                    if (!spanLocals.TryGetValue(local, out var localType) || !SameStackValue(localType, element.Type))
                        throw Invalid("A verified value stack span requires an exact local destination.");
                    for (int k = firstChecked + 1; k <= stlocIndex; k++)
                        if (blocks.Contains(instructions[k].Offset))
                            throw Invalid("Control flow enters a verified stack span construction.");
                    int charged = AlignValue(size * element.Layout.Size, StackAllocationAlignment);
                    if (charged > remaining) throw Invalid("Stack allocation exceeds the method byte budget.");
                    remaining -= charged;
                    proof.Add(op.Offset);
                    proof.Add(instructions[newobjIndex].Offset);
                    verifiedConstructors.Add(instructions[hasImplicitReadOnly ? newobjIndex + 1 : newobjIndex].Offset);
                    i = stlocIndex;
                    continue;
                }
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
                    else if (TrySignedDualBounds(instructions, first, locals, signature, out max))
                    {
                        // Both a nonnegative lower bound and a constant upper bound were
                        // checked on the same int32 variable immediately before reload.
                        first -= 6;
                    }
                    else if (TryMathClampBound(instructions, first, out max))
                    {
                        // Math.Clamp(value, min, max) with 0 <= min <= max bounds the result.
                        first -= 2;
                    }
                    else if (TryPrivateReadonlyArrayLength(instructions, first, caller, out max))
                    {
                        // Private init-only array field on a sealed non-visible type whose every
                        // construction proves a constant bounded array length.
                        first -= 3;
                    }
                    else if (TryStaticReadonlyArrayLength(instructions, first, out max))
                    {
                        // Static init-only array field whose declaring type's .cctor initializes it
                        // to a constant bounded array length (CLR enforces static initonly immutability).
                        first -= 2;
                    }
                    else if (TryConstantLocalAffineBound(instructions, first, locals, out max, out int consumedOps))
                    {
                        // Local int32 only ever assigned nonnegative integer constants (e.g. `cond ? 4 : 13`),
                        // optionally scaled/offset by nonnegative constants (`2 * half + 1`).
                        first -= consumedOps;
                    }
                    else if (!TryGetInteger(instructions[first], out max)) throw Invalid("Unbounded localloc length.");
                }
                if (max < 0 || max > remaining / scale) throw Invalid("Stack allocation exceeds the method byte budget.");
                var extent = max * scale;
                remaining -= extent;
                int next = i + 1;
                if (constant && !TryScalarStackWrites(instructions, ref next, extent, body, method))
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
                ProveValueSpanLocalUses(instructions, bytes, regions, locals, blocks, verifiedConstructors, spanLocals!,
                    DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature)),
                    EvidenceDecoder.Method(method.Signature), method.GetDeclaringType());
            return proof;
        }

        // A localloc-backed Span can only escape through a ByRef parameter if that
        // parameter's element type can itself hold a ref struct / managed pointer
        // (e.g. ref Span<T>, out MyRefStruct, or an unconstrained generic ref T).
        // Scalars, enums, heap reference types, and proven non-byref-like structs
        // cannot carry stack references across the return boundary.
        private bool HasSafeStackSpanByRefParameters(MethodDefinition method)
        {
            var shape = EvidenceDecoder.Method(method.Signature);
            for (int i = 0; i < shape.Parameters.Length; i++)
            {
                var node = shape.Parameters[i].Unmodified;
                if (node.Kind == NodeKind.ByRef && !IsSafeNonEscapingByRefTarget(node.Children[0].Unmodified))
                    return false;
            }
            return true;
        }

        private bool IsSafeNonEscapingByRefTarget(Node target)
        {
            if (target.Kind == NodeKind.Primitive)
                return ScalarLayout(target.Name) is not null || target.Name is "System.String" or "System.Object";
            if (target.Kind is NodeKind.SzArray or NodeKind.Array)
                return true;
            if (target.Kind == NodeKind.Named && target.SignatureKind == (byte)SignatureTypeKind.Class)
                return true;
            if (target.Kind == NodeKind.Generic && target.Children.Length > 0 &&
                target.Children[0] is { Kind: NodeKind.Named, SignatureKind: (byte)SignatureTypeKind.Class })
                return true;
            if (ResolveValueLayout(target) is not null)
                return true;
            if (target.Kind == NodeKind.Named && target.Assembly == ownIdentity && !target.DefinitionHandle.IsNil &&
                IsOwnNonByRefValueType(target.DefinitionHandle))
                return true;
            if (target.Kind == NodeKind.Generic && target.Children.Length > 0 &&
                target.Children[0] is { Kind: NodeKind.Named, DefinitionHandle.IsNil: false } ownGeneric &&
                ownGeneric.Assembly == ownIdentity && IsOwnNonByRefValueType(ownGeneric.DefinitionHandle))
                return true;
            if (target.Kind == NodeKind.Named &&
                VerifiedRuntimeType(target) is { IsValueType: true, IsByRefLike: false, IsPointer: false, IsFunctionPointer: false } runtimeType &&
                runtimeType != typeof(IntPtr) && runtimeType != typeof(UIntPtr) && runtimeType != typeof(TypedReference))
                return true;
            if (target.Kind == NodeKind.Generic && target.Children.Length > 0 &&
                VerifiedRuntimeType(target.Children[0]) is { IsValueType: true, IsByRefLike: false })
                return true;
            return false;
        }

        private bool IsOwnNonByRefValueType(TypeDefinitionHandle handle)
        {
            if (authorStackTypeHandles.Contains(handle)) return false;
            var type = metadata.GetTypeDefinition(handle);
            if (type.BaseType.IsNil) return false;
            return IsFrameworkTypeReference(type.BaseType, "System", "ValueType") ||
                IsFrameworkTypeReference(type.BaseType, "System", "Enum");
        }

        // Matches adjacent signed lower+upper (or upper+lower) range checks on the same int32:
        // e.g. n >= 0 && n <= 256, n > 0 && n < 64, or n <= 256 && n >= 0.
        private static bool TrySignedDualBounds(List<LookupInstruction> ops, int reload,
            ImmutableArray<Shape> locals, MethodSignature<Shape> method, out int max)
        {
            max = -1;
            if (reload < 6) return false;
            var checkA = ops[reload - 4].Name;
            var checkB = ops[reload - 1].Name;
            if (!TryGetInteger(ops[reload - 5], out int boundA) ||
                !TryGetInteger(ops[reload - 2], out int boundB) ||
                !SameIntLoad(ops[reload - 6], ops[reload], locals, method) ||
                !SameIntLoad(ops[reload - 3], ops[reload], locals, method))
                return false;

            static bool IsNonNegativeLower(string op, int bound) => op switch
            {
                "blt" or "blt.s" => bound >= 0,  // fall-through: value >= bound >= 0
                "ble" or "ble.s" => bound >= -1, // fall-through: value > bound >= 0
                _ => false
            };

            static bool TryUpper(string op, int bound, out int upper)
            {
                if (op is "bgt" or "bgt.s") { upper = bound; return bound >= 0; }
                if (op is "bge" or "bge.s") { upper = bound - 1; return bound > 0; }
                upper = -1;
                return false;
            }

            if (IsNonNegativeLower(checkA, boundA) && TryUpper(checkB, boundB, out max)) return true;
            if (TryUpper(checkA, boundA, out max) && IsNonNegativeLower(checkB, boundB)) return true;
            return false;
        }

        private readonly Dictionary<FieldDefinitionHandle, int?> privateReadonlyArrayBounds = [];
        private readonly Dictionary<FieldDefinitionHandle, int?> staticReadonlyArrayBounds = [];

        private static bool TryConstantLocalAffineBound(List<LookupInstruction> ops, int index,
            ImmutableArray<Shape> locals, out int max, out int consumed)
        {
            max = 0; consumed = 0;
            // Direct constant-bounded local: `ldloc X`
            if (Slot(ops[index], "ldloc") is >= 0 and var directSlot &&
                TryProveConstantIntLocalMax(ops, directSlot, locals, out int directMax))
            {
                max = directMax; consumed = 0;
                return true;
            }
            // Affine: `ldc A; ldloc X; mul; ldc B; add` or `ldloc X; ldc A; mul; ldc B; add`
            int pos = index;
            int addend = 0;
            if (pos >= 2 && ops[pos].Name == "add" && TryGetInteger(ops[pos - 1], out int b) && b >= 0)
            {
                addend = b;
                pos -= 2;
            }
            int mult = 1;
            int locSlot = -1;
            if (pos >= 2 && ops[pos].Name == "mul")
            {
                if (TryGetInteger(ops[pos - 2], out int a1) && a1 >= 0 && Slot(ops[pos - 1], "ldloc") is >= 0 and var s1)
                { mult = a1; locSlot = s1; pos -= 2; }
                else if (TryGetInteger(ops[pos - 1], out int a2) && a2 >= 0 && Slot(ops[pos - 2], "ldloc") is >= 0 and var s2)
                { mult = a2; locSlot = s2; pos -= 2; }
            }
            else if (pos < index && Slot(ops[pos], "ldloc") is >= 0 and var s0)
            {
                locSlot = s0;
            }
            if (locSlot < 0 || !TryProveConstantIntLocalMax(ops, locSlot, locals, out int localMax))
                return false;
            long total = (long)mult * localMax + addend;
            if (total < 0 || total > 4096) return false;
            max = (int)total;
            consumed = index - pos;
            return true;
        }

        private static bool TryProveConstantIntLocalMax(List<LookupInstruction> ops, int slot,
            ImmutableArray<Shape> locals, out int max)
        {
            max = 0;
            if ((uint)slot >= locals.Length || locals[slot].SignatureName != "System.Int32") return false;
            bool assigned = false;
            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                if (Slot(op, "ldloca") == slot) return false;
                if (Slot(op, "stloc") != slot) continue;
                // Handle both direct `ldc.i4 K; stloc slot` and ternary diamond `(ldc.i4 K1; br.s join; ldc.i4 K2; join: stloc slot)`.
                if (i >= 1 && TryGetInteger(ops[i - 1], out int directVal) && directVal >= 0)
                {
                    int localMax = directVal;
                    // Also check any unconditional branch jumping directly to `stloc slot`!
                    for (int j = 0; j < ops.Count; j++)
                    {
                        if (ops[j].Name is ("br" or "br.s") && ops[j].End + ops[j].Value == op.Offset)
                        {
                            if (j < 1 || !TryGetInteger(ops[j - 1], out int armVal) || armVal < 0) return false;
                            localMax = Math.Max(localMax, armVal);
                        }
                        else if (ops[j].Operand is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget &&
                            ops[j].End + ops[j].Value == op.Offset)
                        {
                            return false;
                        }
                    }
                    max = Math.Max(max, localMax);
                    assigned = true;
                }
                else
                {
                    return false;
                }
            }
            return assigned;
        }

                private bool TryStaticReadonlyValueSpanLength(List<LookupInstruction> ops, int alloc,
            ImmutableArray<Shape> locals, out int maximum, out int first)
        {
            maximum = 0;
            first = alloc - 4;
            int slot = Slot(ops[alloc - 4], "ldloc");
            if (slot < 0 || (uint)slot >= locals.Length || locals[slot].SignatureName != "System.Int32" ||
                alloc < 8 || Slot(ops[alloc - 5], "stloc") != slot || Slot(ops[alloc + 1], "ldloc") != slot)
                return false;
            int convIndex = alloc - 6;
            if (!TryStaticReadonlyArrayLength(ops, convIndex, out maximum)) return false;
            first = convIndex - 2;
            return true;
        }

        private bool TryStaticReadonlyArrayLength(List<LookupInstruction> ops, int index, out int max)
        {
            max = 0;
            if (index < 2 || ops[index].Name != "conv.i4" || ops[index - 1].Name != "ldlen" ||
                ops[index - 2].Name != "ldsfld") return false;
            if (MetadataTokens.EntityHandle(ops[index - 2].Value) is not { Kind: HandleKind.FieldDefinition } fh) return false;
            var fieldHandle = (FieldDefinitionHandle)fh;
            if (!staticReadonlyArrayBounds.TryGetValue(fieldHandle, out var cached))
            {
                cached = ProveStaticReadonlyArrayFieldBound(fieldHandle);
                staticReadonlyArrayBounds[fieldHandle] = cached;
            }
            if (cached is null) return false;
            max = cached.Value;
            return true;
        }

        private int? ProveStaticReadonlyArrayFieldBound(FieldDefinitionHandle fieldHandle)
        {
            const int maxArrayBound = 4096;
            var field = metadata.GetFieldDefinition(fieldHandle);
            if ((field.Attributes & (FieldAttributes.Static | FieldAttributes.InitOnly)) !=
                (FieldAttributes.Static | FieldAttributes.InitOnly))
                return null;
            var ownerHandle = field.GetDeclaringType();
            var owner = metadata.GetTypeDefinition(ownerHandle);
            if (owner.GetGenericParameters().Count != 0) return null;
            if (field.DecodeSignature(EvidenceDecoder, null).Kind != NodeKind.SzArray) return null;

            MethodDefinitionHandle cctorHandle = default;
            foreach (var mh in owner.GetMethods())
            {
                var m = metadata.GetMethodDefinition(mh);
                if (!metadata.StringComparer.Equals(m.Name, ".cctor")) continue;
                if (m.RelativeVirtualAddress == 0) return null;
                cctorHandle = mh;
                break;
            }
            if (cctorHandle.IsNil) return null;

            int fieldToken = MetadataTokens.GetToken(fieldHandle);
            int maxBound = 0;
            bool sawWrite = false;

            foreach (var mh in metadata.MethodDefinitions)
            {
                var m = metadata.GetMethodDefinition(mh);
                if (m.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(m.RelativeVirtualAddress);
                var il = body.GetILBytes()!;
                signatureWork.Charge(il.Length);
                var ops = DecodeLookupInstructions(il);
                HashSet<int>? entries = null;
                bool isOwnerCctor = mh == cctorHandle;
                for (int i = 0; i < ops.Count; i++)
                {
                    var op = ops[i];
                    if (op.Operand is not (OperandType.InlineField or OperandType.InlineTok) || op.Value != fieldToken)
                        continue;
                    if (op.Name == "ldsfld") continue;
                    if (op.Name != "stsfld" || !isOwnerCctor) return null;
                    entries ??= CollectBranchTargets(ops, il, body.ExceptionRegions);
                    int? bound = ProveCctorStaticArrayStore(ops, i, entries, maxArrayBound);
                    if (bound is null) return null;
                    maxBound = Math.Max(maxBound, bound.Value);
                    sawWrite = true;
                }
            }
            return sawWrite ? maxBound : null;
        }

        private int? ProveCctorStaticArrayStore(List<LookupInstruction> ops, int storeIndex,
            HashSet<int> entries, int maxArrayBound)
        {
            if (storeIndex < 2) return null;
            // Case 1: direct `ldc.i4 N; newarr T; stsfld F`
            if (ops[storeIndex - 1].Name == "newarr" && TryGetInteger(ops[storeIndex - 2], out int directLen) &&
                directLen >= 0 && directLen <= maxArrayBound &&
                !entries.Contains(ops[storeIndex - 1].Offset) && !entries.Contains(ops[storeIndex].Offset))
                return directLen;

            // Case 2: `ldc.i4 N; newarr T; dup; ldtoken <RVA>; call RuntimeHelpers::InitializeArray; stsfld F`
            if (storeIndex >= 5 && ops[storeIndex - 1].Name == "call" && ops[storeIndex - 2].Name == "ldtoken" &&
                ops[storeIndex - 3].Name == "dup" && ops[storeIndex - 4].Name == "newarr" &&
                TryGetInteger(ops[storeIndex - 5], out int rvaLen) && rvaLen >= 0 && rvaLen <= maxArrayBound &&
                MetadataTokens.EntityHandle(ops[storeIndex - 1].Value) is { Kind: HandleKind.MemberReference } initRef &&
                metadata.GetMemberReference((MemberReferenceHandle)initRef) is var initMember &&
                metadata.StringComparer.Equals(initMember.Name, "InitializeArray") &&
                IsRuntimeType(initMember.Parent, typeof(System.Runtime.CompilerServices.RuntimeHelpers)))
            {
                for (int k = storeIndex - 4; k <= storeIndex; k++)
                    if (entries.Contains(ops[k].Offset)) return null;
                return rvaLen;
            }

            // Case 3: `ldloc V; stsfld F` where every store to V is `ldc.i4 N; newarr T; stloc V`
            if (Slot(ops[storeIndex - 1], "ldloc") is >= 0 and var locSlot && !entries.Contains(ops[storeIndex].Offset))
                return ProveConstantNewarrLocalBound(ops, locSlot, entries, maxArrayBound);

            // Case 4: `ldc.i4 N; newarr T; (dup; ldc.i4 idx; <value>; stelem.*)+; stsfld F`
            // Walk back across element stores to find the matching `ldc.i4 N; newarr T`.
            int pos = storeIndex - 1;
            int stores = 0;
            while (pos >= 2 && stores < maxArrayBound)
            {
                var cur = ops[pos];
                if (cur.Name is not ("stelem.ref" or "stelem.i1" or "stelem.i2" or "stelem.i4" or "stelem.i8"
                    or "stelem.r4" or "stelem.r8" or "stelem.i" or "stelem"))
                    break;
                // Find the preceding `dup; ldc.i4 k` for this element initializer (bounded scan, no branches).
                int dupIndex = -1;
                for (int scan = pos - 1; scan >= Math.Max(0, pos - 32); scan--)
                {
                    if (entries.Contains(ops[scan].Offset)) return null;
                    if (ops[scan].Operand is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget or OperandType.InlineSwitch)
                        return null;
                    if (ops[scan].Name == "dup" && scan + 1 < pos && TryGetInteger(ops[scan + 1], out _))
                    {
                        dupIndex = scan;
                        break;
                    }
                }
                if (dupIndex < 0) return null;
                stores++;
                pos = dupIndex - 1;
            }
            if (stores > 0 && pos >= 1 && ops[pos].Name == "newarr" && TryGetInteger(ops[pos - 1], out int elemLen) &&
                elemLen >= 0 && elemLen <= maxArrayBound)
            {
                for (int k = pos; k <= storeIndex; k++)
                    if (entries.Contains(ops[k].Offset)) return null;
                return elemLen;
            }
            return null;
        }

        private bool TryPrivateReadonlyArrayLength(List<LookupInstruction> ops, int index, MethodDefinitionHandle caller, out int max)
        {
            max = 0;
            if (index < 3 || ops[index].Name != "conv.i4" || ops[index - 1].Name != "ldlen" ||
                ops[index - 2].Name != "ldfld" || ops[index - 3].Name != "ldarg.0") return false;
            var callerDef = metadata.GetMethodDefinition(caller);
            if ((callerDef.Attributes & MethodAttributes.Static) != 0) return false;
            if (MetadataTokens.EntityHandle(ops[index - 2].Value) is not { Kind: HandleKind.FieldDefinition } fh) return false;
            var fieldHandle = (FieldDefinitionHandle)fh;
            var fieldDef = metadata.GetFieldDefinition(fieldHandle);
            var ownerHandle = callerDef.GetDeclaringType();
            if (fieldDef.GetDeclaringType() != ownerHandle) return false;
            if (!privateReadonlyArrayBounds.TryGetValue(fieldHandle, out var cached))
            {
                cached = ProvePrivateReadonlyArrayFieldBound(ownerHandle, fieldHandle);
                privateReadonlyArrayBounds[fieldHandle] = cached;
            }
            if (cached is null) return false;
            max = cached.Value;
            return true;
        }

        private int? ProvePrivateReadonlyArrayFieldBound(TypeDefinitionHandle ownerHandle, FieldDefinitionHandle fieldHandle)
        {
            const int maxArrayBound = 4096;
            var owner = metadata.GetTypeDefinition(ownerHandle);
            if ((owner.Attributes & TypeAttributes.Sealed) == 0 || owner.GetGenericParameters().Count != 0) return null;
            var visibility = owner.Attributes & TypeAttributes.VisibilityMask;
            var field = metadata.GetFieldDefinition(fieldHandle);
            if ((field.Attributes & (FieldAttributes.FieldAccessMask | FieldAttributes.Static | FieldAttributes.InitOnly)) !=
                (FieldAttributes.Private | FieldAttributes.InitOnly)) return null;
            if (field.DecodeSignature(EvidenceDecoder, null).Kind != NodeKind.SzArray) return null;

            // Require the type to be non-visible to runtime reflection (NestedPrivate) or all .ctors non-public.
            bool typeNonVisible = visibility == TypeAttributes.NestedPrivate;
            var ctors = new Dictionary<int, (MethodDefinition Def, int ParamCount)>();
            foreach (var mh in owner.GetMethods())
            {
                var m = metadata.GetMethodDefinition(mh);
                if (!metadata.StringComparer.Equals(m.Name, ".ctor")) continue;
                if (m.RelativeVirtualAddress == 0) return null;
                if (!typeNonVisible && (m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public) return null;
                var shape = EvidenceDecoder.Method(m.Signature);
                ctors[MetadataTokens.GetToken(mh)] = (m, shape.Parameters.Length);
            }
            if (ctors.Count == 0) return null;

            int fieldToken = MetadataTokens.GetToken(fieldHandle);
            var ctorParamRequirements = new Dictionary<int, HashSet<int>>();
            int maxBound = 0;
            bool sawDirectWrite = false;

            foreach (var mh in metadata.MethodDefinitions)
            {
                var m = metadata.GetMethodDefinition(mh);
                if (m.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(m.RelativeVirtualAddress);
                var il = body.GetILBytes()!;
                signatureWork.Charge(il.Length);
                var ops = DecodeLookupInstructions(il);
                HashSet<int>? entries = null;
                int mToken = MetadataTokens.GetToken(mh);
                bool isOwnerCtor = ctors.ContainsKey(mToken);
                for (int i = 0; i < ops.Count; i++)
                {
                    var op = ops[i];
                    if (op.Operand is OperandType.InlineField or OperandType.InlineTok && op.Value == fieldToken)
                    {
                        if (op.Name == "ldfld") continue;
                        if (op.Name != "stfld" || !isOwnerCtor) return null;
                        entries ??= CollectBranchTargets(ops, il, body.ExceptionRegions);
                        if (i >= 3 && ops[i - 1].Name == "newarr" && TryGetInteger(ops[i - 2], out int directLen) &&
                            ops[i - 3].Name == "ldarg.0" && directLen >= 0 && directLen <= maxArrayBound &&
                            !entries.Contains(ops[i - 2].Offset) && !entries.Contains(ops[i - 1].Offset) && !entries.Contains(op.Offset))
                        {
                            maxBound = Math.Max(maxBound, directLen);
                            sawDirectWrite = true;
                        }
                        else if (i >= 2 && ops[i - 2].Name == "ldarg.0" && Slot(ops[i - 1], "ldarg") is >= 1 and var argSlot &&
                            !entries.Contains(ops[i - 1].Offset) && !entries.Contains(op.Offset))
                        {
                            if (!ctorParamRequirements.TryGetValue(mToken, out var set))
                                ctorParamRequirements[mToken] = set = [];
                            set.Add(argSlot);
                        }
                        else
                        {
                            return null;
                        }
                    }
                    else if (op.Operand is OperandType.InlineMethod or OperandType.InlineTok && ctors.ContainsKey(op.Value))
                    {
                        if (op.Name != "newobj") return null;
                    }
                }
            }

            if (ctorParamRequirements.Count == 0) return sawDirectWrite ? maxBound : null;

            int callSitesVerified = 0;
            foreach (var mh in metadata.MethodDefinitions)
            {
                var m = metadata.GetMethodDefinition(mh);
                if (m.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(m.RelativeVirtualAddress);
                var il = body.GetILBytes()!;
                signatureWork.Charge(il.Length);
                var ops = DecodeLookupInstructions(il);
                HashSet<int>? entries = null;
                for (int i = 0; i < ops.Count; i++)
                {
                    var op = ops[i];
                    if (op.Name != "newobj" || !ctorParamRequirements.TryGetValue(op.Value, out var neededParams)) continue;
                    entries ??= CollectBranchTargets(ops, il, body.ExceptionRegions);
                    int paramCount = ctors[op.Value].ParamCount;
                    foreach (int argSlot in neededParams)
                    {
                        if (argSlot != paramCount || i < 1 || entries.Contains(op.Offset)) return null;
                        int? siteBound = null;
                        if (i >= 2 && ops[i - 1].Name == "newarr" && TryGetInteger(ops[i - 2], out int inlineLen) &&
                            inlineLen >= 0 && inlineLen <= maxArrayBound && !entries.Contains(ops[i - 1].Offset))
                        {
                            siteBound = inlineLen;
                        }
                        else if (Slot(ops[i - 1], "ldloc") is >= 0 and var locSlot)
                        {
                            siteBound = ProveConstantNewarrLocalBound(ops, locSlot, entries, maxArrayBound);
                        }
                        if (siteBound is null) return null;
                        maxBound = Math.Max(maxBound, siteBound.Value);
                        callSitesVerified++;
                    }
                }
            }
            return callSitesVerified > 0 ? maxBound : null;
        }

        private static HashSet<int> CollectBranchTargets(List<LookupInstruction> ops, byte[] bytes, ImmutableArray<ExceptionRegion> regions)
        {
            var entries = new HashSet<int>();
            foreach (var region in regions)
            {
                entries.Add(region.TryOffset); entries.Add(region.TryOffset + region.TryLength);
                entries.Add(region.HandlerOffset); entries.Add(region.HandlerOffset + region.HandlerLength);
                if (region.Kind == ExceptionRegionKind.Filter) entries.Add(region.FilterOffset);
            }
            foreach (var op in ops)
            {
                if (op.Operand is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget) entries.Add(op.End + op.Value);
                if (op.Operand == OperandType.InlineSwitch)
                    for (int pos = op.Offset + 5; pos < op.End; pos += 4)
                        entries.Add(op.End + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos)));
            }
            return entries;
        }

        private static int? ProveConstantNewarrLocalBound(List<LookupInstruction> ops, int slot, HashSet<int> entries, int maxArrayBound)
        {
            int max = 0;
            bool assigned = false;
            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                if (Slot(op, "ldloca") == slot) return null;
                if (Slot(op, "stloc") != slot) continue;
                if (i < 2 || ops[i - 1].Name != "newarr" || !TryGetInteger(ops[i - 2], out int len) ||
                    len < 0 || len > maxArrayBound ||
                    entries.Contains(ops[i - 1].Offset) || entries.Contains(op.Offset)) return null;
                max = Math.Max(max, len);
                assigned = true;
            }
            return assigned ? max : null;
        }

        private bool TryMathClampBound(List<LookupInstruction> ops, int callIndex, out int max)
        {
            max = -1;
            if (callIndex < 2 || ops[callIndex].Name != "call" ||
                !TryGetInteger(ops[callIndex - 2], out int min) || min < 0 ||
                !TryGetInteger(ops[callIndex - 1], out int upper) || upper < min ||
                MetadataTokens.EntityHandle(ops[callIndex].Value) is not { Kind: HandleKind.MemberReference } handle)
                return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
            if (member.GetKind() != MemberReferenceKind.Method ||
                !metadata.StringComparer.Equals(member.Name, "Clamp") ||
                !IsFrameworkTypeReference(member.Parent, "System", "Math") ||
                !metadata.GetBlobBytes(member.Signature).AsSpan().SequenceEqual(new byte[] { 0x00, 0x03, 0x08, 0x08, 0x08, 0x08 }))
                return false;
            max = upper;
            return true;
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

        private static string? ScalarStoreOpcode(SignatureTypeCode code) => code switch
        {
            SignatureTypeCode.Byte or SignatureTypeCode.SByte or SignatureTypeCode.Boolean => "stind.i1",
            SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 or SignatureTypeCode.Char => "stind.i2",
            SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 => "stind.i4",
            SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 => "stind.i8",
            SignatureTypeCode.Single => "stind.r4",
            SignatureTypeCode.Double => "stind.r8",
            _ => null
        };

        private static Node? ScalarRuntimeNode(string storeOpcode) => storeOpcode switch
        {
            "stind.i1" => RuntimeType(typeof(byte)),
            "stind.i2" => RuntimeType(typeof(short)),
            "stind.i4" => RuntimeType(typeof(int)),
            "stind.i8" => RuntimeType(typeof(long)),
            "stind.r4" => RuntimeType(typeof(float)),
            "stind.r8" => RuntimeType(typeof(double)),
            _ => null
        };

        // Roslyn emits one dup per element, with no displacement for the first,
        // a byte displacement for the second and (for widths > 1) a scaled index
        // thereafter. Model only the non-branching RHS above the destination.
        // The enclosing proof checks the budget, constructor length and every
        // branch and EH boundary.
        private bool TryScalarStackWrites(List<LookupInstruction> ops, ref int next, int extent,
            MethodBodyBlock body, MethodDefinition method)
        {
            int i = next;
            if (scalarSpanConstructors.Count == 0 || extent == 0 || i >= ops.Count || ops[i].Name != "dup") return false;
            // Identify the scalar store opcode from element 0 (between the first dup and its stind.*).
            int probe = i + 1;
            string? storeOp = null;
            while (probe < ops.Count)
            {
                var name = ops[probe].Name;
                if (name is "stind.i1" or "stind.i2" or "stind.i4" or "stind.i8" or "stind.r4" or "stind.r8")
                {
                    storeOp = name;
                    break;
                }
                if (!IsAllowedScalarInitRhsOp(ops[probe])) return false;
                probe++;
            }
            if (storeOp is null) return false;
            int elementWidth = storeOp switch
            {
                "stind.i1" => 1, "stind.i2" => 2, "stind.i4" or "stind.r4" => 4, "stind.i8" or "stind.r8" => 8, _ => 0
            };
            if (elementWidth == 0 || extent % elementWidth != 0 || ScalarRuntimeNode(storeOp) is not { } element) return false;

            var locals = body.LocalSignature.IsNil ? ImmutableArray<Node>.Empty :
                DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature));
            var arguments = EvidenceDecoder.Method(method.Signature).Parameters;
            if ((method.Attributes & System.Reflection.MethodAttributes.Static) == 0)
                arguments = arguments.Insert(0, EvidenceDecoder.Type(method.GetDeclaringType()));

            int count = extent / elementWidth;
            for (int index = 0; index < count; index++)
            {
                if (i >= ops.Count || ops[i++].Name != "dup") return false;
                if (index > 0)
                {
                    if (elementWidth == 1)
                    {
                        if (i + 1 >= ops.Count || !TryGetInteger(ops[i++], out int disp) || disp != index ||
                            ops[i++].Name != "add") return false;
                    }
                    else
                    {
                        if (index >= 2 && (i + 1 >= ops.Count || !TryGetInteger(ops[i++], out int slot) ||
                            slot != index || ops[i++].Name != "conv.i")) return false;
                        if (i + 2 >= ops.Count || !TryGetInteger(ops[i++], out int width) ||
                            width != elementWidth || index >= 2 && ops[i++].Name != "mul" || ops[i++].Name != "add") return false;
                    }
                }
                int end = i;
                while (end < ops.Count && ops[end].Name != storeOp)
                {
                    if (!IsAllowedScalarInitRhsOp(ops[end++])) return false;
                }
                if (end == ops.Count) return false;
                int rhsStart = i;
                if (ConsumeInlineStore(ops, ref i, element, locals, arguments, []) && i == end + 1)
                {
                    // Proven via strict inline value model.
                }
                else if (VerifyForwardValueRegion(ops, rhsStart, end, expectedFinalDepth: 1))
                {
                    // Proven via exact stack-depth simulation: RHS never touches the void* address
                    // underneath and leaves exactly 1 scalar value for the matched stind.* store.
                    i = end + 1;
                }
                else
                {
                    return false;
                }
            }
            if (i + 1 >= ops.Count || ops[i + 1].Name != "newobj" ||
                !scalarSpanConstructors.TryGetValue(ops[i + 1].Value, out var spanCode) ||
                ScalarStoreOpcode(spanCode) != storeOp || ElementWidth(spanCode) != elementWidth)
                return false;
            next = i;
            return true;
        }

        private static bool IsAllowedScalarInitRhsOp(LookupInstruction op) =>
            op.Name is "ldc.i4.m1" or "ldc.i8" or "ldc.r4" or "ldc.r8" or "ldnull" or "ldstr" or
                "add" or "sub" or "mul" or "div" or "rem" or "and" or "or" or "xor" or "shl" or "shr" or "shr.un" or "neg" or "not" or
                "conv.i1" or "conv.u1" or "conv.i2" or "conv.u2" or "conv.i4" or "conv.u4" or
                "conv.i8" or "conv.u8" or "conv.r4" or "conv.r8" or "conv.r.un" or
                "ldind.i1" or "ldind.u1" or "ldind.i2" or "ldind.u2" or "ldind.i4" or "ldind.u4" or
                "ldind.i8" or "ldind.r4" or "ldind.r8" or "ldind.ref" or
                "ldelem" or "ldelem.ref" or "ldelem.i1" or "ldelem.u1" or "ldelem.i2" or "ldelem.u2" or
                "ldelem.i4" or "ldelem.u4" or "ldelem.i8" or "ldelem.r4" or "ldelem.r8" or "ldlen" or "ldobj" or
                "call" or "callvirt" or "newobj" or "ldfld" or "ldflda" or "ldsfld" or
                "ldloca" or "ldloca.s" or "ldarga" or "ldarga.s" ||
            TryGetInteger(op, out _) || Slot(op, "ldloc") >= 0 || Slot(op, "ldarg") >= 0;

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
                int width = 0;
                int consumed = 0;
                if (next + 1 < ops.Count)
                {
                    if (TryGetInteger(ops[next], out _))
                    {
                        width = ops[next + 1].Name switch { "stind.i1" => 1, "stind.i2" => 2, "stind.i4" => 4, _ => 0 };
                        consumed = 2;
                        if (width == 0 && next + 2 < ops.Count && ops[next + 1].Name is "conv.i8" or "conv.u8" &&
                            ops[next + 2].Name == "stind.i8")
                        {
                            width = 8;
                            consumed = 3;
                        }
                    }
                    else if (ops[next].Name == "ldc.i8" && ops[next + 1].Name == "stind.i8")
                    {
                        width = 8;
                        consumed = 2;
                    }
                    else if (ops[next].Name == "ldc.r4" && ops[next + 1].Name == "stind.r4")
                    {
                        width = 4;
                        consumed = 2;
                    }
                    else if (ops[next].Name == "ldc.r8" && ops[next + 1].Name == "stind.r8")
                    {
                        width = 8;
                        consumed = 2;
                    }
                }
                if (width == 0)
                    throw Invalid("Unsupported stack initializer.");
                if (offset < 0 || offset > extent - width || offset % width != 0)
                    throw Invalid("Stack initializer outside the allocated range.");
                next += consumed;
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
