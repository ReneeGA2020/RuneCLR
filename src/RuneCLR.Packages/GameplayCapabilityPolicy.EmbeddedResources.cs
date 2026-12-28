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
            var executingAssemblies = new HashSet<int>();
            var resources = new HashSet<int>();
            var resourceNames = new HashSet<int>();
            var current = new HashSet<int>();
            var parameters = new HashSet<int>();
            var sensitive = new HashSet<int>();
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (member.GetKind() != MemberReferenceKind.Method) continue;
                var name = metadata.GetString(member.Name);
                if (name is not ("GetTypeFromHandle" or "get_Assembly" or "GetExecutingAssembly" or
                    "GetManifestResourceStream" or "GetManifestResourceNames" or
                    "GetCurrentMethod" or "GetParameters" or "GetCustomAttributesData" or "get_RawDefaultValue")) continue;
                if (member.Parent.Kind != HandleKind.TypeReference) continue;
                if (!IsRuntimeType(member.Parent, name switch
                {
                    "GetManifestResourceStream" or "GetManifestResourceNames" or "GetExecutingAssembly" => typeof(Assembly),
                    "GetTypeFromHandle" or "get_Assembly" => typeof(Type),
                    "GetCurrentMethod" or "GetParameters" => typeof(MethodBase), _ => typeof(ParameterInfo)
                })) continue;
                var token = MetadataTokens.GetToken(handle);
                var shape = EvidenceDecoder.Method(member.Signature);
                if (shape.Arity != 0) continue;
                if (name == "GetTypeFromHandle" && shape is { Header: 0, Parameters: [var argument] } &&
                    IsRuntimeType(argument, typeof(RuntimeTypeHandle)) && IsRuntimeType(shape.Return, typeof(Type))) types.Add(token);
                if (name == "get_Assembly" && shape is { Header: 32, Parameters: [] } &&
                    IsRuntimeType(shape.Return, typeof(Assembly))) assemblies.Add(token);
                if (name == "GetExecutingAssembly" && shape is { Header: 0, Parameters: [] } &&
                    IsRuntimeType(shape.Return, typeof(Assembly))) executingAssemblies.Add(token);
                if (name == "GetManifestResourceStream" &&
                    shape is { Header: 32, Parameters: [{ Kind: NodeKind.Primitive, Name: "System.String" }] } &&
                    IsRuntimeType(shape.Return, typeof(Stream))) resources.Add(token);
                if (name == "GetManifestResourceNames" &&
                    shape is { Header: 32, Parameters: [] } &&
                    shape.Return is { Kind: NodeKind.SzArray, Children: [{ Kind: NodeKind.Primitive, Name: "System.String" }] })
                    resourceNames.Add(token);
                if (name == "GetCurrentMethod" &&
                    shape is { Header: 0, Parameters: [] } && IsRuntimeType(shape.Return, typeof(MethodBase))) current.Add(token);
                if (name == "GetParameters" &&
                    shape is { Header: 32, Parameters: [] } && IsRuntimeArray(shape.Return, typeof(ParameterInfo))) parameters.Add(token);
                if (shape is { Header: 32, Parameters: [] } &&
                    (name == "get_RawDefaultValue" && shape.Return is { Kind: NodeKind.Primitive, Name: "System.Object" } ||
                    name == "GetCustomAttributesData" && shape.Return is { Kind: NodeKind.Generic, Children: [var list, var item] } &&
                    IsRuntimeType(list, typeof(IList<>)) && IsRuntimeType(item, typeof(CustomAttributeData)))) sensitive.Add(token);
            }
            if (resources.Count + resourceNames.Count + executingAssemblies.Count + sensitive.Count == 0) return;
            bool embeddedOnly = (resources.Count + resourceNames.Count + executingAssemblies.Count) > 0 && AllManifestResourcesAreEmbedded();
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
                        !resources.Contains(op.Value) && !resourceNames.Contains(op.Value) &&
                        !executingAssemblies.Contains(op.Value) && !sensitive.Contains(op.Value)) continue;
                    bool valid;
                    if (executingAssemblies.Contains(op.Value))
                    {
                        valid = embeddedOnly && op.Name == "call";
                    }
                    else if (resources.Contains(op.Value))
                    {
                        valid = embeddedOnly && op.Name == "callvirt" &&
                            HasProvenOwnAssemblyReceiver(ops, index, entries, types, assemblies, executingAssemblies);
                    }
                    else if (resourceNames.Contains(op.Value))
                    {
                        valid = embeddedOnly && op.Name == "callvirt" && index >= 1 && !entries.Contains(ops[index].Offset) &&
                            (IsOwnTypeAssemblyTripleEnd(ops, index - 1, entries, types, assemblies, executingAssemblies) ||
                             TryGetResourceLocalLoad(ops[index - 1], out int nameSlot) &&
                             IsOwnAssemblyLocal(ops, nameSlot, entries, types, assemblies, executingAssemblies));
                    }
                    else
                    {
                        valid = index >= 4 && op.Name == "callvirt";
                        for (int offset = index - 3; valid && offset <= index; offset++) valid = !entries.Contains(ops[offset].Offset);
                        if (valid)
                            valid = ops[index - 4].Name == "call" && current.Contains(ops[index - 4].Value) &&
                                ops[index - 3].Name == "callvirt" && parameters.Contains(ops[index - 3].Value) &&
                                ops[index - 2].Name == "ldc.i4.0" && ops[index - 1].Name == "ldelem.ref" &&
                                SafeOwnParameter(method, op.Value);
                    }
                    (valid ? accepted : rejected).Add(op.Value);
                }
            }
            for (int row = 1; row <= metadata.GetTableRowCount(TableIndex.MethodSpec); row++)
                rejected.Add(MetadataTokens.GetToken(metadata.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row)).Method));
            foreach (int token in accepted.Except(rejected))
                ((resources.Contains(token) || resourceNames.Contains(token) || executingAssemblies.Contains(token))
                    ? provenEmbeddedResourceMembers : provenParameterReads)
                    .Add((MemberReferenceHandle)MetadataTokens.EntityHandle(token));
        }

        private bool AllManifestResourcesAreEmbedded()
        {
            if (metadata.ManifestResources.Count == 0) return true;
            var directory = pe.PEHeaders.CorHeader!.ResourcesDirectory;
            if (directory.Size < 4 || directory.RelativeVirtualAddress <= 0) return false;
            var data = pe.GetSectionData(directory.RelativeVirtualAddress);
            if (data.Length < directory.Size) return false;
            foreach (var handle in metadata.ManifestResources)
            {
                signatureWork.Charge(1);
                var resource = metadata.GetManifestResource(handle);
                if (!resource.Implementation.IsNil || resource.Offset > directory.Size - 4) return false;
                var size = data.GetReader((int)resource.Offset, 4).ReadUInt32();
                if (size > directory.Size - resource.Offset - 4) return false;
            }
            return true;
        }

        private bool HasProvenOwnAssemblyReceiver(List<LookupInstruction> ops, int callIndex, HashSet<int> entries,
            HashSet<int> types, HashSet<int> assemblies, HashSet<int> executingAssemblies)
        {
            if (callIndex < 1 || entries.Contains(ops[callIndex].Offset)) return false;
            for (int start = callIndex - 1; start >= 0; start--)
            {
                signatureWork.Charge(1);
                bool isReceiver = IsOwnTypeAssemblyTripleEnd(ops, start, entries, types, assemblies, executingAssemblies) ||
                    TryGetResourceLocalLoad(ops[start], out int localSlot) &&
                    IsOwnAssemblyLocal(ops, localSlot, entries, types, assemblies, executingAssemblies);
                if (isReceiver && ProvesSingleArgumentAboveReceiver(ops, start + 1, callIndex, entries))
                    return true;
                if (entries.Contains(ops[start].Offset) || !TryResourceArgStackEffect(ops[start], out _, out _))
                    break;
            }
            return false;
        }

        private bool IsOwnTypeAssemblyTripleEnd(List<LookupInstruction> ops, int endIndex, HashSet<int> entries,
            HashSet<int> types, HashSet<int> assemblies, HashSet<int> executingAssemblies)
        {
            if (endIndex >= 0 && ops[endIndex].Name == "call" && executingAssemblies.Contains(ops[endIndex].Value))
                return true;
            if (endIndex < 2 || ops[endIndex].Name != "callvirt" || !assemblies.Contains(ops[endIndex].Value)) return false;
            if (entries.Contains(ops[endIndex].Offset) || entries.Contains(ops[endIndex - 1].Offset)) return false;
            return ops[endIndex - 1].Name == "call" && types.Contains(ops[endIndex - 1].Value) &&
                ops[endIndex - 2].Name == "ldtoken" && OwnTypeToken(ops[endIndex - 2].Value);
        }

        private bool IsOwnAssemblyLocal(List<LookupInstruction> ops, int slot, HashSet<int> entries,
            HashSet<int> types, HashSet<int> assemblies, HashSet<int> executingAssemblies)
        {
            bool assigned = false;
            for (int index = 0; index < ops.Count; index++)
            {
                var op = ops[index];
                if (TryGetResourceLocalAddress(op, out int addrSlot) && addrSlot == slot) return false;
                if (!TryGetResourceLocalStore(op, out int storeSlot) || storeSlot != slot) continue;
                if (index < 1 || entries.Contains(op.Offset) ||
                    !IsOwnTypeAssemblyTripleEnd(ops, index - 1, entries, types, assemblies, executingAssemblies))
                    return false;
                assigned = true;
            }
            return assigned;
        }

        private bool ProvesSingleArgumentAboveReceiver(List<LookupInstruction> ops, int firstArgOp, int callIndex, HashSet<int> entries)
        {
            int depth = 0;
            for (int index = firstArgOp; index < callIndex; index++)
            {
                if (entries.Contains(ops[index].Offset)) return false;
                if (!TryResourceArgStackEffect(ops[index], out int pop, out int push)) return false;
                if (depth < pop) return false;
                depth = depth - pop + push;
            }
            return depth == 1;
        }

        private bool TryResourceArgStackEffect(LookupInstruction op, out int pop, out int push)
        {
            pop = 0; push = 0;
            switch (op.Name)
            {
                case "nop":
                case "constrained.":
                case "readonly.":
                case "volatile.":
                case "unaligned.":
                case "tail.":
                    return true;
                case "ldnull":
                case "ldstr":
                case "ldtoken":
                case "ldftn":
                case "ldc.i4":
                case "ldc.i4.s":
                case "ldc.i4.m1":
                case "ldc.i4.0":
                case "ldc.i4.1":
                case "ldc.i4.2":
                case "ldc.i4.3":
                case "ldc.i4.4":
                case "ldc.i4.5":
                case "ldc.i4.6":
                case "ldc.i4.7":
                case "ldc.i4.8":
                case "ldc.i8":
                case "ldc.r4":
                case "ldc.r8":
                case "ldarg":
                case "ldarg.s":
                case "ldarg.0":
                case "ldarg.1":
                case "ldarg.2":
                case "ldarg.3":
                case "ldarga":
                case "ldarga.s":
                case "ldloc":
                case "ldloc.s":
                case "ldloc.0":
                case "ldloc.1":
                case "ldloc.2":
                case "ldloc.3":
                case "ldloca":
                case "ldloca.s":
                case "ldsfld":
                case "ldsflda":
                    push = 1;
                    return true;
                case "dup":
                    pop = 1; push = 2;
                    return true;
                case "pop":
                case "stloc":
                case "stloc.s":
                case "stloc.0":
                case "stloc.1":
                case "stloc.2":
                case "stloc.3":
                case "starg":
                case "starg.s":
                case "stsfld":
                case "initobj":
                    pop = 1;
                    return true;
                case "ldfld":
                case "ldflda":
                case "ldlen":
                case "box":
                case "unbox":
                case "unbox.any":
                case "castclass":
                case "isinst":
                case "newarr":
                case "ldobj":
                case "neg":
                case "not":
                case "ckfinite":
                case "ldvirtftn":
                case "conv.i1":
                case "conv.i2":
                case "conv.i4":
                case "conv.i8":
                case "conv.u1":
                case "conv.u2":
                case "conv.u4":
                case "conv.u8":
                case "conv.r4":
                case "conv.r8":
                case "conv.r.un":
                case "conv.i":
                case "conv.u":
                case "conv.ovf.i1":
                case "conv.ovf.i2":
                case "conv.ovf.i4":
                case "conv.ovf.i8":
                case "conv.ovf.u1":
                case "conv.ovf.u2":
                case "conv.ovf.u4":
                case "conv.ovf.u8":
                case "conv.ovf.i":
                case "conv.ovf.u":
                case "conv.ovf.i1.un":
                case "conv.ovf.i2.un":
                case "conv.ovf.i4.un":
                case "conv.ovf.i8.un":
                case "conv.ovf.u1.un":
                case "conv.ovf.u2.un":
                case "conv.ovf.u4.un":
                case "conv.ovf.u8.un":
                case "conv.ovf.i.un":
                case "conv.ovf.u.un":
                    pop = 1; push = 1;
                    return true;
                case "stfld":
                case "stobj":
                case "cpobj":
                    pop = 2;
                    return true;
                case "add":
                case "add.ovf":
                case "add.ovf.un":
                case "sub":
                case "sub.ovf":
                case "sub.ovf.un":
                case "mul":
                case "mul.ovf":
                case "mul.ovf.un":
                case "div":
                case "div.un":
                case "rem":
                case "rem.un":
                case "and":
                case "or":
                case "xor":
                case "shl":
                case "shr":
                case "shr.un":
                case "ceq":
                case "cgt":
                case "cgt.un":
                case "clt":
                case "clt.un":
                case "ldelem":
                case "ldelema":
                case "ldelem.i1":
                case "ldelem.u1":
                case "ldelem.i2":
                case "ldelem.u2":
                case "ldelem.i4":
                case "ldelem.u4":
                case "ldelem.i8":
                case "ldelem.i":
                case "ldelem.r4":
                case "ldelem.r8":
                case "ldelem.ref":
                    pop = 2; push = 1;
                    return true;
                case "stelem":
                case "stelem.i1":
                case "stelem.i2":
                case "stelem.i4":
                case "stelem.i8":
                case "stelem.i":
                case "stelem.r4":
                case "stelem.r8":
                case "stelem.ref":
                    pop = 3;
                    return true;
                case "call":
                case "callvirt":
                case "newobj":
                    return TryMethodStackEffect(op.Name == "newobj", op.Value, out pop, out push);
                default:
                    return false;
            }
        }

        private bool TryMethodStackEffect(bool isNewObj, int token, out int pop, out int push)
        {
            pop = 0; push = 0;
            EntityHandle handle;
            try { handle = MetadataTokens.EntityHandle(token); }
            catch (ArgumentException) { return false; }
            if (handle.Kind == HandleKind.MethodSpecification)
                handle = metadata.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
            BlobHandle sig;
            if (handle.Kind == HandleKind.MethodDefinition)
                sig = metadata.GetMethodDefinition((MethodDefinitionHandle)handle).Signature;
            else if (handle.Kind == HandleKind.MemberReference)
            {
                var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (member.GetKind() != MemberReferenceKind.Method) return false;
                sig = member.Signature;
            }
            else
                return false;
            var shape = EvidenceDecoder.Method(sig);
            if ((shape.Header & 0x0f) != 0) return false; // reject varargs/unmanaged calling conventions
            bool hasThis = (shape.Header & 0x20) != 0;
            bool returnsVoid = shape.Return is { Kind: NodeKind.Primitive, Name: "System.Void" };
            if (isNewObj)
            {
                pop = shape.Parameters.Length;
                push = 1;
            }
            else
            {
                pop = shape.Parameters.Length + (hasThis ? 1 : 0);
                push = returnsVoid ? 0 : 1;
            }
            return true;
        }

        private static bool TryGetResourceLocalLoad(LookupInstruction op, out int slot)
        {
            slot = op.Name switch
            {
                "ldloc.0" => 0, "ldloc.1" => 1, "ldloc.2" => 2, "ldloc.3" => 3,
                "ldloc" or "ldloc.s" => op.Value,
                _ => -1
            };
            return slot >= 0;
        }

        private static bool TryGetResourceLocalStore(LookupInstruction op, out int slot)
        {
            slot = op.Name switch
            {
                "stloc.0" => 0, "stloc.1" => 1, "stloc.2" => 2, "stloc.3" => 3,
                "stloc" or "stloc.s" => op.Value,
                _ => -1
            };
            return slot >= 0;
        }

        private static bool TryGetResourceLocalAddress(LookupInstruction op, out int slot)
        {
            slot = op.Name is "ldloca" or "ldloca.s" ? op.Value : -1;
            return slot >= 0;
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
    }
}
