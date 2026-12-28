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
        private readonly HashSet<TypeReferenceHandle> provenGeneratedRegexTimeoutTypes = [];
        private readonly HashSet<MemberReferenceHandle> provenGeneratedRegexTimeoutMembers = [];
        private readonly HashSet<TypeReferenceHandle> provenOwnAssemblyMetadataTypes = [];
        private readonly HashSet<MemberReferenceHandle> provenOwnAssemblyMetadataMembers = [];
        private readonly HashSet<MemberReferenceHandle> provenOwnAssemblyTypeEnumerationMembers = [];

        // [GeneratedRegex] source-generated helpers read AppContext.GetData("REGEX_DEFAULT_MATCH_TIMEOUT").
        // Prove that EVERY AppContext reference in the image is exclusively this exact literal read.
        private void ProveGeneratedRegexTimeoutReads()
        {
            var appContextTypes = new HashSet<TypeReferenceHandle>();
            var appContextTypeTokens = new HashSet<int>();
            foreach (var tr in metadata.TypeReferences)
            {
                if (!IsRuntimeType(tr, typeof(AppContext))) continue;
                appContextTypes.Add(tr);
                appContextTypeTokens.Add(MetadataTokens.GetToken(tr));
            }
            if (appContextTypes.Count == 0) return;

            var getDataMembers = new HashSet<MemberReferenceHandle>();
            var getDataTokens = new HashSet<int>();
            foreach (var mr in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(mr);
                if (member.Parent.Kind != HandleKind.TypeReference ||
                    !appContextTypes.Contains((TypeReferenceHandle)member.Parent))
                    continue;
                if (member.GetKind() != MemberReferenceKind.Method ||
                    !metadata.StringComparer.Equals(member.Name, "GetData"))
                    return;
                var shape = EvidenceDecoder.Method(member.Signature);
                if (shape is not { Header: 0, Arity: 0, Parameters: [{ Kind: NodeKind.Primitive, Name: "System.String" }],
                        Return: { Kind: NodeKind.Primitive, Name: "System.Object" } })
                    return;
                getDataMembers.Add(mr);
                getDataTokens.Add(MetadataTokens.GetToken(mr));
            }
            if (getDataMembers.Count == 0) return;

            int provenCalls = 0;
            foreach (var mh in metadata.MethodDefinitions)
            {
                var method = metadata.GetMethodDefinition(mh);
                if (method.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                var il = body.GetILBytes()!;
                var ops = DecodeLookupInstructions(il);
                HashSet<int>? entries = null;
                for (int i = 0; i < ops.Count; i++)
                {
                    var op = ops[i];
                    if (op.Operand is OperandType.InlineType or OperandType.InlineTok &&
                        appContextTypeTokens.Contains(op.Value))
                        return;
                    if (op.Operand is OperandType.InlineMethod or OperandType.InlineTok &&
                        getDataTokens.Contains(op.Value))
                    {
                        if (op.Name != "call" || i < 1 || ops[i - 1].Name != "ldstr") return;
                        entries ??= CollectBranchTargets(ops, il, body.ExceptionRegions);
                        if (entries.Contains(op.Offset)) return;
                        var key = metadata.GetUserString(MetadataTokens.UserStringHandle(ops[i - 1].Value));
                        if (!string.Equals(key, "REGEX_DEFAULT_MATCH_TIMEOUT", StringComparison.Ordinal))
                            return;
                        provenCalls++;
                    }
                }
            }
            if (provenCalls == 0) return;
            foreach (var tr in appContextTypes) provenGeneratedRegexTimeoutTypes.Add(tr);
            foreach (var mr in getDataMembers) provenGeneratedRegexTimeoutMembers.Add(mr);
        }

        // Proves typeof(OwnType).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        // (and GetCustomAttribute<AssemblyMetadataAttribute>()). Grants no arbitrary reflection access.
        private void ProveOwnAssemblyMetadataReads()
        {
            var extTypes = new HashSet<TypeReferenceHandle>();
            var extTypeTokens = new HashSet<int>();
            foreach (var tr in metadata.TypeReferences)
            {
                if (!IsRuntimeType(tr, typeof(CustomAttributeExtensions))) continue;
                extTypes.Add(tr);
                extTypeTokens.Add(MetadataTokens.GetToken(tr));
            }
            if (extTypes.Count == 0) return;

            var allowedMembers = new HashSet<MemberReferenceHandle>();
            var allowedMemberTokens = new HashSet<int>();
            foreach (var mr in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(mr);
                if (member.Parent.Kind != HandleKind.TypeReference ||
                    !extTypes.Contains((TypeReferenceHandle)member.Parent))
                    continue;
                if (member.GetKind() != MemberReferenceKind.Method) return;
                var name = metadata.GetString(member.Name);
                if (name is not ("GetCustomAttributes" or "GetCustomAttribute")) return;
                var shape = EvidenceDecoder.Method(member.Signature);
                if (shape is not { Header: 0x10, Arity: 1, Parameters: [var param] } ||
                    VerifiedRuntimeType(param) != typeof(Assembly))
                    return;
                allowedMembers.Add(mr);
                allowedMemberTokens.Add(MetadataTokens.GetToken(mr));
            }
            if (allowedMembers.Count == 0) return;

            // Only MethodSpecs instantiated with System.Reflection.AssemblyMetadataAttribute are allowed.
            var allowedSpecTokens = new HashSet<int>();
            for (int r = 1; r <= metadata.GetTableRowCount(TableIndex.MethodSpec); r++)
            {
                var sh = MetadataTokens.MethodSpecificationHandle(r);
                var spec = metadata.GetMethodSpecification(sh);
                int baseToken = MetadataTokens.GetToken(spec.Method);
                if (!allowedMemberTokens.Contains(baseToken)) continue;
                var args = EvidenceDecoder.MethodArguments(spec);
                if (args.Length != 1 || VerifiedRuntimeType(args[0]) != typeof(AssemblyMetadataAttribute))
                    return;
                allowedSpecTokens.Add(MetadataTokens.GetToken(sh));
            }
            if (allowedSpecTokens.Count == 0) return;

            var getTypeFromHandleTokens = new HashSet<int>();
            var getAssemblyTokens = new HashSet<int>();
            foreach (var mr in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(mr);
                if (member.GetKind() != MemberReferenceKind.Method || !IsRuntimeType(member.Parent, typeof(Type)))
                    continue;
                var name = metadata.GetString(member.Name);
                if (name == "GetTypeFromHandle")
                    getTypeFromHandleTokens.Add(MetadataTokens.GetToken(mr));
                else if (name == "get_Assembly")
                    getAssemblyTokens.Add(MetadataTokens.GetToken(mr));
            }

            int provenCalls = 0;
            foreach (var mh in metadata.MethodDefinitions)
            {
                var method = metadata.GetMethodDefinition(mh);
                if (method.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                var il = body.GetILBytes()!;
                var ops = DecodeLookupInstructions(il);
                HashSet<int>? entries = null;
                for (int i = 0; i < ops.Count; i++)
                {
                    var op = ops[i];
                    if (op.Operand is OperandType.InlineType or OperandType.InlineTok &&
                        extTypeTokens.Contains(op.Value))
                        return;
                    if (op.Operand is OperandType.InlineMethod or OperandType.InlineTok &&
                        allowedMemberTokens.Contains(op.Value))
                        return; // Unspecialized reference to generic method is not allowed.
                    if (op.Operand is OperandType.InlineMethod or OperandType.InlineTok &&
                        allowedSpecTokens.Contains(op.Value))
                    {
                        if (op.Name != "call" || i < 3) return;
                        entries ??= CollectBranchTargets(ops, il, body.ExceptionRegions);
                        if (entries.Contains(ops[i - 2].Offset) || entries.Contains(ops[i - 1].Offset) ||
                            entries.Contains(op.Offset))
                            return;
                        // Expect: ldtoken <OwnTypeDef>; call Type::GetTypeFromHandle; call/callvirt Type::get_Assembly; call GetCustomAttributes<AssemblyMetadataAttribute>
                        if (ops[i - 3].Name != "ldtoken" ||
                            MetadataTokens.EntityHandle(ops[i - 3].Value).Kind != HandleKind.TypeDefinition ||
                            ops[i - 2].Name != "call" || !getTypeFromHandleTokens.Contains(ops[i - 2].Value) ||
                            ops[i - 1].Name is not ("call" or "callvirt") || !getAssemblyTokens.Contains(ops[i - 1].Value))
                            return;
                        provenCalls++;
                    }
                }
            }
            if (provenCalls == 0) return;
            foreach (var tr in extTypes) provenOwnAssemblyMetadataTypes.Add(tr);
            foreach (var mr in allowedMembers) provenOwnAssemblyMetadataMembers.Add(mr);
        }

        // Proves typeof(OwnType).Assembly.GetTypes(). Every Assembly.GetTypes() reference in the
        // image must be preceded by a branch-free ldtoken <OwnType> -> GetTypeFromHandle -> get_Assembly chain.
        private void ProveOwnAssemblyTypeEnumerations()
        {
            var getTypesTokens = new HashSet<int>();
            var getAssemblyTokens = new HashSet<int>();
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (member.GetKind() != MemberReferenceKind.Method) continue;
                var name = metadata.GetString(member.Name);
                if (name is not ("GetTypes" or "get_Assembly")) continue;
                var shape = EvidenceDecoder.Method(member.Signature);
                if (shape is not { Header: 0x20, Arity: 0, Parameters: [] }) continue;
                if (name == "GetTypes" && IsRuntimeType(member.Parent, typeof(Assembly)) &&
                    shape.Return is { Kind: NodeKind.SzArray, Children: [var element] } && IsRuntimeType(element, typeof(Type)))
                    getTypesTokens.Add(MetadataTokens.GetToken(handle));
                else if (name == "get_Assembly" && IsRuntimeType(member.Parent, typeof(Type)) &&
                    IsRuntimeType(shape.Return, typeof(Assembly)))
                    getAssemblyTokens.Add(MetadataTokens.GetToken(handle));
            }
            if (getTypesTokens.Count == 0 || getAssemblyTokens.Count == 0) return;

            var accepted = new HashSet<int>();
            var rejected = new HashSet<int>();
            foreach (var mh in metadata.MethodDefinitions)
            {
                var method = metadata.GetMethodDefinition(mh);
                if (method.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                var il = body.GetILBytes()!;
                signatureWork.Charge(il.Length);
                var ops = DecodeLookupInstructions(il);
                if (!ops.Any(op => getTypesTokens.Contains(op.Value))) continue;
                var entries = CollectBranchTargets(ops, il, body.ExceptionRegions);
                for (int i = 0; i < ops.Count; i++)
                {
                    var op = ops[i];
                    if (op.Operand is not (OperandType.InlineMethod or OperandType.InlineTok) ||
                        !getTypesTokens.Contains(op.Value))
                        continue;
                    bool isValid = op.Name is ("call" or "callvirt") && i >= 3 &&
                        !entries.Contains(ops[i - 2].Offset) &&
                        !entries.Contains(ops[i - 1].Offset) &&
                        !entries.Contains(op.Offset) &&
                        IsOwnTypeFromHandleChain(ops[i - 3], ops[i - 2]) &&
                        ops[i - 1].Name is ("call" or "callvirt") &&
                        getAssemblyTokens.Contains(ops[i - 1].Value);
                    (isValid ? accepted : rejected).Add(op.Value);
                }
            }
            for (int row = 1; row <= metadata.GetTableRowCount(TableIndex.MethodSpec); row++)
                rejected.Add(MetadataTokens.GetToken(metadata.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row)).Method));
            foreach (int token in accepted.Except(rejected))
                provenOwnAssemblyTypeEnumerationMembers.Add((MemberReferenceHandle)MetadataTokens.EntityHandle(token));
        }
    }
}
