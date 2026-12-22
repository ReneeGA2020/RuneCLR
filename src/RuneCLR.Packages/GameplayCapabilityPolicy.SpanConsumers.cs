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

        private static bool IsReaderInteger(Node type) => IsInt(type);
        private static bool IsReaderLocal(Node type) => IsReaderInteger(type) ||
            type is { Kind: NodeKind.Primitive, Name: "System.Boolean" };

        private enum ReaderKind { Integer, SpanAddress, ElementAddress }
        private readonly record struct ReaderValue(ReaderKind Kind, int Argument = -1);

        private bool TryReadOnlySpanConsumer(LookupInstruction call, out ImmutableArray<Node> parameters)
        {
            parameters = default;
            if (call.Name != "call") return false;
            var handle = MetadataTokens.EntityHandle(call.Value);
            if (!readOnlySpanConsumers.TryGetValue(handle, out parameters))
            {
                parameters = handle.Kind switch
                {
                    HandleKind.MethodDefinition => CheckReadOnlySpanConsumer(metadata, pe, EvidenceDecoder, (MethodDefinitionHandle)handle),
                    HandleKind.MemberReference => CheckPeerSpanConsumer((MemberReferenceHandle)handle),
                    _ => default
                };
                readOnlySpanConsumers.Add(handle, parameters);
            }
            return !parameters.IsDefault;
        }

        private ImmutableArray<Node> CheckPeerSpanConsumer(MemberReferenceHandle handle)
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
            return target.IsNil ? default : CheckReadOnlySpanConsumer(reader, image, decoder, target);
        }

        // Abstractly execute only by-value operations. A Span address can enter
        // a verified framework accessor, and its element address can only be
        // consumed by a matching load. Neither can be stored or returned.
        private ImmutableArray<Node> CheckReadOnlySpanConsumer(MetadataReader reader, PEReader image, Decoder decoder,
            MethodDefinitionHandle handle)
        {
            var method = reader.GetMethodDefinition(handle);
            if ((method.Attributes & (MethodAttributes.Static | MethodAttributes.Virtual |
                    MethodAttributes.PinvokeImpl | MethodAttributes.Abstract)) != MethodAttributes.Static ||
                method.ImplAttributes != MethodImplAttributes.IL || method.RelativeVirtualAddress == 0 ||
                method.GetGenericParameters().Count != 0 ||
                reader.GetTypeDefinition(method.GetDeclaringType()).GetGenericParameters().Count != 0)
                return default;
            var shape = decoder.Method(method.Signature);
            if (shape.Header != 0 || shape.Arity != 0 || !IsReaderInteger(shape.Return) ||
                shape.Parameters.Length is < 1 or > 32) return default;
            var elements = new Dictionary<int, Node>();
            for (int i = 0; i < shape.Parameters.Length; i++)
            {
                var parameter = shape.Parameters[i];
                if (IsReaderInteger(parameter)) continue;
                if (parameter is not { Kind: NodeKind.Generic, Children: [_, var item] } ||
                    !SpanOf(parameter, item) || !IsReaderInteger(item)) return default;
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
                localTypes = locals.DecodeLocalSignature(decoder, null);
            }
            if (localTypes.Any(t => !IsReaderLocal(t)) || (localTypes.Length != 0 && !body.LocalVariablesInitialized))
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
                        if (!elements.ContainsKey(op.Value)) return default;
                        values.Add(new(ReaderKind.SpanAddress, op.Value));
                        break;
                    case "ldind.i4":
                        if (!Pop(ReaderKind.ElementAddress, out _)) return default;
                        values.Add(integer);
                        break;
                    case "add": case "sub": case "mul": case "div": case "rem":
                    case "and": case "or": case "xor": case "ceq": case "clt": case "cgt":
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
                            !SpanOf(decoder.Type(member.Parent), elements[receiver.Argument])) return default;
                        if (!item && (!reader.StringComparer.Equals(member.Name, "get_Length") ||
                            access.Header != 0x20 || access.Arity != 0 ||
                            !access.Parameters.IsEmpty || !IsReaderInteger(access.Return))) return default;
                        values.Add(item ? new(ReaderKind.ElementAddress, receiver.Argument) : integer);
                        break;
                    case "ret":
                        if (!Pop(ReaderKind.Integer, out _) || values.Count != 0) return default;
                        returned = true;
                        continue;
                    case "brtrue": case "brtrue.s": case "brfalse": case "brfalse.s":
                        if (!Pop(ReaderKind.Integer, out _)) return default;
                        if (!Branch()) return default;
                        break;
                    case "beq": case "beq.s": case "bne.un": case "bne.un.s":
                    case "blt": case "blt.s": case "bge": case "bge.s":
                    case "ble": case "ble.s": case "bgt": case "bgt.s":
                        if (!Pop(ReaderKind.Integer, out _) || !Pop(ReaderKind.Integer, out _) || !Branch())
                            return default;
                        break;
                    case "br": case "br.s":
                        if (!Branch()) return default;
                        continue;
                    default:
                        int store = Slot(op, "stloc");
                        if (store >= 0)
                        {
                            if ((uint)store >= localTypes.Length || !Pop(ReaderKind.Integer, out _)) return default;
                        }
                        else
                        {
                            if (InlineLoad(op, localTypes, shape.Parameters) is not { } load ||
                                !IsReaderLocal(load)) return default;
                            values.Add(integer);
                        }
                        break;
                }
                if (!Offer(index + 1, values)) return default;

                bool Branch() => indices.TryGetValue(op.End + op.Value, out int target) && Offer(target, values);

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
    }
}
