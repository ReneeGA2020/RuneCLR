using System.Buffers.Binary;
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
        private readonly HashSet<MemberReferenceHandle> provenBinderReferences = [];
        private readonly HashSet<TypeReferenceHandle> provenBinderSignatureTypes = [];

        private enum LookupValue : byte
        {
            Unknown, Null, RuntimeType, TypeToken, DefaultBinder, EmptyTypes, IndexTypes, Integer, Zero, String, InstanceFlags
        }

        private readonly record struct LookupInstruction(int Offset, int End, string Name, OperandType Operand, int Value);
        private sealed record LookupState(List<LookupValue> Stack, LookupValue[] Locals)
        {
            internal LookupState Copy() => new([.. Stack], (LookupValue[])Locals.Clone());
        }

        private void ProveDefaultBinderLookups()
        {
            // Discover candidate tokens before checking any IL. A token is marked proven only
            // when every use in the image is proven, including copies of the same member ref.
            var candidates = new HashSet<MemberReferenceHandle>();
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (member.GetKind() != MemberReferenceKind.Method) continue;
                bool property = metadata.StringComparer.Equals(member.Name, "GetProperty");
                if ((property || metadata.StringComparer.Equals(member.Name, "GetConstructor"))
                    && IsRuntimeType(member.Parent, typeof(Type))
                    && (property
                        ? IsLookupSignature(EvidenceDecoder.Method(member.Signature))
                        : IsConstructorLookupSignature(EvidenceDecoder.Method(member.Signature))))
                    candidates.Add(handle);
            }
            if (candidates.Count == 0) return;
            var tokens = candidates.Select(h => MetadataTokens.GetToken(h)).ToHashSet();
            var accepted = new HashSet<int>();
            var rejected = new HashSet<int>();
            foreach (var handle in metadata.MethodDefinitions)
            {
                var method = metadata.GetMethodDefinition(handle);
                if (method.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                if (!ContainsLookupToken(body.GetILReader(), tokens)) continue;
                var instructions = DecodeLookupInstructions(body.GetILBytes()!);
                var uses = instructions.Where(i => i.Operand is OperandType.InlineMethod or OperandType.InlineTok
                    && tokens.Contains(i.Value)).ToArray();
                if (uses.Length == 0) continue;
                if (uses.Any(i => i.Name is not ("call" or "callvirt"))
                    || !ProveLookupBody(instructions, uses, body))
                {
                    foreach (var use in uses) rejected.Add(use.Value);
                    continue;
                }
                foreach (var use in uses) accepted.Add(use.Value);
            }
            for (var row = 1; row <= metadata.GetTableRowCount(TableIndex.MethodSpec); row++)
                rejected.Add(MetadataTokens.GetToken(metadata.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row)).Method));
            foreach (var handle in candidates)
            {
                var token = MetadataTokens.GetToken(handle);
                if (accepted.Contains(token) && !rejected.Contains(token)) provenBinderReferences.Add(handle);
            }
            if (provenBinderReferences.Count == 0) return;
            // Only property lookups accept Type.DefaultBinder. Constructors require a literal null.
            bool hasProperty = provenBinderReferences.Any(h =>
                metadata.StringComparer.Equals(metadata.GetMemberReference(h).Name, "GetProperty"));
            bool hasConstructor = provenBinderReferences.Any(h =>
                metadata.StringComparer.Equals(metadata.GetMemberReference(h).Name, "GetConstructor"));
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (hasProperty && member.GetKind() == MemberReferenceKind.Method && metadata.StringComparer.Equals(member.Name, "get_DefaultBinder")
                    && IsRuntimeType(member.Parent, typeof(Type)) && IsDefaultBinderSignature(EvidenceDecoder.Method(member.Signature)))
                    provenBinderReferences.Add(handle);
            }

            // Only signature types are marked. Members still require the ordinary role decision.
            foreach (var handle in metadata.TypeReferences)
                if (IsRuntimeType(handle, typeof(Binder)) || IsRuntimeType(handle, typeof(ParameterModifier))
                    || hasConstructor && IsRuntimeType(handle, typeof(ConstructorInfo)))
                    provenBinderSignatureTypes.Add(handle);
        }

        private bool IsRuntimeType(EntityHandle handle, Type expected)
        {
            if (!IsFrameworkTypeReference(handle, expected.Namespace!, expected.Name)) return false;
            var reference = metadata.GetTypeReference((TypeReferenceHandle)handle);
            return ResolvesRuntimeType(ReferenceIdentity((AssemblyReferenceHandle)reference.ResolutionScope), expected);
        }

        private bool IsRuntimeType(Node node, Type expected) =>
            node.Kind == NodeKind.Named && node.Name == expected.FullName && IsTrustedBclAssembly(node.Assembly) &&
            node.SignatureKind == (byte)(expected.IsValueType ? SignatureTypeKind.ValueType : SignatureTypeKind.Class) &&
            ResolvesRuntimeType(node.Assembly, expected);

        private bool IsRuntimeArray(Node node, Type element) =>
            node.Kind == NodeKind.SzArray && IsRuntimeType(node.Children[0], element);

        private bool IsLookupSignature(MethodShape method) =>
            method.Header == 0x20 && method.Arity == 0 && method.Parameters is
                [var name, var flags, var binder, var result, var indexes, var modifiers] &&
            name.Kind == NodeKind.Primitive && name.Name == "System.String" &&
            IsRuntimeType(method.Return, typeof(PropertyInfo)) && IsRuntimeType(flags, typeof(BindingFlags)) &&
            IsRuntimeType(binder, typeof(Binder)) && IsRuntimeType(result, typeof(Type)) &&
            IsRuntimeArray(indexes, typeof(Type)) && IsRuntimeArray(modifiers, typeof(ParameterModifier));

        private bool IsConstructorLookupSignature(MethodShape method) =>
            method.Header == 0x20 && method.Arity == 0 && method.Parameters is
                [var flags, var binder, var parameters, var modifiers] &&
            IsRuntimeType(method.Return, typeof(ConstructorInfo)) && IsRuntimeType(flags, typeof(BindingFlags)) &&
            IsRuntimeType(binder, typeof(Binder)) && IsRuntimeArray(parameters, typeof(Type)) &&
            IsRuntimeArray(modifiers, typeof(ParameterModifier));

        private bool IsDefaultBinderSignature(MethodShape signature) =>
            signature.Header == 0 && signature.Arity == 0 && signature.Parameters.IsEmpty && IsRuntimeType(signature.Return, typeof(Binder));

        private bool ContainsLookupToken(BlobReader reader, HashSet<int> tokens)
        {
            while (reader.RemainingBytes > 0)
            {
                ushort code = reader.ReadByte();
                if (code == 0xfe && reader.RemainingBytes > 0) code = (ushort)(0xfe00 | reader.ReadByte());
                if (!GameplayCapabilityOpcodes.TryGet(code, out var opcode))
                    throw Invalid("Invalid IL while checking a default-binder call.");
                if (opcode.Operand == OperandType.InlineSwitch)
                {
                    if (reader.RemainingBytes < 4)
                        throw Invalid("Invalid IL while checking a default-binder call.");
                    var count = reader.ReadInt32();
                    if (count < 0 || count > reader.RemainingBytes / 4)
                        throw Invalid("Invalid IL while checking a default-binder call.");
                    reader.Offset += count * 4;
                    continue;
                }
                var size = opcode.Operand switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod or
                        OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                    _ => -1
                };
                if (size < 0 || size > reader.RemainingBytes)
                    throw Invalid("Invalid IL while checking a default-binder call.");
                if (size == 4 && opcode.Operand is OperandType.InlineMethod or OperandType.InlineTok)
                {
                    if (tokens.Contains(reader.ReadInt32()))
                        return true;
                }
                else if (size > 0)
                {
                    reader.Offset += size;
                }
            }
            return false;
        }

        private List<LookupInstruction> DecodeLookupInstructions(byte[] bytes)
        {
            var result = new List<LookupInstruction>();
            for (var offset = 0; offset < bytes.Length;)
            {
                var start = offset;
                ushort code = bytes[offset++];
                if (code == 0xfe && offset < bytes.Length) code = (ushort)(0xfe00 | bytes[offset++]);
                if (!GameplayCapabilityOpcodes.TryGet(code, out var opcode) ||
                    !TryInstructionSize(code, bytes, offset, out var size) || size > bytes.Length - offset)
                    throw Invalid("Invalid IL while checking a default-binder call.");
                var value = size switch
                {
                    4 => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4)),
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2)),
                    1 when opcode.Operand is OperandType.ShortInlineBrTarget or OperandType.ShortInlineI => (sbyte)bytes[offset],
                    1 => bytes[offset],
                    _ => 0,
                };
                offset += size;
                result.Add(new(start, offset, opcode.Name, opcode.Operand, value));
            }
            return result;
        }

        private enum LookupRegionKind { Outside, Try, Finally }

        private static bool TryGetLookupFinally(MethodBodyBlock body, Dictionary<int, LookupInstruction> program,
            out ExceptionRegion? cleanup)
        {
            cleanup = null;
            if (body.ExceptionRegions.IsEmpty) return true;
            if (body.ExceptionRegions is not [{ Kind: ExceptionRegionKind.Finally } region]) return false;
            var end = body.GetILBytes()!.Length;
            if (region.TryLength <= 0 || region.HandlerLength <= 0 || region.HandlerOffset <= 0 ||
                !program.ContainsKey(region.TryOffset) || !program.ContainsKey(region.HandlerOffset) ||
                (long)region.TryOffset + region.TryLength > region.HandlerOffset ||
                (long)region.HandlerOffset + region.HandlerLength > end)
                return false;
            var tryEnd = region.TryOffset + region.TryLength;
            var handlerEnd = region.HandlerOffset + region.HandlerLength;
            if (!program.ContainsKey(tryEnd) || handlerEnd != end && !program.ContainsKey(handlerEnd)) return false;
            cleanup = region;
            return true;
        }

        private static LookupRegionKind LookupRegion(ExceptionRegion? cleanup, int offset)
        {
            if (cleanup is not { } region) return LookupRegionKind.Outside;
            if ((uint)(offset - region.TryOffset) < (uint)region.TryLength) return LookupRegionKind.Try;
            if ((uint)(offset - region.HandlerOffset) < (uint)region.HandlerLength) return LookupRegionKind.Finally;
            return LookupRegionKind.Outside;
        }

        private Dictionary<int, int> FindIndexTypeInitializers(List<LookupInstruction> instructions, ExceptionRegion? cleanup)
        {
            var result = new Dictionary<int, int>();
            if (instructions.Any(i => i.Operand == OperandType.InlineSwitch)) return result;
            var targets = instructions.Where(i => i.Operand is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget)
                .Select(i => (long)i.End + i.Value).ToHashSet();
            for (var i = 1; i < instructions.Count; i++)
            {
                var start = instructions[i];
                if (start.Name != "newarr" || !TryGetInteger(instructions[i - 1], out var length) ||
                    length <= 0 || length > (instructions.Count - i - 1) / 5 ||
                    !IsRuntimeType(MetadataTokens.EntityHandle(start.Value), typeof(Type)))
                    continue;
                var region = LookupRegion(cleanup, start.Offset);
                var end = i + 1 + length * 5;
                var safe = true;
                for (var slot = 0; slot < length; slot++)
                {
                    var at = i + 1 + slot * 5;
                    if (instructions[at].Name != "dup" ||
                        !TryGetInteger(instructions[at + 1], out var index) || index != slot ||
                        instructions[at + 2].Name != "ldtoken" ||
                        !IsLookupTypeToken(MetadataTokens.EntityHandle(instructions[at + 2].Value)) ||
                        !IsLookupTypeFromHandle(instructions[at + 3]) ||
                        instructions[at + 4].Name != "stelem.ref")
                    {
                        safe = false;
                        break;
                    }
                }
                for (var at = i; safe && at < end; at++)
                    safe = !targets.Contains(instructions[at].Offset) && LookupRegion(cleanup, instructions[at].Offset) == region;
                if (safe && LookupRegion(cleanup, instructions[i - 1].Offset) == region)
                    result.Add(start.Offset, instructions[end - 1].End);
            }
            return result;
        }

        private static bool TryGetInteger(LookupInstruction instruction, out int value)
        {
            value = instruction.Value;
            if (instruction.Name is "ldc.i4" or "ldc.i4.s") return true;
            if (instruction.Name is { Length: 8 } name && name.StartsWith("ldc.i4.", StringComparison.Ordinal)
                && name[7] is >= '0' and <= '8')
            {
                value = name[7] - '0';
                return true;
            }
            return false;
        }

        private static bool IsLookupTypeToken(EntityHandle handle) =>
            handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification;

        private bool IsLookupTypeFromHandle(LookupInstruction instruction)
        {
            if (instruction.Name != "call") return false;
            var handle = MetadataTokens.EntityHandle(instruction.Value);
            if (handle.Kind != HandleKind.MemberReference) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
            return member.GetKind() == MemberReferenceKind.Method && metadata.StringComparer.Equals(member.Name, "GetTypeFromHandle") &&
                IsRuntimeType(member.Parent, typeof(Type)) && IsTypeFromHandleSignature(EvidenceDecoder.Method(member.Signature));
        }

        private bool IsTypeFromHandleSignature(MethodShape signature) =>
            signature.Header == 0 && signature.Arity == 0 && signature.Parameters is [var token] &&
            IsRuntimeType(token, typeof(RuntimeTypeHandle)) && IsRuntimeType(signature.Return, typeof(Type));

        private bool ProveLookupBody(List<LookupInstruction> instructions, LookupInstruction[] uses, MethodBodyBlock body)
        {
            var program = instructions.ToDictionary(i => i.Offset);
            var guarded = uses.Select(i => i.Offset).ToHashSet();
            if (!TryGetLookupFinally(body, program, out var cleanup)) return false;
            var arrays = FindIndexTypeInitializers(instructions, cleanup);
            var states = new Dictionary<int, LookupState>();
            var pending = new Queue<int>();
            var locals = 0;
            if (!body.LocalSignature.IsNil)
            {
                var reader = metadata.GetBlobReader(metadata.GetStandaloneSignature(body.LocalSignature).Signature);
                if (reader.ReadByte() != 0x07 || !reader.TryReadCompressedInteger(out locals) || locals > 1024) return false;
            }
            if (instructions.Count > 8192 || body.MaxStack > 128) return false;
            states.Add(0, new([], new LookupValue[locals]));
            pending.Enqueue(0);
            if (cleanup is { } finallyRegion)
            {
                // An exception can enter finally at any point in the try body.
                states.Add(finallyRegion.HandlerOffset, new([], new LookupValue[locals]));
                pending.Enqueue(finallyRegion.HandlerOffset);
            }
            var remainingSteps = 32768;
            while (pending.TryDequeue(out var offset))
            {
                if (--remainingSteps < 0) return false;
                if (!program.TryGetValue(offset, out var instruction)) return false;
                var state = states[offset].Copy();
                var region = LookupRegion(cleanup, offset);
                if (arrays.TryGetValue(offset, out var initialized))
                {
                    if (state.Stack.Count == 0 || state.Stack[^1] is not (LookupValue.Integer or LookupValue.InstanceFlags) ||
                        state.Stack.Count + 3 > body.MaxStack) return false;
                    state.Stack[^1] = LookupValue.IndexTypes;
                    if (!Follow(initialized, state, fallthrough: true)) return false;
                    continue;
                }
                if (instruction.Name is "leave" or "leave.s")
                {
                    var target = instruction.End + instruction.Value;
                    if (region != LookupRegionKind.Try || LookupRegion(cleanup, target) != LookupRegionKind.Outside ||
                        !Merge(target, new([], new LookupValue[locals]))) return false;
                    continue;
                }
                if (instruction.Name == "endfinally")
                {
                    if (region != LookupRegionKind.Finally || state.Stack.Count != 0) return false;
                    continue;
                }
                if (!ApplyLookupInstruction(instruction, state, guarded.Contains(offset)) || state.Stack.Count > body.MaxStack)
                    return false;
                if (instruction.Name == "ret")
                {
                    if (region != LookupRegionKind.Outside) return false;
                    continue;
                }
                var branch = instruction.Operand is OperandType.ShortInlineBrTarget or OperandType.InlineBrTarget;
                if (branch && !Follow(instruction.End + instruction.Value, state, fallthrough: false)) return false;
                if (instruction.Name is not ("br" or "br.s") && !Follow(instruction.End, state, fallthrough: true)) return false;

                bool Follow(int target, LookupState outgoing, bool fallthrough)
                {
                    var next = LookupRegion(cleanup, target);
                    return (region == next || fallthrough && region == LookupRegionKind.Outside &&
                        next == LookupRegionKind.Try && target == cleanup!.Value.TryOffset && outgoing.Stack.Count == 0)
                        && Merge(target, outgoing);
                }
            }
            return guarded.All(states.ContainsKey);

            bool Merge(int offset, LookupState incoming)
            {
                if (!program.ContainsKey(offset)) return false;
                if (!states.TryGetValue(offset, out var prior))
                {
                    states.Add(offset, incoming.Copy());
                    pending.Enqueue(offset);
                    return true;
                }
                if (prior.Stack.Count != incoming.Stack.Count) return false;
                var changed = false;
                for (var i = 0; i < prior.Stack.Count; i++)
                {
                    var joined = Join(prior.Stack[i], incoming.Stack[i]);
                    if (prior.Stack[i] == joined) continue;
                    prior.Stack[i] = joined;
                    changed = true;
                }
                for (var i = 0; i < prior.Locals.Length; i++)
                {
                    var joined = Join(prior.Locals[i], incoming.Locals[i]);
                    if (prior.Locals[i] == joined) continue;
                    prior.Locals[i] = joined;
                    changed = true;
                }
                if (changed) pending.Enqueue(offset);
                return true;
            }
        }

        private static LookupValue Join(LookupValue left, LookupValue right) =>
            left == right ? left : (left, right) switch
            {
                (LookupValue.Null, LookupValue.DefaultBinder) or (LookupValue.DefaultBinder, LookupValue.Null) => LookupValue.DefaultBinder,
                (LookupValue.Zero or LookupValue.Integer or LookupValue.InstanceFlags,
                    LookupValue.Zero or LookupValue.Integer or LookupValue.InstanceFlags) => LookupValue.Integer,
                (LookupValue.EmptyTypes, LookupValue.IndexTypes) or (LookupValue.IndexTypes, LookupValue.EmptyTypes) => LookupValue.IndexTypes,
                _ => LookupValue.Unknown,
            };

        private bool ApplyLookupInstruction(LookupInstruction instruction, LookupState state, bool guarded)
        {
            var stack = state.Stack;
            var name = instruction.Name;
            var value = instruction.Value;
            switch (name)
            {
                case "nop": case "ret": case "br": case "br.s": return true;
                case "ldnull": stack.Add(LookupValue.Null); return true;
                case "ldstr": stack.Add(LookupValue.String); return true;
                case "ldarg.0": case "ldarg.1": case "ldarg.2": case "ldarg.3":
                case "ldarg": case "ldarg.s": stack.Add(LookupValue.Unknown); return true;
                case "ldc.i4.0": stack.Add(LookupValue.Zero); return true;
                case "ldc.i4": case "ldc.i4.s":
                    stack.Add(value switch
                    {
                        0 => LookupValue.Zero,
                        (int)(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) => LookupValue.InstanceFlags,
                        _ => LookupValue.Integer
                    });
                    return true;
                case "ldc.i4.m1": case "ldc.i4.1": case "ldc.i4.2": case "ldc.i4.3":
                case "ldc.i4.4": case "ldc.i4.5": case "ldc.i4.6": case "ldc.i4.7": case "ldc.i4.8":
                    stack.Add(LookupValue.Integer); return true;
                case "dup":
                    if (stack.Count == 0) return false;
                    stack.Add(stack[^1]); return true;
                case "pop": case "brfalse": case "brfalse.s": case "brtrue": case "brtrue.s":
                    return Pop(1);
                case "ceq": case "cgt": case "cgt.un": case "clt": case "clt.un":
                    if (!Pop(2)) return false;
                    stack.Add(LookupValue.Integer); return true;
                case "ldtoken":
                    stack.Add(IsLookupTypeToken(MetadataTokens.EntityHandle(value))
                        ? LookupValue.TypeToken : LookupValue.Unknown);
                    return true;
                case "newarr":
                    if (stack.Count == 0) return false;
                    var empty = stack[^1] == LookupValue.Zero && IsRuntimeType(MetadataTokens.EntityHandle(value), typeof(Type));
                    stack[^1] = empty ? LookupValue.EmptyTypes : LookupValue.Unknown;
                    return true;
                case "ldsfld":
                    stack.Add(IsEmptyTypesField(MetadataTokens.EntityHandle(value)) ? LookupValue.EmptyTypes : LookupValue.Unknown);
                    return true;
                case "box": case "unbox.any": case "castclass": case "isinst":
                    if (stack.Count == 0) return false;
                    stack[^1] = LookupValue.Unknown;
                    return true;
                case "newobj":
                    return ApplyLookupCall(MetadataTokens.EntityHandle(value), state, false, construct: true);
                case "call": case "callvirt":
                    return ApplyLookupCall(MetadataTokens.EntityHandle(value), state, guarded);
            }
            if (name is "ldloc" or "ldloc.s" or "stloc" or "stloc.s")
                return Local(name[0] == 'l', value);
            if (name.Length == 7 && (name.StartsWith("ldloc.", StringComparison.Ordinal) || name.StartsWith("stloc.", StringComparison.Ordinal)))
                return Local(name[0] == 'l', name[6] - '0');
            return false;

            bool Local(bool load, int index)
            {
                if ((uint)index >= (uint)state.Locals.Length) return false;
                if (load) { stack.Add(state.Locals[index]); return true; }
                if (stack.Count == 0) return false;
                state.Locals[index] = stack[^1];
                return Pop(1);
            }

            bool Pop(int count)
            {
                if (stack.Count < count) return false;
                stack.RemoveRange(stack.Count - count, count);
                return true;
            }
        }

        private static void ForgetIndexTypes(LookupState state)
        {
            // A call outside the verified lookup can retain or mutate an array. Drop all
            // nonempty-array facts, including aliases in locals. Empty arrays have no slots.
            for (var i = 0; i < state.Stack.Count; i++)
                if (state.Stack[i] == LookupValue.IndexTypes) state.Stack[i] = LookupValue.Unknown;
            for (var i = 0; i < state.Locals.Length; i++)
                if (state.Locals[i] == LookupValue.IndexTypes) state.Locals[i] = LookupValue.Unknown;
        }

        private bool IsEmptyTypesField(EntityHandle handle)
        {
            if (handle.Kind != HandleKind.MemberReference) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
            return member.GetKind() == MemberReferenceKind.Field && metadata.StringComparer.Equals(member.Name, "EmptyTypes") &&
                IsRuntimeType(member.Parent, typeof(Type)) && IsRuntimeArray(EvidenceDecoder.Field(member), typeof(Type));
        }

        private bool ApplyLookupCall(EntityHandle handle, LookupState state, bool guarded, bool construct = false)
        {
            var stack = state.Stack;
            var methodSpec = handle.Kind == HandleKind.MethodSpecification
                ? metadata.GetMethodSpecification((MethodSpecificationHandle)handle) : default;
            var target = handle.Kind == HandleKind.MethodSpecification ? methodSpec.Method : handle;
            MethodShape signature;
            var result = LookupValue.Unknown;
            if (target.Kind == HandleKind.MemberReference)
            {
                var member = metadata.GetMemberReference((MemberReferenceHandle)target);
                if (member.GetKind() != MemberReferenceKind.Method) return false;
                signature = EvidenceDecoder.Method(member.Signature);
                var name = metadata.GetString(member.Name);
                if (handle == target && name == "GetTypeFromHandle" && IsRuntimeType(member.Parent, typeof(Type)) &&
                    IsTypeFromHandleSignature(signature) &&
                    stack.Count != 0 && stack[^1] == LookupValue.TypeToken)
                    result = LookupValue.RuntimeType;
                else if (handle == target && name == "get_DefaultBinder" && IsRuntimeType(member.Parent, typeof(Type)) &&
                    IsDefaultBinderSignature(signature))
                    result = LookupValue.DefaultBinder;
                else if (handle != target && name == "Empty" && IsRuntimeType(member.Parent, typeof(Array)) &&
                    signature.Header == 0x10 && signature.Arity == 1 && signature.Parameters.IsEmpty &&
                    signature.Return is { Kind: NodeKind.SzArray, Children: [{ Kind: NodeKind.MethodParameter, Name: "0" }] } &&
                    EvidenceDecoder.MethodArguments(methodSpec) is [var item] && IsRuntimeType(item, typeof(Type)))
                    result = LookupValue.EmptyTypes;
            }
            else if (target.Kind == HandleKind.MethodDefinition)
                signature = EvidenceDecoder.Method(metadata.GetMethodDefinition((MethodDefinitionHandle)target).Signature);
            else return false;
            var consumed = signature.Parameters.Length + (!construct && (signature.Header & 0x20) != 0 ? 1 : 0);
            if (stack.Count < consumed || (signature.Header & 0x0f) != 0) return false;
            if (guarded)
            {
                // Candidate selection already verified the exact runtime method and signature.
                if (consumed is not (5 or 7) || stack[^consumed] != LookupValue.RuntimeType ||
                    stack[^2] is not (LookupValue.EmptyTypes or LookupValue.IndexTypes) || stack[^1] != LookupValue.Null)
                    return false;
                if (consumed == 5)
                {
                    if (stack[^4] != LookupValue.InstanceFlags || stack[^3] != LookupValue.Null) return false;
                }
                else if (stack[^6] is not (LookupValue.String or LookupValue.Null) ||
                    stack[^5] is not (LookupValue.Integer or LookupValue.Zero or LookupValue.InstanceFlags) ||
                    stack[^4] is not (LookupValue.Null or LookupValue.DefaultBinder) ||
                    stack[^3] is not (LookupValue.RuntimeType or LookupValue.Null)) return false;
            }
            if (!guarded && (construct || result == LookupValue.Unknown)) ForgetIndexTypes(state);
            stack.RemoveRange(stack.Count - consumed, consumed);
            if (construct || signature.Return is not { Kind: NodeKind.Primitive, Name: "System.Void" })
                stack.Add(construct ? LookupValue.Unknown : result);
            return true;
        }
    }
}
