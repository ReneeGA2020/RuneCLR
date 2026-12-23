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
            var identities = new HashSet<int>();
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (member.GetKind() != MemberReferenceKind.Method) continue;
                var name = metadata.GetString(member.Name);
                if (name is not ("get_Module" or "get_ModuleVersionId")) continue;
                var shape = EvidenceDecoder.Method(member.Signature);
                if (shape is not { Header: 0x20, Arity: 0, Parameters: [] }) continue;
                if (name == "get_Module" && IsRuntimeType(member.Parent, typeof(Type)) && IsRuntimeType(shape.Return, typeof(Module)))
                    modules.Add(MetadataTokens.GetToken(handle));
                if (name == "get_ModuleVersionId" && IsRuntimeType(member.Parent, typeof(Module)) && IsRuntimeType(shape.Return, typeof(Guid)))
                    identities.Add(MetadataTokens.GetToken(handle));
            }
            if (modules.Count == 0 || identities.Count == 0) return;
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
                if (!ops.Any(op => modules.Contains(op.Value) || identities.Contains(op.Value))) continue;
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
                    var module = ops[i]; var id = ops[i + 1]; var token = ops[i - 2]; var fromHandle = ops[i - 1];
                    if (module.Name is not ("call" or "callvirt") || !modules.Contains(module.Value) ||
                        id.Name is not ("call" or "callvirt") || !identities.Contains(id.Value) || token.Name != "ldtoken" ||
                        !OwnTypeToken(token.Value) || fromHandle.Name != "call" ||
                        MetadataTokens.EntityHandle(fromHandle.Value) is not { Kind: HandleKind.MemberReference } getTypeHandle)
                        continue;
                    var getType = metadata.GetMemberReference((MemberReferenceHandle)getTypeHandle);
                    var signature = EvidenceDecoder.Method(getType.Signature);
                    if (!metadata.StringComparer.Equals(getType.Name, nameof(System.Type.GetTypeFromHandle)) ||
                        !IsRuntimeType(getType.Parent, typeof(Type)) || signature is not { Header: 0, Arity: 0, Parameters: [var argument] } ||
                        !IsRuntimeType(argument, typeof(RuntimeTypeHandle)) || !IsRuntimeType(signature.Return, typeof(Type)) ||
                        ops.Skip(i - 1).Take(3).Any(op => entries.Contains(op.Offset))) continue;
                    proven.Add(i); proven.Add(i + 1);
                }
                for (int i = 0; i < ops.Count; i++)
                    if (ops[i].Operand is OperandType.InlineMethod or OperandType.InlineTok &&
                        (modules.Contains(ops[i].Value) || identities.Contains(ops[i].Value)))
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
