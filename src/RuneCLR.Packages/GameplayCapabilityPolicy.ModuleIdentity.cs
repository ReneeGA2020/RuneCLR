using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly HashSet<MemberReferenceHandle> provenModuleIdentityMembers = [];
        private readonly HashSet<TypeReferenceHandle> provenModuleIdentityTypes = [];
        private bool decodingModuleIdentity;

        private void ProveOwnModuleIdentityReads()
        {
            if (!RequiredAuthorReflection.HasActiveAdmissionGuard(apiPolicy)) return;
            var modules = new HashSet<int>();
            var assemblies = new HashSet<int>();
            var manifestModules = new HashSet<int>();
            var identities = new HashSet<int>();
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (member.GetKind() != MemberReferenceKind.Method) continue;
                var name = metadata.GetString(member.Name);
                if (name is not ("get_Module" or "get_Assembly" or "get_ManifestModule" or "get_ModuleVersionId")) continue;
                var shape = EvidenceDecoder.Method(member.Signature);
                if (shape is not { Header: 0x20, Arity: 0, Parameters: [] }) continue;
                if (name == "get_Module" && IsRuntimeType(member.Parent, typeof(Type)) && IsRuntimeType(shape.Return, typeof(Module)))
                    modules.Add(MetadataTokens.GetToken(handle));
                if (name == "get_Assembly" && IsRuntimeType(member.Parent, typeof(Type)) && IsRuntimeType(shape.Return, typeof(Assembly)))
                    assemblies.Add(MetadataTokens.GetToken(handle));
                if (name == "get_ManifestModule" && IsRuntimeType(member.Parent, typeof(Assembly)) && IsRuntimeType(shape.Return, typeof(Module)))
                    manifestModules.Add(MetadataTokens.GetToken(handle));
                if (name == "get_ModuleVersionId" && IsRuntimeType(member.Parent, typeof(Module)) && IsRuntimeType(shape.Return, typeof(Guid)))
                    identities.Add(MetadataTokens.GetToken(handle));
            }
            if ((modules.Count == 0 && (assemblies.Count == 0 || manifestModules.Count == 0)) || identities.Count == 0) return;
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
                if (!ops.Any(op => modules.Contains(op.Value) || manifestModules.Contains(op.Value) || identities.Contains(op.Value))) continue;
                var entries = new HashSet<int>();
                foreach (var region in body.ExceptionRegions)
                {
                    entries.Add(region.TryOffset); entries.Add(region.TryOffset + region.TryLength);
                    entries.Add(region.HandlerOffset); entries.Add(region.HandlerOffset + region.HandlerLength);
                    if (region.Kind == ExceptionRegionKind.Filter) entries.Add(region.FilterOffset);
                }
                foreach (var op in ops)
                {
                    signatureWork.Charge(0);
                    if (op.Operand is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget) entries.Add(op.End + op.Value);
                    if (op.Operand == OperandType.InlineSwitch)
                        for (int p = op.Offset + 5; p < op.End; p += 4)
                            entries.Add(op.End + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(p)));
                }
                var proven = new HashSet<int>();
                for (int i = 2; i + 1 < ops.Count; i++)
                {
                    var module = ops[i]; var id = ops[i + 1];
                    if (module.Name is not ("call" or "callvirt") ||
                        id.Name is not ("call" or "callvirt") || !identities.Contains(id.Value))
                        continue;
                    if (modules.Contains(module.Value))
                    {
                        var token = ops[i - 2]; var fromHandle = ops[i - 1];
                        if (!IsOwnTypeFromHandleChain(token, fromHandle) ||
                            ops.Skip(i - 1).Take(3).Any(op => entries.Contains(op.Offset))) continue;
                        proven.Add(i); proven.Add(i + 1);
                    }
                    else if (i >= 3 && manifestModules.Contains(module.Value))
                    {
                        var token = ops[i - 3]; var fromHandle = ops[i - 2]; var asm = ops[i - 1];
                        if (asm.Name is not ("call" or "callvirt") || !assemblies.Contains(asm.Value) ||
                            !IsOwnTypeFromHandleChain(token, fromHandle) ||
                            ops.Skip(i - 2).Take(4).Any(op => entries.Contains(op.Offset))) continue;
                        proven.Add(i); proven.Add(i + 1);
                    }
                }
                for (int i = 0; i < ops.Count; i++)
                    if (ops[i].Operand is OperandType.InlineMethod or OperandType.InlineTok &&
                        (modules.Contains(ops[i].Value) || manifestModules.Contains(ops[i].Value) || identities.Contains(ops[i].Value)))
                        (proven.Contains(i) ? accepted : rejected).Add(ops[i].Value);
            }
            for (int row = 1; row <= metadata.GetTableRowCount(TableIndex.MethodSpec); row++)
                rejected.Add(MetadataTokens.GetToken(metadata.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row)).Method));
            // MemberRefs have no caller. Every actual use of the same token must
            // be a checked chain, including ldftn/ldtoken and duplicate call sites.
            foreach (int token in accepted.Except(rejected))
                provenModuleIdentityMembers.Add((MemberReferenceHandle)MetadataTokens.EntityHandle(token));
            foreach (var handle in metadata.TypeReferences)
                if (IsRuntimeType(handle, typeof(Module)) && provenModuleIdentityMembers.Any(member =>
                    metadata.GetMemberReference(member).Parent == handle)) provenModuleIdentityTypes.Add(handle);
        }

        private bool IsOwnTypeFromHandleChain(LookupInstruction token, LookupInstruction fromHandle)
        {
            if (token.Name != "ldtoken" || !OwnTypeToken(token.Value) || fromHandle.Name != "call" ||
                MetadataTokens.EntityHandle(fromHandle.Value) is not { Kind: HandleKind.MemberReference } getTypeHandle)
                return false;
            var getType = metadata.GetMemberReference((MemberReferenceHandle)getTypeHandle);
            var signature = EvidenceDecoder.Method(getType.Signature);
            return metadata.StringComparer.Equals(getType.Name, nameof(System.Type.GetTypeFromHandle)) &&
                IsRuntimeType(getType.Parent, typeof(Type)) &&
                signature is { Header: 0, Arity: 0, Parameters: [var argument] } &&
                IsRuntimeType(argument, typeof(RuntimeTypeHandle)) &&
                IsRuntimeType(signature.Return, typeof(Type));
        }

        private bool OwnTypeToken(int token)
        {
            var handle = MetadataTokens.EntityHandle(token);
            if (handle.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeSpecification)) return false;
            var type = EvidenceDecoder.Type(handle);
            var root = type.Kind == TrustedDelegateProvider.NodeKind.Generic ? type.Children[0] : type;
            return root.Assembly == ownIdentity && !root.DefinitionHandle.IsNil;
        }
    }
}
