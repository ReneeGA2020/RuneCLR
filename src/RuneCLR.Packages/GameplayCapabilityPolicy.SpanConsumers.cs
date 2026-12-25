using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly Dictionary<EntityHandle, ImmutableArray<Node>> readOnlySpanConsumers = [];
        private int peerConsumerLookups;
        private int peerConsumerBytes;

        private static ReaderKind? ReaderScalar(Node type) => type.Kind == NodeKind.Primitive ? type.Name switch
        {
            "System.Int32" or "System.Boolean" => ReaderKind.Integer,
            "System.Single" or "System.Double" => ReaderKind.Float,
            _ => null
        } : null;

        private bool IsReaderValue(Node type) => ReaderScalar(type) is not null ||
            type.SignatureKind == (byte)SignatureTypeKind.ValueType && ResolveValueLayout(type) is not null;

        private bool SameReaderValue(Node actual, Node expected) =>
            ReaderScalar(expected) is { } scalar ? ReaderScalar(actual) == scalar :
            IsReaderValue(actual) && IsReaderValue(expected) && SameStackValue(actual, expected) ||
            IsScopedOwnReceiver(actual) && IsScopedOwnReceiver(expected) &&
                actual.DefinitionHandle == expected.DefinitionHandle;

        private bool IsScopedOwnReceiver(Node type) =>
            type.Assembly == ownIdentity && !type.DefinitionHandle.IsNil &&
            IsRuntimeType(metadata.GetTypeDefinition(type.DefinitionHandle).BaseType, typeof(object));

        private enum ReaderKind { Integer, Float, SpanAddress, ElementAddress, Value, ValueAddress }
        private readonly record struct ReaderValue(ReaderKind Kind, int Argument = -1, Node? Type = null);

        // Straight-line integer arithmetic above the receiver. The checked indexer
        // consumes exactly one index and its managed address must be read immediately.
        private bool TryIndexedRead(List<LookupInstruction> ops, int start, ImmutableArray<Node> locals,
            ImmutableArray<Node> arguments, Node element, bool writable, out int last)
        {
            last = start;
            int depth = 0;
            for (int j = start + 1; j < ops.Count - 1 && j - start <= 16; j++)
            {
                var op = ops[j];
                if (InlineLoad(op, locals, arguments) is { } value && IsInt(value)) depth++;
                else if (op.Name is "add" or "sub" or "mul" && depth >= 2) depth--;
                else if (op.Name == "dup" && j == start + 1 && Member(ops[j + 1]) is { } length &&
                    metadata.StringComparer.Equals(length.Name, "get_Length") && EvidenceDecoder.Method(length.Signature) is
                        { Header: 0x20, Arity: 0, Parameters: [], Return: var result } && IsInt(result))
                {
                    j++;
                    depth++;
                }
                else
                {
                    last = j + 1;
                    return depth == 1 && Member(op) is { } item &&
                        IsInlineItem(item, EvidenceDecoder.Method(item.Signature), writable) &&
                        (InlineAccess(element) is { } access ? ops[last].Name == access.Load :
                            ops[last].Name == "ldobj" && SameElement(MetadataTokens.EntityHandle(ops[last].Value), element));
                }
            }
            return false;

            MemberReference? Member(LookupInstruction op)
            {
                if (op.Name != "call" || MetadataTokens.EntityHandle(op.Value) is not
                    { Kind: HandleKind.MemberReference } token) return null;
                var member = metadata.GetMemberReference((MemberReferenceHandle)token);
                return member.GetKind() == MemberReferenceKind.Method &&
                    SpanOf(EvidenceDecoder.Type(member.Parent), element, writable) ? member : null;
            }
        }

        private bool TryReadOnlySpanConsumer(LookupInstruction call, out ImmutableArray<Node> parameters)
        {
            parameters = default;
            if (call.Name is not ("call" or "callvirt")) return false;
            var handle = MetadataTokens.EntityHandle(call.Value);
            if (call.Name == "callvirt" && (handle.Kind != HandleKind.MethodDefinition ||
                (metadata.GetMethodDefinition((MethodDefinitionHandle)handle).Attributes &
                    (MethodAttributes.Static | MethodAttributes.Virtual | MethodAttributes.Abstract)) != 0)) return false;
            if (!readOnlySpanConsumers.TryGetValue(handle, out parameters))
            {
                parameters = handle.Kind switch
                {
                    HandleKind.MethodDefinition => CheckLocalSpanConsumer((MethodDefinitionHandle)handle),
                    HandleKind.MethodSpecification => CheckSpecializedSpanConsumer((MethodSpecificationHandle)handle),
                    HandleKind.MemberReference => CheckPeerSpanConsumer((MemberReferenceHandle)handle),
                    _ => default
                };
                readOnlySpanConsumers.Add(handle, parameters);
            }
            return !parameters.IsDefault;
        }

        private ImmutableArray<Node> CheckLocalSpanConsumer(MethodDefinitionHandle handle)
        {
            var reader = CheckReadOnlySpanConsumer(metadata, pe, EvidenceDecoder, handle);
            return reader.IsDefault ? CheckScopedInstanceConsumer(handle) : reader;
        }

        // The ordinary assembly checks still validate effects and writable
        // locals. Here prove the narrower property needed at the call site:
        // none of the incoming readonly spans (or their element addresses)
        // can reach an effect or outlive this call.
        private ImmutableArray<Node> CheckScopedInstanceConsumer(MethodDefinitionHandle handle)
        {
            var method = metadata.GetMethodDefinition(handle);
            if ((method.Attributes & (MethodAttributes.Static | MethodAttributes.Virtual |
                    MethodAttributes.Abstract | MethodAttributes.PinvokeImpl)) != 0 ||
                method.ImplAttributes != MethodImplAttributes.IL || method.RelativeVirtualAddress == 0)
                return default;
            var owner = method.GetDeclaringType();
            if (metadata.GetTypeDefinition(owner).GetGenericParameters().Count != 0) return default;
            var self = EvidenceDecoder.Type(owner) with { SignatureKind = (byte)SignatureTypeKind.Class };
            if (!IsScopedOwnReceiver(self)) return default;
            var signature = EvidenceDecoder.Method(method.Signature);
            if (signature is not { Header: 0x20, Arity: 0, Return.Kind: NodeKind.Primitive, Return.Name: "System.Void" } ||
                signature.Parameters.Length is < 1 or > 16) return default;
            var arguments = signature.Parameters.Insert(0, self);
            var spans = new Dictionary<int, Node>();
            for (int i = 1; i < arguments.Length; ++i)
            {
                if (IsReaderValue(arguments[i]) || IsRuntimeStruct(arguments[i])) continue;
                if (arguments[i] is not { Kind: NodeKind.Generic, Children: [_, var element] } span ||
                    !SpanOf(span, element) || ResolveValueLayout(element) is null) return default;
                spans.Add(i, element);
            }
            if (spans.Count == 0) return default;
            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            if (!body.ExceptionRegions.IsEmpty || body.Size > 2048 ||
                (!body.LocalVariablesInitialized && !body.LocalSignature.IsNil)) return default;
            var bytes = body.GetILBytes()!;
            var locals = body.LocalSignature.IsNil ? [] :
                DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature));
            var ops = DecodeLookupInstructions(bytes);
            var entries = new HashSet<int>();
            foreach (var op in ops)
            {
                if (op.Operand is System.Reflection.Emit.OperandType.InlineBrTarget or
                    System.Reflection.Emit.OperandType.ShortInlineBrTarget) entries.Add(op.End + op.Value);
                if (op.Operand == System.Reflection.Emit.OperandType.InlineSwitch)
                    for (int p = op.Offset + 5; p < op.End; p += 4)
                        entries.Add(op.End + System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(p)));
            }
            for (int i = 0; i < ops.Count; ++i)
            {
                var op = ops[i];
                if (spans.ContainsKey(Slot(op, "ldarg")) || spans.ContainsKey(Slot(op, "starg"))) return default;
                if (!spans.TryGetValue(Slot(op, "ldarga"), out var element)) continue;
                int start = i;
                if (i + 1 >= ops.Count) return default;
                if (IsLength(ops[i + 1], element)) i++;
                else if (i + 2 < ops.Count && Slot(ops[i + 1], "ldloc") is >= 0 and var local &&
                    (uint)local < locals.Length && SpanOf(locals[local], element, writable: true) &&
                    IsInlineCopy(ops[i + 2], element, writable: false))
                    i += 2;
                else if (TryIndexedRead(ops, i, locals, arguments, element, false, out int last)) i = last;
                else if (i + 3 < ops.Count && InlineLoad(ops[i + 1], locals, arguments) is { } index && IsInt(index) &&
                    TryIndex(ops[i + 2], element) && ops[i + 3].Name == "ldfld" &&
                    TryReadElementField(metadata, EvidenceDecoder, element,
                        MetadataTokens.EntityHandle(ops[i + 3].Value), out _))
                    i += 3;
                else if (i + 3 < ops.Count && InlineLoad(ops[i + 1], locals, arguments) is { } subscript && IsInt(subscript) &&
                    TryIndex(ops[i + 2], element) && IsElementValueGetter(ops[i + 3], element)) i += 3;
                else return default;
                for (int j = start + 1; j <= i; j++)
                    if (entries.Contains(ops[j].Offset)) return default;
            }
            return arguments;

            bool IsLength(LookupInstruction op, Node element) =>
                SpanMember(op, element) is { } member &&
                (metadata.StringComparer.Equals(member.Name, "get_Length") || metadata.StringComparer.Equals(member.Name, "get_IsEmpty")) &&
                EvidenceDecoder.Method(member.Signature) is { Header: 0x20, Arity: 0, Parameters: [] } length &&
                (metadata.StringComparer.Equals(member.Name, "get_IsEmpty")
                    ? length.Return is { Kind: NodeKind.Primitive, Name: "System.Boolean" } : IsInt(length.Return));

            bool TryIndex(LookupInstruction op, Node element) =>
                SpanMember(op, element) is { } member &&
                IsInlineItem(member, EvidenceDecoder.Method(member.Signature), writable: false);

            MemberReference? SpanMember(LookupInstruction op, Node element)
            {
                if (op.Name != "call" || MetadataTokens.EntityHandle(op.Value) is not
                    { Kind: HandleKind.MemberReference } target) return null;
                var member = metadata.GetMemberReference((MemberReferenceHandle)target);
                return member.GetKind() == MemberReferenceKind.Method &&
                    SpanOf(EvidenceDecoder.Type(member.Parent), element) ? member : null;
            }
        }

        private bool IsElementValueGetter(LookupInstruction call, Node element)
        {
            if (call.Name != "call" || MetadataTokens.EntityHandle(call.Value) is not { Kind: HandleKind.MethodDefinition } handle) return false;
            var method = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
            if ((method.Attributes & (MethodAttributes.Static | MethodAttributes.Virtual | MethodAttributes.Abstract | MethodAttributes.PinvokeImpl)) != 0 ||
                method.RelativeVirtualAddress == 0 || method.ImplAttributes != MethodImplAttributes.IL ||
                !SameElement(method.GetDeclaringType(), element)) return false;
            var signature = EvidenceDecoder.Method(method.Signature);
            if (signature is not { Header: 0x20, Arity: 0, Parameters: [] } || ResolveValueLayout(signature.Return) is null) return false;
            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            if (!body.ExceptionRegions.IsEmpty || body.Size > 64) return false;
            var ops = DecodeLookupInstructions(body.GetILBytes()!).Where(op => op.Name != "nop").ToArray();
            if (ops is not [{ Name: "ldarg.0" }, { Name: "ldfld", Value: var field }, { Name: "ret" }] ||
                MetadataTokens.EntityHandle(field) is not { Kind: HandleKind.FieldDefinition } fieldHandle) return false;
            var definition = metadata.GetFieldDefinition((FieldDefinitionHandle)fieldHandle);
            return definition.GetDeclaringType() == method.GetDeclaringType() && (definition.Attributes & FieldAttributes.Static) == 0 &&
                SameStackValue(definition.DecodeSignature(EvidenceDecoder, null), signature.Return);
        }

        private ImmutableArray<Node> CheckSpecializedSpanConsumer(MethodSpecificationHandle handle)
        {
            var spec = metadata.GetMethodSpecification(handle);
            if (spec.Method.Kind != HandleKind.MethodDefinition) return default;
            var decoder = EvidenceDecoder;
            var arguments = decoder.MethodArguments(spec);
            if (arguments.Length > 16 || arguments.Any(a => ResolveValueLayout(a) is null)) return default;
            return CheckReadOnlySpanConsumer(metadata, pe, decoder, (MethodDefinitionHandle)spec.Method, arguments);
        }

        private ImmutableArray<Node> CheckPeerSpanConsumer(MemberReferenceHandle handle) =>
            WithPeerMethod(handle, (reader, image, decoder, target) => CheckReadOnlySpanConsumer(reader, image, decoder, target));

        private T? WithPeerMethod<T>(MemberReferenceHandle handle,
            Func<MetadataReader, PEReader, Decoder, MethodDefinitionHandle, T> inspect)
        {
            var reference = metadata.GetMemberReference(handle);
            if (privateConsumerImages is null || privateDelegateDefinitions is null ||
                reference.GetKind() != MemberReferenceKind.Method ||
                reference.Parent.Kind != HandleKind.TypeReference) return default;
            var parent = metadata.GetTypeReference((TypeReferenceHandle)reference.Parent);
            if (parent.ResolutionScope.Kind != HandleKind.AssemblyReference) return default;
            var owner = EvidenceDecoder.Type(reference.Parent);
            if (!privateConsumerImages.TryGetValue(owner.Assembly, out var bytes) ||
                !privateDelegateDefinitions.TryGetValue(owner.Assembly, out var evidence) ||
                ++peerConsumerLookups > 64 ||
                bytes.Length > 4 * ManagedAssemblyInspector.MaximumImageBytes - peerConsumerBytes) return default;
            peerConsumerBytes += bytes.Length;

            // Reuse the exact bytes supplied for this author closure. A reference
            //-only provider, a forwarded type or a dynamically selected body is
            // insufficient evidence.
            var snapshot = bytes.ToArray();
            if (!Convert.ToHexString(SHA256.HashData(snapshot)).Equals(evidence.ImageSha256, StringComparison.OrdinalIgnoreCase))
                return default;
            using var image = new PEReader(new MemoryStream(snapshot, writable: false));
            var reader = image.GetMetadataReader(MetadataReaderOptions.None);
            if (!reader.IsAssembly || reader.AssemblyFiles.Count != 0 ||
                !StringComparer.OrdinalIgnoreCase.Equals(Identity(reader), owner.Assembly))
                return default;
            var decoder = new Decoder(reader, owner.Assembly, signatureWork);
            var declared = EvidenceDecoder.Method(reference.Signature);
            var name = metadata.GetString(reference.Name);
            var typeName = metadata.GetString(parent.Name);
            var typeNamespace = metadata.GetString(parent.Namespace);
            MethodDefinitionHandle target = default;
            bool seenType = false;
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                signatureWork.Charge(0);
                var type = reader.GetTypeDefinition(typeHandle);
                if (!type.GetDeclaringType().IsNil || !reader.StringComparer.Equals(type.Name, typeName) ||
                    !reader.StringComparer.Equals(type.Namespace, typeNamespace)) continue;
                if (seenType || (type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public) return default;
                seenType = true;
                foreach (var candidateHandle in type.GetMethods())
                {
                    signatureWork.Charge(0);
                    var candidate = reader.GetMethodDefinition(candidateHandle);
                    if (!reader.StringComparer.Equals(candidate.Name, name) ||
                        !declared.Same(decoder.Method(candidate.Signature), SameRuntimeType)) continue;
                    if (!target.IsNil || (candidate.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public)
                        return default;
                    target = candidateHandle;
                }
            }
            return target.IsNil ? default : inspect(reader, image, decoder, target);
        }

        // Abstractly execute only by-value operations. A Span address can enter
        // a verified framework accessor, and its element address can only be
        // consumed by a matching load. Neither can be stored or returned.
        private ImmutableArray<Node> CheckReadOnlySpanConsumer(MetadataReader reader, PEReader image, Decoder decoder,
            MethodDefinitionHandle handle, ImmutableArray<Node> methodArguments = default)
        {
            var method = reader.GetMethodDefinition(handle);
            if ((method.Attributes & (MethodAttributes.Static | MethodAttributes.Virtual |
                    MethodAttributes.PinvokeImpl | MethodAttributes.Abstract)) != MethodAttributes.Static ||
                method.ImplAttributes != MethodImplAttributes.IL || method.RelativeVirtualAddress == 0 ||
                method.GetGenericParameters().Count != (methodArguments.IsDefault ? 0 : methodArguments.Length) ||
                reader.GetTypeDefinition(method.GetDeclaringType()).GetGenericParameters().Count != 0)
                return default;
            var shape = decoder.Method(method.Signature).Substitute(default, methodArguments);
            if (shape.Header != (methodArguments.IsDefault ? 0 : 0x10) ||
                shape.Arity != (methodArguments.IsDefault ? 0 : methodArguments.Length) ||
                ReaderScalar(shape.Return) is not { } resultKind ||
                shape.Parameters.Length is < 1 or > 32) return default;
            var elements = new Dictionary<int, Node>();
            for (int i = 0; i < shape.Parameters.Length; i++)
            {
                var parameter = shape.Parameters[i];
                if (IsReaderValue(parameter)) continue;
                if (parameter is not { Kind: NodeKind.Generic, Children: [_, var item] } ||
                    !SpanOf(parameter, item) || ResolveValueLayout(item) is null) return default;
                elements.Add(i, item);
            }
            if (elements.Count == 0) return default;

            var body = image.GetMethodBody(method.RelativeVirtualAddress);
            if (!body.ExceptionRegions.IsEmpty || body.Size > 1024) return default;
            ImmutableArray<Node> localTypes = [];
            if (!body.LocalSignature.IsNil)
            {
                var locals = reader.GetStandaloneSignature(body.LocalSignature);
                BoundedSignature.Check(reader, locals.Signature, SignatureKind.LocalVariables, budget: signatureWork);
                localTypes = locals.DecodeLocalSignature(decoder, null)
                    .Select(t => t.Substitute(default, methodArguments)).ToImmutableArray();
            }
            if (localTypes.Any(t => ReaderScalar(t) is null) || (localTypes.Length != 0 && !body.LocalVariablesInitialized))
                return default;
            var ops = DecodeLookupInstructions(body.GetILBytes()!);
            if (ops.Count is 0 or > 160) return default;
            var indices = Enumerable.Range(0, ops.Count).ToDictionary(i => ops[i].Offset);
            var states = new ReaderValue[]?[ops.Count];
            var queue = new Queue<int>();
            var integer = new ReaderValue(ReaderKind.Integer);
            bool returned = false;
            Offer(0, []);
            while (queue.TryDequeue(out int index))
            {
                var op = ops[index];
                var values = new List<ReaderValue>(states[index]!);
                switch (op.Name)
                {
                    case "nop": break;
                    case "ldarga":
                    case "ldarga.s":
                        if (elements.ContainsKey(op.Value))
                            values.Add(new(ReaderKind.SpanAddress, op.Value));
                        else if ((uint)op.Value < shape.Parameters.Length && IsReaderValue(shape.Parameters[op.Value]) &&
                            ReaderScalar(shape.Parameters[op.Value]) is null)
                            values.Add(new(ReaderKind.ValueAddress, Type: shape.Parameters[op.Value]));
                        else return default;
                        break;
                    case "ldind.i4": case "ldind.r4": case "ldind.r8":
                        if (!Pop(ReaderKind.ElementAddress, out var address) ||
                            InlineAccess(elements[address.Argument]) is not { } elementAccess ||
                            elementAccess.Load != op.Name ||
                            ReaderScalar(elements[address.Argument]) is not { } loadKind) return default;
                        values.Add(new(loadKind));
                        break;
                    case "ldobj":
                        if (!Pop(ReaderKind.ElementAddress, out var objectAddress) ||
                            !decoder.Type(MetadataTokens.EntityHandle(op.Value)).Substitute(default, methodArguments)
                                .Same(elements[objectAddress.Argument]) ||
                            ReaderScalar(elements[objectAddress.Argument]) is not { } objectKind)
                            return default;
                        values.Add(new(objectKind));
                        break;
                    case "ldfld":
                        if (values.Count == 0) return default;
                        var fieldReceiver = values[^1];
                        var fieldOwner = fieldReceiver.Kind switch
                        {
                            ReaderKind.ElementAddress => elements[fieldReceiver.Argument],
                            ReaderKind.Value or ReaderKind.ValueAddress => fieldReceiver.Type,
                            _ => null
                        };
                        if (fieldOwner is null ||
                            !TryReadElementField(reader, decoder, fieldOwner,
                                MetadataTokens.EntityHandle(op.Value), out var fieldKind)) return default;
                        values.RemoveAt(values.Count - 1);
                        values.Add(new(fieldKind));
                        break;
                    case "conv.i4":
                        if (!PopScalar(out _)) return default;
                        values.Add(integer);
                        break;
                    case "conv.r4": case "conv.r8":
                        if (!PopScalar(out _)) return default;
                        values.Add(new(ReaderKind.Float));
                        break;
                    case "add": case "sub": case "mul": case "div": case "rem":
                        if (!PopScalar(out var right) || !Pop(right.Kind, out _)) return default;
                        values.Add(right);
                        break;
                    case "ceq": case "clt": case "cgt":
                        if (!PopScalar(out var compare) || !Pop(compare.Kind, out _)) return default;
                        values.Add(integer);
                        break;
                    case "and": case "or": case "xor":
                        if (!Pop(ReaderKind.Integer, out _) || !Pop(ReaderKind.Integer, out _)) return default;
                        values.Add(integer);
                        break;
                    case "call":
                        if (MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.MemberReference } token)
                            return default;
                        var member = reader.GetMemberReference((MemberReferenceHandle)token);
                        if (member.GetKind() != MemberReferenceKind.Method) return default;
                        var access = decoder.Method(member.Signature);
                        bool item = IsInlineItem(member, access, writable: false, reader);
                        if (item && !Pop(ReaderKind.Integer, out _)) return default;
                        if (!Pop(ReaderKind.SpanAddress, out var receiver) ||
                            !SpanOf(decoder.Type(member.Parent).Substitute(default, methodArguments),
                                elements[receiver.Argument])) return default;
                        if (!item && (!reader.StringComparer.Equals(member.Name, "get_Length") ||
                            access.Header != 0x20 || access.Arity != 0 ||
                            !access.Parameters.IsEmpty || !IsInt(access.Return))) return default;
                        values.Add(item ? new(ReaderKind.ElementAddress, receiver.Argument) : integer);
                        break;
                    case "ret":
                        if (!Pop(resultKind, out _) || values.Count != 0) return default;
                        returned = true;
                        continue;
                    case "brtrue": case "brtrue.s": case "brfalse": case "brfalse.s":
                        if (!Pop(ReaderKind.Integer, out _)) return default;
                        if (!Branch()) return default;
                        break;
                    case "beq": case "beq.s": case "bne.un": case "bne.un.s":
                    case "blt": case "blt.s": case "bge": case "bge.s":
                    case "ble": case "ble.s": case "bgt": case "bgt.s":
                        if (!PopScalar(out var condition) || !Pop(condition.Kind, out _) || !Branch())
                            return default;
                        break;
                    case "br": case "br.s":
                        if (!Branch()) return default;
                        continue;
                    default:
                        int store = Slot(op, "stloc");
                        if (store >= 0)
                        {
                            if ((uint)store >= localTypes.Length || ReaderScalar(localTypes[store]) is not { } kind ||
                                !Pop(kind, out _)) return default;
                        }
                        else
                        {
                            if (InlineLoad(op, localTypes, shape.Parameters) is not { } load ||
                                !IsReaderValue(load)) return default;
                            values.Add(ReaderScalar(load) is { } kind ? new(kind) :
                                new(ReaderKind.Value, Type: load));
                        }
                        break;
                }
                if (!Offer(index + 1, values)) return default;

                bool Branch() => indices.TryGetValue(op.End + op.Value, out int target) && Offer(target, values);

                bool PopScalar(out ReaderValue value)
                {
                    value = default;
                    return values.Count != 0 && values[^1].Kind is ReaderKind.Integer or ReaderKind.Float &&
                        Pop(values[^1].Kind, out value);
                }

                bool Pop(ReaderKind kind, out ReaderValue value)
                {
                    value = values.Count == 0 ? default : values[^1];
                    if (values.Count == 0 || value.Kind != kind) return false;
                    values.RemoveAt(values.Count - 1);
                    return true;
                }
            }
            return returned ? shape.Parameters : default;

            bool Offer(int target, IReadOnlyList<ReaderValue> values)
            {
                if ((uint)target >= ops.Count || values.Count > 32) return false;
                if (states[target] is { } previous) return previous.SequenceEqual(values);
                states[target] = values.ToArray();
                queue.Enqueue(target);
                return true;
            }
        }

        private bool TryReadElementField(MetadataReader reader, Decoder decoder, Node element,
            EntityHandle token, out ReaderKind kind)
        {
            kind = default;
            Node type;
            if (token.Kind == HandleKind.FieldDefinition)
            {
                var field = reader.GetFieldDefinition((FieldDefinitionHandle)token);
                if (element.DefinitionHandle.IsNil || field.GetDeclaringType() != element.DefinitionHandle ||
                    (field.Attributes & FieldAttributes.Static) != 0) return false;
                BoundedSignature.Check(reader, field.Signature, SignatureKind.Field, budget: signatureWork);
                type = field.DecodeSignature(decoder, null);
            }
            else if (token.Kind == HandleKind.MemberReference)
            {
                var field = reader.GetMemberReference((MemberReferenceHandle)token);
                if (field.GetKind() != MemberReferenceKind.Field || VerifiedRuntimeType(element) is not { } actualType ||
                    VerifiedRuntimeType(decoder.Type(field.Parent)) != actualType) return false;
                var definition = actualType.GetField(reader.GetString(field.Name),
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                type = decoder.Field(field);
                if (definition is null || !RuntimeType(definition.FieldType).Same(type)) return false;
            }
            else return false;
            if (ReaderScalar(type) is not { } scalar) return false;
            kind = scalar;
            return true;
        }
    }
}
