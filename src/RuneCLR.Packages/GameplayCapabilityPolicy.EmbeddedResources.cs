using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.PortableExecutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly HashSet<MemberReferenceHandle> provenEmbeddedResourceMembers = [];
        private readonly HashSet<MemberReferenceHandle> provenParameterReads = [];

        private void ProveOwnEmbeddedResourceReads()
        {
            if (!RequiredAuthorReflection.HasActiveAdmissionGuard(apiPolicy)) return;
            var types = new HashSet<int>();
            var assemblies = new HashSet<int>();
            var resources = new HashSet<int>();
            var readers = new HashSet<int>();
            var current = new HashSet<int>();
            var parameters = new HashSet<int>();
            var sensitive = new HashSet<int>();
            var dispose = new HashSet<int>();
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (member.GetKind() != MemberReferenceKind.Method) continue;
                var name = metadata.GetString(member.Name);
                if (name is not ("GetTypeFromHandle" or "get_Assembly" or "GetManifestResourceStream" or ".ctor" or
                    "GetCurrentMethod" or "GetParameters" or "GetCustomAttributesData" or "get_RawDefaultValue" or "Dispose")) continue;
                if (member.Parent.Kind != HandleKind.TypeReference) continue;
                if (!IsRuntimeType(member.Parent, name switch
                {
                    ".ctor" => typeof(StreamReader), "Dispose" => typeof(IDisposable),
                    "GetManifestResourceStream" => typeof(Assembly), "GetTypeFromHandle" or "get_Assembly" => typeof(Type),
                    "GetCurrentMethod" or "GetParameters" => typeof(MethodBase), _ => typeof(ParameterInfo)
                })) continue;
                var token = MetadataTokens.GetToken(handle);
                var shape = EvidenceDecoder.Method(member.Signature);
                if (shape.Arity != 0) continue;
                if (name == "GetTypeFromHandle" && shape is { Header: 0, Parameters: [var argument] } &&
                    IsRuntimeType(argument, typeof(RuntimeTypeHandle)) && IsRuntimeType(shape.Return, typeof(Type))) types.Add(token);
                if (name == "get_Assembly" && shape is { Header: 32, Parameters: [] } &&
                    IsRuntimeType(shape.Return, typeof(Assembly))) assemblies.Add(token);
                if (name == "GetManifestResourceStream" &&
                    shape is { Header: 32, Parameters: [{ Kind: NodeKind.Primitive, Name: "System.String" }] } &&
                    IsRuntimeType(shape.Return, typeof(Stream))) resources.Add(token);
                if (name == ".ctor" &&
                    shape is { Header: 32, Parameters: [var stream], Return: { Kind: NodeKind.Primitive, Name: "System.Void" } } &&
                    IsRuntimeType(stream, typeof(Stream))) readers.Add(token);
                if (name == "Dispose" &&
                    shape is { Header: 32, Parameters: [], Return: { Kind: NodeKind.Primitive, Name: "System.Void" } }) dispose.Add(token);
                if (name == "GetCurrentMethod" &&
                    shape is { Header: 0, Parameters: [] } && IsRuntimeType(shape.Return, typeof(MethodBase))) current.Add(token);
                if (name == "GetParameters" &&
                    shape is { Header: 32, Parameters: [] } && IsRuntimeArray(shape.Return, typeof(ParameterInfo))) parameters.Add(token);
                if (shape is { Header: 32, Parameters: [] } &&
                    (name == "get_RawDefaultValue" && shape.Return is { Kind: NodeKind.Primitive, Name: "System.Object" } ||
                    name == "GetCustomAttributesData" && shape.Return is { Kind: NodeKind.Generic, Children: [var list, var item] } &&
                    IsRuntimeType(list, typeof(IList<>)) && IsRuntimeType(item, typeof(CustomAttributeData)))) sensitive.Add(token);
            }
            if (resources.Count + sensitive.Count == 0) return;
            var accepted = new HashSet<int>();
            var rejected = new HashSet<int>();
            foreach (var handle in metadata.MethodDefinitions)
            {
                var method = metadata.GetMethodDefinition(handle);
                if (method.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                var bytes = body.GetILBytes()!;
                signatureWork.Charge(bytes.Length);
                var ops = DecodeLookupInstructions(bytes);
                var entries = new HashSet<int>();
                foreach (var region in body.ExceptionRegions)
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
                for (int index = 0; index < ops.Count; index++)
                {
                    var op = ops[index];
                    if (op.Operand is not (OperandType.InlineMethod or OperandType.InlineTok) ||
                        !resources.Contains(op.Value) && !sensitive.Contains(op.Value)) continue;
                    bool valid = index >= 4 && op.Name == "callvirt";
                    for (int offset = index - 3; valid && offset <= index; offset++) valid = !entries.Contains(ops[offset].Offset);
                    if (valid && resources.Contains(op.Value))
                        valid = ops[index - 4].Name == "ldtoken" && OwnTypeToken(ops[index - 4].Value) &&
                            ops[index - 3].Name == "call" && types.Contains(ops[index - 3].Value) &&
                            ops[index - 2].Name == "callvirt" && assemblies.Contains(ops[index - 2].Value) &&
                            ops[index - 1].Name == "ldstr" && HasEmbeddedResource(ops[index - 1].Value) &&
                            ReaderConsumes(ops, index + 1, entries, readers, dispose);
                    else if (valid)
                        valid = ops[index - 4].Name == "call" && current.Contains(ops[index - 4].Value) &&
                            ops[index - 3].Name == "callvirt" && parameters.Contains(ops[index - 3].Value) &&
                            ops[index - 2].Name == "ldc.i4.0" && ops[index - 1].Name == "ldelem.ref" &&
                            SafeOwnParameter(method, op.Value);
                    (valid ? accepted : rejected).Add(op.Value);
                }
            }
            for (int row = 1; row <= metadata.GetTableRowCount(TableIndex.MethodSpec); row++)
                rejected.Add(MetadataTokens.GetToken(metadata.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row)).Method));
            foreach (int token in accepted.Except(rejected))
                (resources.Contains(token) ? provenEmbeddedResourceMembers : provenParameterReads).Add((MemberReferenceHandle)MetadataTokens.EntityHandle(token));
        }

        private bool SafeOwnParameter(MethodDefinition method, int token)
        {
            var member = metadata.GetMemberReference((MemberReferenceHandle)MetadataTokens.EntityHandle(token));
            foreach (var handle in method.GetParameters())
            {
                var parameter = metadata.GetParameter(handle);
                if (parameter.SequenceNumber != 1) continue;
                if (metadata.StringComparer.Equals(member.Name, "GetCustomAttributesData")) return true;
                var value = parameter.GetDefaultValue();
                return !value.IsNil && metadata.GetConstant(value).TypeCode is >= ConstantTypeCode.Boolean and <= ConstantTypeCode.String;
            }
            return false;
        }

        private bool ReaderConsumes(List<LookupInstruction> ops, int start, HashSet<int> entries, HashSet<int> readers, HashSet<int> dispose)
        {
            if (start >= ops.Count || entries.Contains(ops[start].Offset)) return false;
            if (ops[start].Name == "newobj") return readers.Contains(ops[start].Value) && ReaderLocal(ops, start + 1, 0, dispose);
            if (start + 8 >= ops.Count || ops[start].Name != "dup" || ops[start + 1].Name is not ("brtrue" or "brtrue.s") ||
                ops[start + 1].End + ops[start + 1].Value != ops[start + 6].Offset || ops[start + 2].Name != "pop" ||
                ops[start + 3].Name != "ldstr" || ops[start + 4].Name != "newobj" || ops[start + 5].Name != "throw" ||
                ops[start + 6].Name != "stloc.0" || ops[start + 7].Name != "ldloc.0" || ops[start + 8].Name != "newobj" ||
                !readers.Contains(ops[start + 8].Value) || entries.Contains(ops[start + 8].Offset) || !ReaderLocal(ops, start + 9, 1, dispose)) return false;
            signatureWork.Charge(ops.Count);
            for (int index = 0; index < ops.Count; index++)
            {
                var op = ops[index];
                if (index == start + 6 || index == start + 7) continue;
                if (op.Name == "stloc.0" || op.Value == 0 && op.Name is "ldloc" or "ldloc.s" or "stloc" or "stloc.s" or "ldloca" or "ldloca.s") return false;
                if (op.Name == "ldloc.0" && (index + 1 >= ops.Count || !(ops[index + 1].Name is "brfalse" or "brfalse.s" ||
                    ops[index + 1].Name == "callvirt" && dispose.Contains(ops[index + 1].Value)))) return false;
            }
            return true;
        }

        private bool ReaderLocal(List<LookupInstruction> ops, int store, int slot, HashSet<int> dispose)
        {
            if (store >= ops.Count || ops[store].Name != "stloc." + slot) return false;
            signatureWork.Charge(ops.Count);
            bool read = false;
            for (int index = 0; index < ops.Count; index++)
            {
                var op = ops[index];
                if (index == store) continue;
                if (op.Name == "stloc." + slot || op.Value == slot && op.Name is "ldloc" or "ldloc.s" or "stloc" or "stloc.s" or "ldloca" or "ldloca.s") return false;
                if (op.Name != "ldloc." + slot) continue;
                if (index + 1 >= ops.Count) return false;
                var use = ops[index + 1];
                if (use.Name is "brfalse" or "brfalse.s" || use.Name == "callvirt" && dispose.Contains(use.Value)) continue;
                if (use.Name == "callvirt" && TextRead(metadata, EvidenceDecoder, use.Value)) read = true;
                else if (use.Name == "call" && ReadsThroughPeer(use.Value)) read = true;
                else return false;
            }
            return read;
        }

        private bool TextRead(MetadataReader reader, Decoder decoder, int token)
        {
            if (MetadataTokens.EntityHandle(token) is not { Kind: HandleKind.MemberReference } handle) return false;
            var member = reader.GetMemberReference((MemberReferenceHandle)handle);
            if (member.Parent.Kind != HandleKind.TypeReference || reader.GetString(member.Name) is not ("ReadLine" or "ReadToEnd")) return false;
            var type = decoder.Type(member.Parent);
            return type.Name is "System.IO.TextReader" or "System.IO.StreamReader" && IsTrustedBclAssembly(type.Assembly) &&
                ResolvesRuntimeType(type.Assembly, type.Name == "System.IO.TextReader" ? typeof(TextReader) : typeof(StreamReader)) &&
                decoder.Method(member.Signature) is { Header: 32, Arity: 0, Parameters: [], Return: { Kind: NodeKind.Primitive, Name: "System.String" } };
        }

        private bool ReadsThroughPeer(int token)
        {
            if (MetadataTokens.EntityHandle(token) is not { Kind: HandleKind.MemberReference } handle) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
            if (member.Parent.Kind != HandleKind.TypeReference) return false;
            var type = EvidenceDecoder.Type(member.Parent);
            var requested = EvidenceDecoder.Method(member.Signature);
            if (requested is not { Header: 0, Arity: 0, Parameters: [var argument] } || !IsRuntimeType(argument, typeof(TextReader)) ||
                privateConsumerImages is null || !privateConsumerImages.TryGetValue(type.Assembly, out var bytes) ||
                privateDelegateDefinitions is null || !privateDelegateDefinitions.TryGetValue(type.Assembly, out var proof)) return false;
            signatureWork.Charge(bytes.Length);
            var snapshot = bytes.ToArray();
            if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(snapshot)).Equals(proof.ImageSha256, StringComparison.OrdinalIgnoreCase)) return false;
            using var image = new PEReader(new MemoryStream(snapshot, false));
            var reader = image.GetMetadataReader(MetadataReaderOptions.None);
            var decoder = new Decoder(reader, type.Assembly, signatureWork);
            bool found = false;
            foreach (var definition in reader.TypeDefinitions)
            {
                if (decoder.Type(definition).Name != type.Name) continue;
                foreach (var candidate in reader.GetTypeDefinition(definition).GetMethods())
                {
                    var method = reader.GetMethodDefinition(candidate);
                    if (!reader.StringComparer.Equals(method.Name, metadata.GetString(member.Name)) || !requested.Same(decoder.Method(method.Signature))) continue;
                    if (found || method.RelativeVirtualAddress == 0 || (method.Attributes & MethodAttributes.Static) == 0) return false;
                    var body = image.GetMethodBody(method.RelativeVirtualAddress);
                    var ops = DecodeLookupInstructions(body.GetILBytes()!);
                    bool read = false;
                    for (int index = 0; index < ops.Count; index++)
                    {
                        var op = ops[index];
                        if (op.Name is "ldarg" or "ldarg.s" or "ldarga" or "ldarga.s" or "starg" or "starg.s" or "jmp" or "arglist") return false;
                        if (op.Name != "ldarg.0") continue;
                        if (index + 1 >= ops.Count || ops[index + 1].Name != "callvirt" || !TextRead(reader, decoder, ops[index + 1].Value)) return false;
                        read = true;
                    }
                    if (!read) return false;
                    found = true;
                }
            }
            return found;
        }

        private bool HasEmbeddedResource(int token)
        {
            if ((token >> 24) != 0x70) return false;
            var name = metadata.GetUserString(MetadataTokens.UserStringHandle(token & 0xffffff));
            if (name.Length == 0 || name.Contains('\0')) return false;
            var directory = pe.PEHeaders.CorHeader!.ResourcesDirectory;
            if (directory.Size < 4 || directory.RelativeVirtualAddress <= 0) return false;
            bool found = false;
            foreach (var handle in metadata.ManifestResources)
            {
                signatureWork.Charge(name.Length);
                var resource = metadata.GetManifestResource(handle);
                if (!metadata.StringComparer.Equals(resource.Name, name)) continue;
                if (found || !resource.Implementation.IsNil || resource.Offset > directory.Size - 4) return false;
                var data = pe.GetSectionData(directory.RelativeVirtualAddress);
                if (data.Length < directory.Size) return false;
                var size = data.GetReader((int)resource.Offset, 4).ReadUInt32();
                if (size > directory.Size - resource.Offset - 4) return false;
                found = true;
            }
            return found;
        }
    }
}
