using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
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
        private readonly HashSet<TypeReferenceHandle> inlineTypes = [];
        private readonly HashSet<MemberReferenceHandle> inlineMembers = [];

        private enum InlineHelper { Element, ReadOnlySpan, Span }

        // Recognize a closed subset of the collection-expression lowering, never an API by
        // name. Track both levels of generic calls. The inner operations must occur only in
        // the recognized helper bodies, and each helper use must belong to a proven local.
        private void ProveInlineArrays()
        {
            if (!metadata.MemberReferences.Any(h => IsRuntimeType(metadata.GetMemberReference(h).Parent, typeof(Unsafe))))
                return;

            var sensitive = new HashSet<int>();
            foreach (var h in metadata.MemberReferences)
            {
                var parent = metadata.GetMemberReference(h).Parent;
                if (IsRuntimeType(parent, typeof(Unsafe)) || IsRuntimeType(parent, typeof(MemoryMarshal)))
                    sensitive.Add(MetadataTokens.GetToken(h));
            }
            var specs = new Dictionary<int, int>();
            for (int i = 1; i <= metadata.GetTableRowCount(TableIndex.MethodSpec); ++i)
            {
                var h = MetadataTokens.MethodSpecificationHandle(i);
                specs.Add(MetadataTokens.GetToken(h), MetadataTokens.GetToken(metadata.GetMethodSpecification(h).Method));
            }

            var helpers = new Dictionary<int, InlineHelper>();
            var inner = new HashSet<int>();
            var owners = new HashSet<TypeDefinitionHandle>();
            foreach (var h in metadata.MethodDefinitions)
            {
                var method = metadata.GetMethodDefinition(h);
                if (method.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                var ops = DecodeLookupInstructions(body.GetILBytes()!);
                if (!ops.Any(i => InlineToken(i) && sensitive.Contains(specs.GetValueOrDefault(i.Value, i.Value)))) continue;
                if (!CheckInlineHelper(method, body, ops, inner, out var kind)) return;
                owners.Add(method.GetDeclaringType());
                helpers.Add(MetadataTokens.GetToken(h), kind);
            }
            if (helpers.Count == 0 || helpers.Values.Distinct().Count() != helpers.Count || owners.Count != 1) return;
            var owner = owners.Single();
            var ownerName = DefinitionTypeName(owner, 0);
            // Friends do not make the buffer operations unsafe by themselves.
            // They do require the complete guarded author closure to exclude
            // external references to this otherwise internal helper type.
            if (!ProveInlineFriendIsolation(ownerName)) return;
            foreach (var h in metadata.MemberReferences)
            {
                var parent = metadata.GetMemberReference(h).Parent;
                if (parent == owner || parent.Kind == HandleKind.MethodDefinition &&
                    helpers.ContainsKey(MetadataTokens.GetToken(parent))) return;
                if (parent.Kind == HandleKind.TypeSpecification)
                {
                    // A member on a constructed declaring type identifies that type
                    // by the generic head. The arguments are checked by the regular
                    // signature scan and are irrelevant to identifying this owner.
                    var blob = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                        continue;
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle)
                        throw Invalid("Invalid generic member parent.");
                    parent = blob.ReadTypeHandle();
                }
                if (parent == owner || parent.Kind == HandleKind.TypeReference &&
                    EvidenceDecoder.Type(parent).Name == ownerName) return;
            }

            var outer = new HashSet<int>();
            // Caller value production can traverse ordinary managed classes.
            // Read the same-image class definitions before checking those uses;
            // delegate collection normally populates this table later.
            ownedReferenceTypes = ReadReferenceTypes(metadata, EvidenceDecoder);
            foreach (var h in metadata.MethodDefinitions)
            {
                var method = metadata.GetMethodDefinition(h);
                if (method.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                var ops = DecodeLookupInstructions(body.GetILBytes()!);
                if (ops.Any(op => op.Operand is OperandType.InlineType or OperandType.InlineTok &&
                    op.Value == MetadataTokens.GetToken(owner))) return;
                if (!ops.Any(i => InlineToken(i) && helpers.ContainsKey(specs.GetValueOrDefault(i.Value, i.Value)))) continue;
                if (!CheckInlineCaller(method, body, ops, helpers, specs, outer))
                {
                    if (!relaxStructuralProofs) return;
                    onRelaxedProof?.Invoke($"[relaxed-proof] inline-array caller {DefinitionTypeName(method.GetDeclaringType(), 0)}::{Identifier(method.Name)}");
                    foreach (var op in ops)
                        if (InlineToken(op) && helpers.ContainsKey(specs.GetValueOrDefault(op.Value, op.Value)))
                            outer.Add(op.Value);
                }
            }
            foreach (var (token, method) in specs)
                if (sensitive.Contains(method) && !inner.Contains(token) || helpers.ContainsKey(method) && !outer.Contains(token))
                    return;
            if (outer.Count == 0) return;
            foreach (var token in inner)
            {
                var member = (MemberReferenceHandle)MetadataTokens.EntityHandle(specs[token]);
                inlineMembers.Add(member);
                inlineTypes.Add((TypeReferenceHandle)metadata.GetMemberReference(member).Parent);
            }
        }

        private static bool InlineToken(LookupInstruction i) => i.Operand is OperandType.InlineMethod or
            OperandType.InlineTok or OperandType.InlineField or OperandType.InlineType;

        private static bool IsInt(Node n) => n is { Kind: NodeKind.Primitive, Name: "System.Int32" };
        private static bool MVar(Node n, string index) => n.Kind == NodeKind.MethodParameter && n.Name == index;
        private static bool RefVar(Node n, string index) =>
            n is { Kind: NodeKind.ByRef, Children: [var item] } && MVar(item, index);

        private bool SpanOf(Node n, Node element, bool writable = false) =>
            n is { Kind: NodeKind.Generic, Children: [var type, var item] } &&
            IsRuntimeType(type, writable ? typeof(Span<>) : typeof(ReadOnlySpan<>)) && item.Same(element);

        private bool CheckInlineHelper(MethodDefinition method, MethodBodyBlock body, List<LookupInstruction> ops,
            HashSet<int> inner, out InlineHelper kind)
        {
            // Some compilers first probe the address for null. The caller proof requires
            // a real initialized local, and the byte read is discarded immediately.
            if (ops is [{ Name: "ldarg.0" }, { Name: "ldind.u1" }, { Name: "pop" }, ..])
                ops = ops.GetRange(3, ops.Count - 3);
            kind = default;
            var owner = metadata.GetTypeDefinition(method.GetDeclaringType());
            if (owner.Attributes != TypeAttributes.Sealed || !IsRuntimeType(owner.BaseType, typeof(object)) ||
                owner.GetGenericParameters().Count != 0 || method.Attributes !=
                    (MethodAttributes.Static | MethodAttributes.Assembly | MethodAttributes.HideBySig) ||
                method.ImplAttributes != MethodImplAttributes.IL || method.GetGenericParameters().Count != 2 ||
                !body.LocalSignature.IsNil || !body.ExceptionRegions.IsEmpty || ops.Count is not (5 or 6) ||
                ops[0].Name != "ldarg.0" || ops[^3].Name != "ldarg.1" || ops[^1].Name != "ret") return false;

            var sig = EvidenceDecoder.Method(method.Signature);
            if (sig.Header != 0x10 || sig.Arity != 2 || sig.Parameters is not [var buffer, var size] ||
                !RefVar(buffer, "0") || !IsInt(size)) return false;
            var t = new Node(NodeKind.MethodParameter, "1", "", []);
            if (RefVar(sig.Return, "1") && ops.Count == 5)
                kind = InlineHelper.Element;
            else if (SpanOf(sig.Return, t) && ops.Count == 6 && Check(ops[1], "AsRef"))
                kind = InlineHelper.ReadOnlySpan;
            else if (SpanOf(sig.Return, t, writable: true) && ops.Count == 5)
                kind = InlineHelper.Span;
            else return false;

            return Check(ops[^4], "As") && Check(ops[^2], kind switch
            {
                InlineHelper.ReadOnlySpan => "CreateReadOnlySpan",
                InlineHelper.Span => "CreateSpan",
                _ => "Add"
            });

            bool Check(LookupInstruction op, string name)
            {
                if (op.Name != "call" || MetadataTokens.EntityHandle(op.Value) is not
                    { Kind: HandleKind.MethodSpecification } token) return false;
                var spec = metadata.GetMethodSpecification((MethodSpecificationHandle)token);
                if (spec.Method.Kind != HandleKind.MemberReference) return false;
                var member = metadata.GetMemberReference((MemberReferenceHandle)spec.Method);
                if (!metadata.StringComparer.Equals(member.Name, name) || !IsRuntimeType(member.Parent,
                    name is "CreateReadOnlySpan" or "CreateSpan" ? typeof(MemoryMarshal) : typeof(Unsafe))) return false;
                var args = EvidenceDecoder.MethodArguments(spec);
                var m = EvidenceDecoder.Method(member.Signature);
                if (m.Header != 0x10 || m.Arity != args.Length || m.Parameters.IsEmpty || !RefVar(m.Parameters[0], "0"))
                    return false;
                inner.Add(op.Value);
                if (name == "As") return args is [var a, var b] && MVar(a, "0") && MVar(b, "1") &&
                    m.Parameters.Length == 1 && RefVar(m.Return, "1");
                if (args is not [var arg]) return false;
                if (name == "AsRef") return MVar(arg, "0") && m.Parameters.Length == 1 && RefVar(m.Return, "0");
                return MVar(arg, "1") && m.Parameters.Length == 2 && IsInt(m.Parameters[1]) &&
                    (name == "Add" ? RefVar(m.Return, "0") :
                        SpanOf(m.Return, m.Parameters[0].Children[0], writable: name == "CreateSpan"));
            }
        }

        private const int MaxInlineElements = 256;

        private int InlineLength(Node buffer, Node element)
        {
            if (buffer is not { Kind: NodeKind.Generic, Children: [var root, var value] } ||
                !value.Same(element) || root.SignatureKind != (byte)SignatureTypeKind.ValueType)
                return 0;
            if (root.DefinitionHandle.IsNil) return RuntimeInlineLength(root);
            var type = metadata.GetTypeDefinition(root.DefinitionHandle);
            if (type.Attributes != (TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit) ||
                !IsRuntimeType(type.BaseType, typeof(ValueType)) || !type.GetLayout().IsDefault ||
                type.GetGenericParameters().Count != 1 || type.GetFields().Count != 1 ||
                type.GetMethods().Count != 0 || type.GetInterfaceImplementations().Count != 0) return 0;
            var field = metadata.GetFieldDefinition(type.GetFields().Single());
            if (field.Attributes != FieldAttributes.Private || field.GetOffset() != -1 ||
                !metadata.GetBlobBytes(field.Signature).AsSpan().SequenceEqual(new byte[] { 6, 0x13, 0 })) return 0;
            return InlineArrayAttributeLength(type);
        }

        private int InlineArrayAttributeLength(TypeDefinition type)
        {
            int length = 0;
            foreach (var h in type.GetCustomAttributes())
            {
                var a = metadata.GetCustomAttribute(h);
                if (a.Constructor.Kind != HandleKind.MemberReference) return 0;
                var ctor = metadata.GetMemberReference((MemberReferenceHandle)a.Constructor);
                if (IsRuntimeType(ctor.Parent, typeof(CompilerGeneratedAttribute))) continue;
                if (length != 0 || !IsRuntimeType(ctor.Parent, typeof(InlineArrayAttribute)) ||
                    !metadata.StringComparer.Equals(ctor.Name, ".ctor") ||
                    !metadata.GetBlobBytes(ctor.Signature).AsSpan().SequenceEqual(new byte[] { 0x20, 1, 1, 8 }))
                    return 0;
                var blob = metadata.GetBlobReader(a.Value);
                if (blob.Length != 8 || blob.ReadUInt16() != 1) return 0;
                length = blob.ReadInt32();
                if (length is < 1 or > MaxInlineElements || blob.ReadUInt16() != 0) return 0;
            }
            return length;
        }

        // A compiler can use a runtime-provided generic buffer instead of emitting a
        // local definition. Inspect the actual bound definition, never an author-supplied
        // file or an inferred capacity from a type name. Do not instantiate attributes.
        private int RuntimeInlineLength(Node root)
        {
            const BindingFlags declared = BindingFlags.DeclaredOnly | BindingFlags.Instance |
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            if (root.Assembly == ownIdentity || privateIdentities.Contains(root.Assembly)) return 0;
            var type = VerifiedRuntimeType(root);
            if (type is null || type.Assembly != typeof(InlineArrayAttribute).Assembly ||
                !type.IsGenericTypeDefinition || type.BaseType != typeof(ValueType) || !type.IsSealed ||
                type.IsByRefLike || type.StructLayoutAttribute is not { Value: LayoutKind.Sequential, Size: 0 } ||
                type.GetGenericArguments() is not [var parameter] || parameter.GenericParameterAttributes != GenericParameterAttributes.None ||
                parameter.GetGenericParameterConstraints().Length != 0 ||
                type.GetFields(declared) is not [{ Attributes: FieldAttributes.Private } field] ||
                field.FieldType != parameter || field.GetRequiredCustomModifiers().Length != 0 ||
                field.GetOptionalCustomModifiers().Length != 0 || type.GetInterfaces().Length != 0 ||
                type.GetMethods(declared).Length != 0 || type.GetConstructors(declared).Length != 0) return 0;

            int length = 0;
            foreach (var attribute in type.GetCustomAttributesData())
            {
                if (attribute.AttributeType != typeof(InlineArrayAttribute)) continue;
                if (length != 0 || attribute.NamedArguments.Count != 0 ||
                    attribute.ConstructorArguments is not [{ Value: int count }] ||
                    count is < 1 or > MaxInlineElements) return 0;
                length = count;
            }
            return length;
        }

        private static int Slot(LookupInstruction i) => i.Name switch
        {
            "ldloc.0" or "stloc.0" => 0,
            "ldloc.1" or "stloc.1" => 1,
            "ldloc.2" or "stloc.2" => 2,
            "ldloc.3" or "stloc.3" => 3,
            "ldloc.s" or "ldloc" or "ldloca.s" or "ldloca" or "stloc" or "stloc.s" => i.Value,
            _ => -1
        };

        private bool CheckInlineCaller(MethodDefinition caller, MethodBodyBlock body, List<LookupInstruction> ops,
            Dictionary<int, InlineHelper> helpers, Dictionary<int, int> specs, HashSet<int> used)
        {
            if (!body.LocalVariablesInitialized || body.LocalSignature.IsNil) return false;
            var exceptionBoundaries = new SortedSet<int>();
            foreach (var region in body.ExceptionRegions)
            {
                if (region.Kind is not (ExceptionRegionKind.Catch or ExceptionRegionKind.Finally)) return false;
                exceptionBoundaries.Add(region.TryOffset);
                exceptionBoundaries.Add(checked(region.TryOffset + region.TryLength));
                exceptionBoundaries.Add(region.HandlerOffset);
                exceptionBoundaries.Add(checked(region.HandlerOffset + region.HandlerLength));
            }
            var signature = metadata.GetStandaloneSignature(body.LocalSignature);
            var locals = DecodeEvidenceLocals(signature);
            var arguments = EvidenceDecoder.Method(caller.Signature).Parameters;
            if ((caller.Attributes & MethodAttributes.Static) == 0)
                arguments = arguments.Insert(0, EvidenceDecoder.Type(caller.GetDeclaringType()) with
                {
                    SignatureKind = (byte)SignatureTypeKind.Class
                });
            var targets = new Dictionary<int, int>();
            var firstUse = new Dictionary<int, int>();
            var lastUse = new Dictionary<int, int>();
            var data = body.GetILBytes()!;
            foreach (var op in ops)
            {
                int local = Slot(op);
                if (local >= 0)
                {
                    firstUse.TryAdd(local, op.Offset);
                    lastUse[local] = op.Offset;
                }
                void Edge(int destination)
                {
                    if (!targets.TryAdd(destination, op.Offset)) targets[destination] = -1;
                }
                if (op.Operand is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget)
                    Edge(op.End + op.Value);
                if (op.Operand == OperandType.InlineSwitch)
                    for (int j = op.Offset + 5; j < op.End; j += 4)
                        Edge(op.End + BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(j)));
            }

            var buffers = new HashSet<int>();
            var spans = new Dictionary<int, (Node Element, bool Writable)>();
            var pending = new SortedDictionary<int, (int End, Node Element)>();
            var staticSpanLocals = new Dictionary<int, Node?>();
            var stackSpanLocals = new Dictionary<int, bool>();
            var staticSpanBranchTargets = targets.Keys.ToHashSet();
            var consumed = new HashSet<int>();
            for (var pos = 0; pos < ops.Count; pos++)
            {
                var op = ops[pos];
                if (!InlineToken(op) || !helpers.TryGetValue(specs.GetValueOrDefault(op.Value, op.Value), out var helper))
                    continue;
                if (op.Name != "call" || !specs.ContainsKey(op.Value) || pos < 4 || helper != InlineHelper.Element) return false;
                var start = pos - 4;
                var slot = Slot(ops[start]);
                if ((uint)slot >= locals.Length || !buffers.Add(slot) ||
                    !Address(ops[start], slot) || ops[start + 1].Name != "initobj") return false;
                var buffer = locals[slot];
                var initialized = EvidenceDecoder.Type(MetadataTokens.EntityHandle(ops[start + 1].Value));
                if (!(initialized.Kind == NodeKind.Named && !initialized.DefinitionHandle.IsNil &&
                    initialized.DefinitionHandle == buffer.DefinitionHandle || SameBuffer(initialized, buffer)) ||
                    firstUse[slot] != ops[start].Offset) return false;
                if (buffer is not { Kind: NodeKind.Generic, Children: [_, var element] })
                {
                    if (!CheckLocalBuffer(start, slot, buffer, out pos)) return false;
                    continue;
                }
                if (!IsInlineElement(element)) return false;
                var length = InlineLength(buffer, element);
                if (length == 0) return false;
                int i = start + 2;
                bool writable = false;
                for (int index = 0; index <= length; index++)
                {
                    if (i + 3 >= ops.Count || !Address(ops[i], slot) || !TryGetInteger(ops[i + 1], out var n) || n != index)
                        return false;
                    var call = ops[i + 2];
                    if (call.Name != "call" || !specs.TryGetValue(call.Value, out var method) ||
                        !helpers.TryGetValue(method, out var kind) ||
                        (kind == InlineHelper.Element) != (index < length)) return false;
                    var spec = metadata.GetMethodSpecification((MethodSpecificationHandle)MetadataTokens.EntityHandle(call.Value));
                    if (EvidenceDecoder.MethodArguments(spec) is not [var b, var e] ||
                        !SameBuffer(b, buffer) || !e.Same(element)) return false;
                    used.Add(call.Value);
                    i += 3;
                    if (kind == InlineHelper.Element)
                    {
                        if (!ConsumeInlineStore(ops, ref i, element, locals, arguments, targets)) return false;
                    }
                    else writable = kind == InlineHelper.Span;
                }
                // Allow a direct by-value consumer or a distinct local whose every use is checked below.
                if (i >= ops.Count) return false;
                if (IsInlineLeaf(ops[i], element, writable))
                {
                    if (!Protect(start, i)) return false;
                    pos = i;
                    continue;
                }
                if (!writable && IsInlineFrameworkConsumer(ops[i], element, out var separator))
                {
                    if (!ProtectConsumer(start, i, separator)) return false;
                    pos = i;
                    continue;
                }
                // The optimizer can initialize a scalar accumulator above the span
                // before spilling the span itself for iteration.
                if (i + 2 < ops.Count && TryGetInteger(ops[i], out _) &&
                    ops[i + 1].Name.StartsWith("stloc", StringComparison.Ordinal) &&
                    (uint)Slot(ops[i + 1]) < locals.Length && IsInt(locals[Slot(ops[i + 1])])) i += 2;
                if (StoreSpan(i, element, writable))
                {
                    if (!Protect(start, i)) return false;
                    pos = i;
                }
                else
                {
                    if (writable) return false;
                    pending.Add(start, (i, element));
                    pos = i - 1;
                }
            }

            foreach (var (start, _) in pending)
            {
                if (consumed.Contains(start)) continue;
                if (!ProtectReaderCall(start, out _)) return false;
            }

            bool ProtectReaderCall(int start, out int end)
            {
                var pushed = new List<(Node Type, bool Span)>();
                end = start;
                for (; end < ops.Count && end - start < 256 && pushed.Count < 32; end++)
                {
                    if (pending.TryGetValue(end, out var next))
                    {
                        pushed.Add((next.Element, true));
                        end = next.End - 1;
                    }
                    else if (ops[end].Name is "ldloc" or "ldloc.s" or "ldloc.0" or "ldloc.1" or "ldloc.2" or "ldloc.3" &&
                        spans.TryGetValue(Slot(ops[end]), out var localSpan) && !localSpan.Writable)
                        pushed.Add((localSpan.Element, true));
                    else if (TryReadDefaultSpan(end, out var empty))
                    {
                        pushed.Add((empty, true));
                        end += 2;
                    }
                    else if (TryReadStackSpanConversion(end, out var stackElement))
                    {
                        pushed.Add((stackElement, true));
                        end++;
                    }
                    else if (TryReadStaticSpanLocal(end, out var staticElement))
                        pushed.Add((staticElement, true));
                    else if (end + 1 < ops.Count &&
                        ReadOwnedValueField(ops[end + 1], InlineLoad(ops[end], locals, arguments)) is { } fieldValue)
                    {
                        pushed.Add((fieldValue, false));
                        end++;
                    }
                    else if (InlineLoad(ops[end], locals, arguments) is { } value && IsReaderValue(value))
                        pushed.Add((value, false));
                    else if (ops[end].Name is "mul" or "add" or "sub" && pushed.Count >= 2 &&
                        !pushed[^1].Span && !pushed[^2].Span && InlineNumber(pushed[^1].Type) is { } number &&
                        number == InlineNumber(pushed[^2].Type))
                        pushed.RemoveAt(pushed.Count - 1);
                    else if (ops[end].Name == "call" && pushed.Count > 0 && !pushed[^1].Span &&
                        MetadataTokens.EntityHandle(ops[end].Value) is { Kind: HandleKind.MethodDefinition } target &&
                        metadata.GetMethodDefinition((MethodDefinitionHandle)target) is var factory &&
                        (factory.Attributes & MethodAttributes.Static) != 0 && EvidenceDecoder.Method(factory.Signature) is
                            { Header: 0, Arity: 0, Parameters: [var input], Return: var output } &&
                        InlineNumber(input) is { } kind && kind == InlineNumber(pushed[^1].Type) && IsRuntimeStruct(output))
                        pushed[^1] = (output, false);
                    else if (TryReadRuntimeValueLocal(end) is { } localValue)
                    {
                        pushed.Add((localValue, false));
                        end++;
                    }
                    else if (CheckRuntimeValueCall(ops[end]) is { Receiver: null, Signature: var call } &&
                        IsReaderValue(call.Return) && call.Parameters.Length <= pushed.Count &&
                        pushed.Skip(pushed.Count - call.Parameters.Length).Zip(call.Parameters)
                            .All(pair => !pair.First.Span && SameReaderValue(pair.First.Type, pair.Second)))
                    {
                        pushed.RemoveRange(pushed.Count - call.Parameters.Length, call.Parameters.Length);
                        pushed.Add((call.Return, false));
                    }
                    else break;
                }
                if (end >= ops.Count || !TryReadOnlySpanConsumer(ops[end], out var parameters)) return false;
                int leading = parameters.Length - pushed.Count;
                if (leading < 0 || leading > start) return false;
                int prefixStart = start - leading;
                if (leading > 0)
                {
                    bool matched = false;
                    for (int begin = start - leading; begin >= Math.Max(0, start - 64); begin--)
                    {
                        int at = begin;
                        if (!ConsumeInlineStore(ops, ref at, RuntimeType(typeof(int)), locals, arguments,
                            new Dictionary<int, int>(targets), start, parameters.Take(leading).ToImmutableArray())) continue;
                        prefixStart = begin; matched = true; break;
                    }
                    if (!matched) return false;
                }
                for (int j = 0; j < parameters.Length; j++)
                {
                    if (j < leading)
                    {
                        continue;
                    }
                    var (value, isSpan) = pushed[j - leading];
                    if (isSpan ? !SpanOf(parameters[j], value) : !(SameReaderValue(value, parameters[j]) ||
                        IsRuntimeStruct(value) && value.Same(parameters[j])))
                        return false;
                }
                return Protect(prefixStart, end);
            }

            Node? TryReadRuntimeValueLocal(int load)
            {
                int slot = Slot(ops[load], "ldloca");
                if ((uint)slot >= locals.Length || load + 1 >= ops.Count ||
                    ResolveValueLayout(locals[slot]) is null ||
                    CheckRuntimeValueCall(ops[load + 1]) is not
                        { Receiver: { } receiver, Signature: { Parameters: [], Return: var result } } ||
                    VerifiedRuntimeType(locals[slot]) is not { } actual ||
                    !ReferenceEquals(actual, VerifiedRuntimeType(receiver)) ||
                    !IsReaderValue(result)) return null;
                return result;
            }


            bool TryReadStackSpanConversion(int load, out Node element)
            {
                element = null!;
                int slot = Slot(ops[load], "ldloc");
                if ((uint)slot >= locals.Length || load + 1 >= ops.Count ||
                    locals[slot] is not { Kind: NodeKind.Generic, Children: [_, var item] } ||
                    InlineAccess(item) is null || ResolveValueLayout(item) is not { } layout ||
                    !SpanOf(locals[slot], item, writable: true) ||
                    SpanMember(ops[load + 1], item) is not { } conversion ||
                    !metadata.StringComparer.Equals(conversion.Name, "op_Implicit")) return false;
                var variable = new Node(NodeKind.TypeParameter, "0", "", []);
                if (EvidenceDecoder.Method(conversion.Signature) is not
                        { Header: 0, Arity: 0, Parameters: [var source], Return: var result } ||
                    !SpanOf(source, variable, writable: true) || !SpanOf(result, variable) ||
                    !(spans.TryGetValue(slot, out var known) && known.Writable && known.Element.Same(item) ||
                      VerifyStackSpanLocal(slot, item, layout.Size, 0))) return false;
                element = item;
                return true;
            }

            MemberReference? SpanMember(LookupInstruction op, Node item, string opcode = "call")
            {
                if (op.Name != opcode || MetadataTokens.EntityHandle(op.Value) is not
                    { Kind: HandleKind.MemberReference } token) return null;
                var member = metadata.GetMemberReference((MemberReferenceHandle)token);
                return member.GetKind() == MemberReferenceKind.Method &&
                    SpanOf(EvidenceDecoder.Type(member.Parent), item, writable: true) ? member : null;
            }

            bool VerifyStackSpanLocal(int slot, Node item, int width, int depth)
            {
                if (depth >= 16 || buffers.Contains(slot) || spans.ContainsKey(slot)) return false;
                if (stackSpanLocals.TryGetValue(slot, out bool proven)) return proven;
                stackSpanLocals.Add(slot, false);
                bool initialized = false;
                for (int i = 0; i < ops.Count; i++)
                {
                    if (Slot(ops[i], "ldloca") == slot &&
                        (i + 1 >= ops.Count || !IsStackSpanReceiver(i, item))) return false;
                    if (Slot(ops[i], "stloc") != slot) continue;
                    if (i == 0 || staticSpanBranchTargets.Contains(ops[i].Offset) ||
                        CrossesExceptionBoundary(ops[i - 1].Offset, ops[i].Offset)) return false;
                    int alias = Slot(ops[i - 1], "ldloc");
                    if ((uint)alias < locals.Length && SpanOf(locals[alias], item, writable: true))
                    {
                        if (!VerifyStackSpanLocal(alias, item, width, depth + 1)) return false;
                    }
                    else if (!IsFixedStackSpanStore(i, item, width)) return false;
                    initialized = true;
                }
                return stackSpanLocals[slot] = initialized;
            }

            bool IsStackSpanReceiver(int address, Node item)
            {
                int call = address + 1;
                if (SpanMember(ops[call], item) is { } length &&
                    metadata.StringComparer.Equals(length.Name, "get_Length") &&
                    EvidenceDecoder.Method(length.Signature) is { Header: 0x20, Arity: 0, Parameters: [], Return: var type } &&
                    IsInt(type)) return !staticSpanBranchTargets.Contains(ops[call].Offset) &&
                        !CrossesExceptionBoundary(ops[address].Offset, ops[call].Offset);
                call = FindSpanIndexCall(ops, call, locals, arguments);
                return call >= 0 && SpanMember(ops[call], item) is { } indexer &&
                    IsInlineItem(indexer, EvidenceDecoder.Method(indexer.Signature), writable: true) &&
                    !CrossesExceptionBoundary(ops[address].Offset, ops[call].Offset) &&
                    !Enumerable.Range(address + 1, call - address).Any(i => staticSpanBranchTargets.Contains(ops[i].Offset));
            }

            bool IsFixedStackSpanStore(int store, Node item, int width)
            {
                // The ordinary localloc verifier still checks the method-wide
                // byte budget, repeated allocations and pointer uses.
                if (trustedDelegateProviders is null || store < 5 ||
                    SpanMember(ops[store - 1], item, "newobj") is not { } constructor ||
                    !metadata.StringComparer.Equals(constructor.Name, ".ctor") ||
                    !metadata.GetBlobBytes(constructor.Signature).AsSpan().SequenceEqual(
                        new byte[] { 0x20, 0x02, 0x01, 0x0f, 0x01, 0x08 }) ||
                    !TryGetInteger(ops[store - 2], out int count) || count < 0 ||
                    ops[store - 3].Name != "localloc" || ops[store - 4].Name != "conv.u" ||
                    !TryGetInteger(ops[store - 5], out int bytes) || bytes < 0 ||
                    (long)count * width != bytes ||
                    CrossesExceptionBoundary(ops[store - 5].Offset, ops[store].Offset)) return false;
                return !Enumerable.Range(store - 4, 4).Any(i => staticSpanBranchTargets.Contains(ops[i].Offset));
            }

            bool TryReadStaticSpanLocal(int load, out Node element)
            {
                element = null!;
                int slot = Slot(ops[load], "ldloc");
                if ((uint)slot >= locals.Length ||
                    locals[slot] is not { Kind: NodeKind.Generic, Children: [_, var item] } ||
                    !SpanOf(locals[slot], item)) return false;
                if (!staticSpanLocals.TryGetValue(slot, out var proven))
                    staticSpanLocals.Add(slot, proven = VerifyStaticSpanLocal(slot, item) ? item : null);
                if (proven is null) return false;
                element = proven;
                return true;
            }

            // A zero-initialized local is either empty or assigned a verified RVA span.
            // Taking its address would leave indirect writes outside this proof.
            bool VerifyStaticSpanLocal(int slot, Node item)
            {
                bool initialized = false;
                for (int i = 0; i < ops.Count; i++)
                {
                    if (Slot(ops[i], "ldloca") == slot) return false;
                    if (Slot(ops[i], "stloc") != slot) continue;
                    if (i < 2 || staticSpanBranchTargets.Contains(ops[i].Offset) ||
                        CrossesExceptionBoundary(ops[i - 2].Offset, ops[i].Offset) ||
                        ops[i - 2].Name != "ldtoken" ||
                        MetadataTokens.EntityHandle(ops[i - 2].Value) is not { Kind: HandleKind.FieldDefinition } field ||
                        ops[i - 1].Name != "call" ||
                        MetadataTokens.EntityHandle(ops[i - 1].Value) is not { Kind: HandleKind.MethodSpecification } spec ||
                        !IsStaticSpanInitializer(data, ops[i - 2].Offset, (FieldDefinitionHandle)field, staticSpanBranchTargets, body.ExceptionRegions) ||
                        EvidenceDecoder.MethodArguments(metadata.GetMethodSpecification((MethodSpecificationHandle)spec))
                            is not [var actual] || !actual.Same(item, SameRuntimeType))
                        return false;
                    initialized = true;
                }
                return initialized;
            }

            bool TryReadDefaultSpan(int start, out Node element)
            {
                element = null!;
                if (start > ops.Count - 3 || Slot(ops[start], "ldloca") is not (>= 0 and var slot) ||
                    (uint)slot >= locals.Length || Slot(ops[start + 2], "ldloc") != slot ||
                    ops[start + 1].Name != "initobj" ||
                    locals[slot] is not { Kind: NodeKind.Generic, Children: [_, var item] } ||
                    !SpanOf(locals[slot], item) || !SameBuffer(locals[slot],
                        EvidenceDecoder.Type(MetadataTokens.EntityHandle(ops[start + 1].Value))))
                    return false;
                element = item;
                return true;
            }

            // No untracked copy, capture or writable reference may leave a recognized expression.
            for (int i = 0; i < ops.Count; i++)
            {
                if (consumed.Contains(i)) continue;
                var slot = Slot(ops[i]);
                if (buffers.Contains(slot)) return false;
                if (!spans.TryGetValue(slot, out var span)) continue;
                var (element, writable) = span;
                if (i + 1 >= ops.Count) return false;
                if (ops[i].Name.StartsWith("ldloc", StringComparison.Ordinal) && !Address(ops[i], slot))
                {
                    if (StoreSpan(i + 1, element, writable) || IsInlineLeaf(ops[i + 1], element, writable))
                    {
                        if (!Protect(i, i + 1)) return false;
                    }
                    else if (!writable && IsInlineFrameworkConsumer(ops[i + 1], element, out var separator))
                    {
                        if (!ProtectConsumer(i, i + 1, separator)) return false;
                    }
                    else
                    {
                        if (!ProtectReaderCall(i, out var end)) return false;
                        i = end;
                        continue;
                    }
                    i++;
                    continue;
                }
                if (!Address(ops[i], slot)) return false;
                // Both sides already have independently proven frame storage.
                // The exact framework CopyTo checks destination length before
                // writing and handles overlapping spans.
                if (i + 2 < ops.Count &&
                    ops[i + 1].Name is "ldloc" or "ldloc.s" or "ldloc.0" or "ldloc.1" or "ldloc.2" or "ldloc.3" &&
                    spans.TryGetValue(Slot(ops[i + 1]), out var destination) && destination.Writable &&
                    destination.Element.Same(element) &&
                    destination.Element.DefinitionHandle == element.DefinitionHandle &&
                    IsInlineCopy(ops[i + 2], element, writable))
                {
                    if (!Protect(i, i + 2)) return false;
                    i += 2;
                    continue;
                }
                if (TryIndexedRead(ops, i, locals, arguments, element, writable, out int last))
                {
                    if (!Protect(i, last)) return false;
                    i = last;
                    continue;
                }
                int j = i + 1;
                while (j < ops.Count && j <= i + 2 && ops[j].Name != "call")
                {
                    var index = Slot(ops[j]);
                    if (!TryGetInteger(ops[j], out _) && !(ops[j].Name.StartsWith("ldloc", StringComparison.Ordinal) &&
                        !Address(ops[j], index) && (uint)index < locals.Length && IsInt(locals[index]))) return false;
                    j++;
                }
                if (j >= ops.Count || ops[j].Name != "call" ||
                    MetadataTokens.EntityHandle(ops[j].Value) is not { Kind: HandleKind.MemberReference } h) return false;
                var member = metadata.GetMemberReference((MemberReferenceHandle)h);
                if (!SpanOf(EvidenceDecoder.Type(member.Parent), element, writable)) return false;
                var m = EvidenceDecoder.Method(member.Signature);
                if (m.Header != 0x20 || m.Arity != 0) return false;
                if (j == i + 1)
                {
                    if (!m.Parameters.IsEmpty || !(metadata.StringComparer.Equals(member.Name, "get_Length") && IsInt(m.Return)
                        || metadata.StringComparer.Equals(member.Name, "get_IsEmpty") &&
                            m.Return is { Kind: NodeKind.Primitive, Name: "System.Boolean" }
                        || metadata.StringComparer.Equals(member.Name, "ToArray") &&
                            m.Return is { Kind: NodeKind.SzArray, Children: [{ Kind: NodeKind.TypeParameter, Name: "0" }] }))
                        return false;
                }
                else if (metadata.StringComparer.Equals(member.Name, "Slice"))
                {
                    if (m.Parameters.Length != j - i - 1 || !m.Parameters.All(IsInt) ||
                        m.Return is not { Kind: NodeKind.Generic, Children: [var spanType,
                            { Kind: NodeKind.TypeParameter, Name: "0" }] } ||
                        !IsRuntimeType(spanType, writable ? typeof(Span<>) : typeof(ReadOnlySpan<>)) ||
                        !StoreSpan(++j, element, writable)) return false;
                }
                else
                {
                    if (j != i + 2 || !IsInlineItem(member, m, writable) || ++j >= ops.Count) return false;
                    if (!ConsumeInlineRead(ops[j], element) && !ReadSpilledItem(ref j, element))
                    {
                        if (ConsumeInlineFormatting(ops, ref j, element))
                            j--;
                        else
                        {
                            if (!writable || !ConsumeInlineStore(ops, ref j, element, locals, arguments, targets)) return false;
                            j--;
                        }
                    }
                }
                if (!Protect(i, j)) return false;
                i = j;
            }
            return buffers.Count > 0;

            // An explicitly declared inline buffer can be read or written by index
            // without constructing a Span. Its initialized local is the only receiver.
            bool CheckLocalBuffer(int start, int slot, Node buffer, out int last)
            {
                last = start;
                if (buffer is not { Kind: NodeKind.Named, SignatureKind: (byte)SignatureTypeKind.ValueType,
                        DefinitionHandle.IsNil: false }) return false;
                var type = metadata.GetTypeDefinition(buffer.DefinitionHandle);
                if (!IsRuntimeType(type.BaseType, typeof(ValueType)) ||
                    (type.Attributes & (TypeAttributes.Sealed | TypeAttributes.LayoutMask)) !=
                        (TypeAttributes.Sealed | TypeAttributes.SequentialLayout) ||
                    !type.GetLayout().IsDefault || type.GetGenericParameters().Count != 0 ||
                    type.GetInterfaceImplementations().Count != 0 || type.GetFields().Count != 1) return false;
                var field = metadata.GetFieldDefinition(type.GetFields().Single());
                if (field.Attributes != FieldAttributes.Private || field.GetOffset() != -1) return false;
                CheckEncodedSignature(field.Signature, SignatureKind.Field);
                var element = field.DecodeSignature(EvidenceDecoder, null);
                if (InlineAccess(element) is null || InlineArrayAttributeLength(type) is not (> 0 and var length)) return false;
                int i = start + 2;
                while (true)
                {
                    if (i + 3 >= ops.Count || !Address(ops[i], slot) ||
                        !TryGetInteger(ops[i + 1], out int index) || (uint)index >= length ||
                        ops[i + 2].Name != "call" || !specs.TryGetValue(ops[i + 2].Value, out var method) ||
                        !helpers.TryGetValue(method, out var kind) || kind != InlineHelper.Element) return false;
                    var spec = metadata.GetMethodSpecification(
                        (MethodSpecificationHandle)MetadataTokens.EntityHandle(ops[i + 2].Value));
                    if (EvidenceDecoder.MethodArguments(spec) is not [var b, var e] ||
                        !SameBuffer(b, buffer) || !e.Same(element)) return false;
                    used.Add(ops[i + 2].Value);
                    bool final = ops[i].Offset == lastUse[slot];
                    i += 3;
                    if (ConsumeInlineRead(ops[i], element)) i++;
                    else if (!ConsumeInlineStore(ops, ref i, element, locals, arguments, targets)) return false;
                    if (final)
                    {
                        last = i - 1;
                        return Protect(start, last);
                    }
                }
            }

            // The local signature alone does not establish readonly use. Require
            // every use to be an immediate by-value read in this protected block.
            bool ReadSpilledItem(ref int index, Node element)
            {
                var store = ops[index];
                int slot = Slot(store);
                if (!store.Name.StartsWith("stloc", StringComparison.Ordinal) || (uint)slot >= locals.Length ||
                    firstUse[slot] != store.Offset || locals[slot] is not { Kind: NodeKind.ByRef, Children: [var item] } ||
                    !item.Same(element) || item.DefinitionHandle != element.DefinitionHandle) return false;
                do
                {
                    if (index + 2 >= ops.Count || Slot(ops[index + 1]) != slot ||
                        ops[index + 1].Name is not ("ldloc" or "ldloc.s" or "ldloc.0" or "ldloc.1" or "ldloc.2" or "ldloc.3")
                        || ops[index + 2].Name != InlineAccess(element)?.Load) return false;
                    index += 2;
                } while (ops[index - 1].Offset != lastUse[slot]);
                return true;
            }

            // The first alias store claims an exactly typed local. Later stores
            // can replace a readonly view with another proven view of that type.
            // Every other use/store of the destination is still audited.
            bool StoreSpan(int index, Node element, bool writable)
            {
                if (index >= ops.Count || !ops[index].Name.StartsWith("stloc", StringComparison.Ordinal)) return false;
                int slot = Slot(ops[index]);
                if ((uint)slot >= locals.Length || !SpanOf(locals[slot], element, writable)) return false;
                if (spans.TryGetValue(slot, out var prior))
                    return !writable && !prior.Writable && prior.Element.Same(element) &&
                        prior.Element.DefinitionHandle == element.DefinitionHandle;
                return firstUse[slot] == ops[index].Offset && spans.TryAdd(slot, (element, writable));
            }

            bool ProtectConsumer(int first, int last, Node? separator)
            {
                if (separator is not null)
                {
                    if (first == 0 || InlineLoad(ops[--first], locals, arguments) is not { } value ||
                        !InlineAssignable(value, separator)) return false;
                }
                return Protect(first, last);
            }

            bool Protect(int first, int last)
            {
                // A handler entry or region exit must never split a sequence that
                // carries an inline-buffer address or span on the evaluation stack.
                if (CrossesExceptionBoundary(ops[first].Offset, ops[last].Offset)) return false;
                for (int i = first; i <= last; i++)
                    if (!consumed.Add(i) || i != first && targets.ContainsKey(ops[i].Offset)) return false;
                return true;
            }

            bool CrossesExceptionBoundary(int first, int last) => first < last && exceptionBoundaries.Count != 0 &&
                exceptionBoundaries.GetViewBetween(first + 1, last).Count != 0;
            static bool Address(LookupInstruction op, int index) => op.Name is "ldloca" or "ldloca.s" && op.Value == index;
            static bool SameBuffer(Node b, Node local) => b.Same(local) &&
                b.DefinitionHandle == local.DefinitionHandle &&
                (b.Kind != NodeKind.Generic || b.Children[0].DefinitionHandle == local.Children[0].DefinitionHandle);
        }

        private bool IsInlineItem(MemberReference member, MethodShape method, bool writable, MetadataReader? reader = null)
        {
            if (method.Header != 0x20 || method.Arity != 0 || !(reader ?? metadata).StringComparer.Equals(member.Name, "get_Item") ||
                method.Parameters is not [var index] || !IsInt(index)) return false;
            return writable
                ? method.Return is { Kind: NodeKind.ByRef, Children: [{ Kind: NodeKind.TypeParameter, Name: "0" }] }
                : method.Return is { Kind: NodeKind.Modified, Children: [var modifier,
                    { Kind: NodeKind.ByRef, Children: [{ Kind: NodeKind.TypeParameter, Name: "0" }] }] } &&
                    ResolvesRuntimeType(modifier.Assembly, typeof(InAttribute));
        }

        private bool IsInlineCopy(LookupInstruction op, Node element, bool writable)
        {
            if (op.Name != "call" || MetadataTokens.EntityHandle(op.Value) is not
                { Kind: HandleKind.MemberReference } handle) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
            if (member.GetKind() != MemberReferenceKind.Method ||
                !metadata.StringComparer.Equals(member.Name, "CopyTo") ||
                !SpanOf(EvidenceDecoder.Type(member.Parent), element, writable)) return false;
            var signature = EvidenceDecoder.Method(member.Signature);
            return signature is { Header: 0x20, Arity: 0, Return.Kind: NodeKind.Primitive, Return.Name: "System.Void",
                Parameters: [var destination] } &&
                SpanOf(destination, new Node(NodeKind.TypeParameter, "0", "", []), writable: true);
        }

        // Inspect the complete body of a direct, same-image static reader. No
        // dispatch, forwarding, stores to shared state, byref returns or recursion.
        private bool IsInlineLeaf(LookupInstruction call, Node element, bool writable)
        {
            if (call.Name != "call" || MetadataTokens.EntityHandle(call.Value) is not
                { Kind: HandleKind.MethodDefinition } handle) return false;
            var method = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
            if ((method.Attributes & (MethodAttributes.Static | MethodAttributes.Virtual | MethodAttributes.PinvokeImpl |
                MethodAttributes.Abstract)) != MethodAttributes.Static || method.ImplAttributes != MethodImplAttributes.IL ||
                method.RelativeVirtualAddress == 0 || method.GetGenericParameters().Count != 0 ||
                metadata.GetTypeDefinition(method.GetDeclaringType()).GetGenericParameters().Count != 0) return false;
            var signature = EvidenceDecoder.Method(method.Signature);
            if (signature.Header != 0 || signature.Arity != 0 || signature.Parameters is not [var parameter] ||
                !SpanOf(parameter, element, writable)) return false;

            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            if (!body.ExceptionRegions.IsEmpty || body.Size > 128) return false;
            var ops = DecodeLookupInstructions(body.GetILBytes()!);
            int i = ops.Count > 0 && ops[0].Name == "nop" ? 1 : 0;
            if (i >= ops.Count || ops[i].Name is not ("ldarga" or "ldarga.s") || ops[i++].Value != 0) return false;
            bool indexed = i < ops.Count && TryGetInteger(ops[i], out _);
            if (indexed) i++;
            if (i >= ops.Count || ops[i].Name != "call" || MetadataTokens.EntityHandle(ops[i++].Value) is not
                { Kind: HandleKind.MemberReference } token) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)token);
            if (!SpanOf(EvidenceDecoder.Type(member.Parent), element, writable)) return false;
            var read = EvidenceDecoder.Method(member.Signature);
            if (indexed)
            {
                if (!IsInlineItem(member, read, writable) || !signature.Return.Same(element) ||
                    InlineAccess(element) is not { } access || i >= ops.Count || ops[i++].Name != access.Load)
                    return false;
            }
            else if (!metadata.StringComparer.Equals(member.Name, "get_Length") ||
                read.Header != 0x20 || read.Arity != 0 || !read.Parameters.IsEmpty ||
                !IsInt(read.Return) || !IsInt(signature.Return)) return false;

            // Debug builds can spill the result and branch to the very next load.
            if (i + 4 == ops.Count)
            {
                int slot = Slot(ops[i]);
                if (!ops[i].Name.StartsWith("stloc", StringComparison.Ordinal) || ops[i + 1].Name is not ("br" or "br.s") ||
                    ops[i + 1].Value != 0 || Slot(ops[i + 2]) != slot ||
                    ops[i + 2].Name is not ("ldloc" or "ldloc.s" or "ldloc.0" or "ldloc.1" or "ldloc.2" or "ldloc.3") ||
                    body.LocalSignature.IsNil) return false;
                var locals = metadata.GetStandaloneSignature(body.LocalSignature);
                var types = DecodeEvidenceLocals(locals);
                if ((uint)slot >= types.Length || !types[slot].Same(signature.Return)) return false;
                i += 3;
            }
            return i + 1 == ops.Count && ops[i].Name == "ret";
        }

        private bool IsInlineElement(Node element) => InlineAccess(element) is not null || InlineEnumAccess(element) is not null ||
            IsInlineReference(element) ||
            element.SignatureKind == (byte)SignatureTypeKind.ValueType &&
            (ResolveValueLayout(element) is not null ||
             element.DefinitionHandle.IsNil && VerifiedRuntimeType(element) is
                { IsValueType: true, IsByRefLike: false, IsGenericType: false, IsPrimitive: false, IsEnum: false });

        private bool SameElement(EntityHandle handle, Node element)
        {
            if (handle.Kind == HandleKind.TypeDefinition)
                return handle == element.DefinitionHandle && !element.DefinitionHandle.IsNil;
            if (handle.Kind != HandleKind.TypeReference) return false;
            var type = EvidenceDecoder.Type(handle);
            return type.Name == element.Name && type.Assembly == element.Assembly;
        }

        private bool ConsumeInlineRead(LookupInstruction op, Node element)
        {
            if (InlineAccess(element) is { } access) return op.Name == access.Load;
            if (InlineEnumAccess(element) is { } enumAccess)
                return op.Name == enumAccess.Load ||
                    op.Name == "ldobj" && SameElement(MetadataTokens.EntityHandle(op.Value), element);
            if (IsInlineReference(element)) return op.Name == "ldind.ref";
            if (op.Name == "ldobj") return SameElement(MetadataTokens.EntityHandle(op.Value), element);
            if (op.Name is not ("call" or "ldfld")) return false;
            var token = MetadataTokens.EntityHandle(op.Value);
            if (op.Name == "ldfld" && token.Kind == HandleKind.FieldDefinition)
            {
                var field = metadata.GetFieldDefinition((FieldDefinitionHandle)token);
                return (field.Attributes & FieldAttributes.Static) == 0 && SameElement(field.GetDeclaringType(), element) &&
                    ResolveValueLayout(element) is not null && ResolveValueLayout(field.DecodeSignature(EvidenceDecoder, null)) is not null;
            }
            if (token is not { Kind: HandleKind.MemberReference } h) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)h);
            if (!SameElement(member.Parent, element)) return false;
            if (op.Name == "ldfld") return Scalar(EvidenceDecoder.Field(member));
            var getter = EvidenceDecoder.Method(member.Signature);
            return getter.Header == 0x20 && getter.Parameters.IsEmpty && Scalar(getter.Return) &&
                metadata.GetString(member.Name).StartsWith("get_", StringComparison.Ordinal);

            static bool Scalar(Node n) => n.Kind == NodeKind.Primitive && n.Name is
                "System.Boolean" or "System.Byte" or "System.SByte" or "System.Char" or "System.Int16" or "System.UInt16"
                or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double";
        }
    }
}
