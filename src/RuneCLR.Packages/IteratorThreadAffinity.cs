using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace RuneCLR.Packages;

/// <summary>
/// Admits the exact compiler-generated iterator thread-affinity pattern without exposing the numeric
/// managed thread id to author code.
///
/// Roslyn emits iterator reuse as a private &lt;&gt;l__initialThreadId field:
///   .ctor:          ldarg.0; call Environment::get_CurrentManagedThreadId(); stfld &lt;&gt;l__initialThreadId
///   GetEnumerator:  ldarg.0; ldfld &lt;&gt;l__initialThreadId; call get_CurrentManagedThreadId(); bne.un ...
/// The value is only compared with itself, never returned or stored elsewhere. This helper returns the
/// MemberRef tokens used exclusively in that shape. A direct call, a lookalike that reads/writes the
/// field elsewhere (including from an outer type), or an iterator with extra field uses leaves the token
/// denied.
/// </summary>
internal static class IteratorThreadAffinity
{
    private const string ThreadIdName = "get_CurrentManagedThreadId";
    private const string InitialThreadIdField = "<>l__initialThreadId";

    private readonly record struct Instruction(int Offset, ushort Code, int Token, int Next);
    private sealed record MethodBody(TypeDefinitionHandle Type, string Name, int Token, ImmutableArray<Instruction> Instructions);
    private readonly record struct FieldUse(int MethodToken, TypeDefinitionHandle Type, string MethodName, int Index, ushort Code);

    internal static HashSet<int> SafeGetterTokens(PEReader pe, MetadataReader metadata)
    {
        // Fast metadata pre-check: collect only Environment::get_CurrentManagedThreadId MemberRef tokens
        // and compiler-generated <>l__initialThreadId FieldDef tokens.
        var threadIdTokens = new HashSet<int>();
        foreach (var handle in metadata.MemberReferences)
        {
            var token = MetadataTokens.GetToken(handle);
            if (IsThreadIdCall(metadata, token))
                threadIdTokens.Add(token);
        }
        if (threadIdTokens.Count == 0) return [];

        var initialFieldTokens = new HashSet<int>();
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            if (IsCompilerGenerated(metadata, type) && FindField(metadata, type, InitialThreadIdField) is { } field)
                initialFieldTokens.Add(MetadataTokens.GetToken(field));
        }
        if (initialFieldTokens.Count == 0) return [];

        // Verify every body is decodable (fail-closed), but only materialize Instruction arrays
        // for the tiny fraction of methods that actually reference threadIdTokens or initialFieldTokens.
        var bodies = new Dictionary<int, MethodBody>();
        var decodeFailed = false;
        foreach (var handle in metadata.MethodDefinitions)
        {
            var method = metadata.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0) continue;
            var status = ScanMethod(pe, method, threadIdTokens, initialFieldTokens, out var relevant);
            if (!status) { decodeFailed = true; continue; }
            if (!relevant) continue;
            var decoded = Decode(pe, method);
            if (decoded is null) { decodeFailed = true; continue; }
            var methodToken = MetadataTokens.GetToken(handle);
            bodies[methodToken] = new MethodBody(method.GetDeclaringType(),
                metadata.GetString(method.Name), methodToken, decoded.Value);
        }

        // An undecodable body could carry an unseen direct getter call. Stay fail-closed for the
        // whole image instead of admitting a token that another body uses directly.
        if (decodeFailed) return [];
        var fieldUses = new Dictionary<int, List<FieldUse>>();
        foreach (var body in bodies.Values)
        {
            for (var i = 0; i < body.Instructions.Length; i++)
            {
                var instruction = body.Instructions[i];
                if (instruction.Token == 0 || !initialFieldTokens.Contains(instruction.Token)) continue;
                if (!fieldUses.TryGetValue(instruction.Token, out var uses))
                    fieldUses[instruction.Token] = uses = [];
                uses.Add(new FieldUse(body.Token, body.Type, body.Name, i, instruction.Code));
            }
        }

        var safePositions = new HashSet<(int Method, int Offset)>();
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            if (!IsCompilerGenerated(metadata, type)) continue;
            var field = FindField(metadata, type, InitialThreadIdField);
            if (field is null) continue;
            var fieldToken = MetadataTokens.GetToken(field.Value);
            if (!fieldUses.TryGetValue(fieldToken, out var uses) || uses.Count == 0) continue;

            (int Method, int Offset)? ctor = null;
            (int Method, int Offset)? enumerator = null;
            var invalid = false;
            foreach (var use in uses)
            {
                if (use.Type != handle) { invalid = true; break; }
                if (!bodies.TryGetValue(use.MethodToken, out var body) || use.Index < 0 || use.Index >= body.Instructions.Length)
                { invalid = true; break; }
                if (use.Code == 0x7d && use.MethodName == ".ctor")
                {
                    if (ctor is not null) { invalid = true; break; }
                    if (use.Index < 2) { invalid = true; break; }
                    var getter = body.Instructions[use.Index - 1];
                    if (getter.Next != body.Instructions[use.Index].Offset || !IsThreadIdCall(metadata, getter.Token) ||
                        body.Instructions[use.Index - 2].Code != 0x02)
                    { invalid = true; break; }
                    ctor = (use.MethodToken, getter.Offset);
                }
                else if (use.Code == 0x7b && IsGetEnumerator(use.MethodName))
                {
                    if (enumerator is not null) { invalid = true; break; }
                    if (use.Index < 1 || use.Index + 2 >= body.Instructions.Length) { invalid = true; break; }
                    var getter = body.Instructions[use.Index + 1];
                    var branch = body.Instructions[use.Index + 2];
                    if (body.Instructions[use.Index - 1].Code != 0x02 || !IsThreadIdCall(metadata, getter.Token) ||
                        !IsComparisonOrBranch(branch.Code))
                    { invalid = true; break; }
                    enumerator = (use.MethodToken, getter.Offset);
                }
                else { invalid = true; break; }
            }
            if (invalid || ctor is null || enumerator is null) continue;
            safePositions.Add(ctor.Value);
            safePositions.Add(enumerator.Value);
        }

        var safe = new HashSet<int>();
        var unsafeTokens = new HashSet<int>();
        foreach (var body in bodies.Values)
        {
            foreach (var instruction in body.Instructions)
            {
                if (!IsThreadIdCall(metadata, instruction.Token)) continue;
                if (safePositions.Contains((body.Token, instruction.Offset))) safe.Add(instruction.Token);
                else unsafeTokens.Add(instruction.Token);
            }
        }
        safe.ExceptWith(unsafeTokens);
        return safe;
    }

    private static bool IsGetEnumerator(string name) =>
        name == "GetEnumerator" || name.EndsWith(".GetEnumerator", StringComparison.Ordinal);

    private static bool IsComparisonOrBranch(ushort code) => code is 0x40 or 0x33 or 0x2e or 0x2f or 0xfe01 or 0x2b or 0x2c;

    private static FieldDefinitionHandle? FindField(MetadataReader metadata, TypeDefinition type, string name)
    {
        foreach (var handle in type.GetFields())
        {
            var field = metadata.GetFieldDefinition(handle);
            if (metadata.GetString(field.Name) != name) continue;
            var signature = metadata.GetBlobReader(field.Signature);
            if (signature.ReadSignatureHeader().Kind != SignatureKind.Field) return null;
            return signature.ReadByte() == 0x08 ? handle : null;
        }
        return null;
    }

    private static bool IsCompilerGenerated(MetadataReader metadata, TypeDefinition type)
    {
        foreach (var attribute in type.GetCustomAttributes())
        {
            var constructor = metadata.GetCustomAttribute(attribute).Constructor;
            if (constructor.Kind != HandleKind.MemberReference) continue;
            var parent = metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) continue;
            var reference = metadata.GetTypeReference((TypeReferenceHandle)parent);
            if (metadata.GetString(reference.Namespace) == "System.Runtime.CompilerServices" &&
                metadata.GetString(reference.Name) == "CompilerGeneratedAttribute") return true;
        }
        return false;
    }

    private static bool IsThreadIdCall(MetadataReader metadata, int token)
    {
        if (token == 0) return false;
        var handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference) return false;
        var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
        if (metadata.GetString(member.Name) != ThreadIdName) return false;
        if (member.Parent.Kind != HandleKind.TypeReference) return false;
        var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
        return metadata.GetString(type.Namespace) == "System" && metadata.GetString(type.Name) == "Environment";
    }

    private static bool ScanMethod(PEReader pe, MethodDefinition method, HashSet<int> threadIdTokens,
        HashSet<int> initialFieldTokens, out bool relevant)
    {
        relevant = false;
        var reader = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
        while (reader.RemainingBytes > 0)
        {
            ushort value = reader.ReadByte();
            if (value == 0xfe)
            {
                if (reader.RemainingBytes == 0) return false;
                value = (ushort)(0xfe00 | reader.ReadByte());
            }
            if (!GameplayCapabilityOpcodes.TryGet(value, out var opcode)) return false;
            int size;
            if (opcode.Operand == System.Reflection.Emit.OperandType.InlineSwitch)
            {
                if (reader.RemainingBytes < 4) return false;
                var count = reader.ReadInt32();
                if (count < 0 || count > reader.RemainingBytes / 4) return false;
                reader.Offset += count * 4;
                continue;
            }
            size = OperandSize(opcode.Operand);
            if (size < 0 || size > reader.RemainingBytes) return false;
            if (size == 4 && (opcode.Operand is System.Reflection.Emit.OperandType.InlineMethod or
                System.Reflection.Emit.OperandType.InlineField or System.Reflection.Emit.OperandType.InlineTok))
            {
                var token = reader.ReadInt32();
                if (threadIdTokens.Contains(token) || initialFieldTokens.Contains(token))
                    relevant = true;
            }
            else if (size > 0)
            {
                reader.Offset += size;
            }
        }
        return true;
    }

    private static ImmutableArray<Instruction>? Decode(PEReader pe, MethodDefinition method)
    {
        if (method.RelativeVirtualAddress == 0) return null;
        var bytes = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
        var result = ImmutableArray.CreateBuilder<Instruction>();
        var scan = 0;
        while (scan < bytes.Length)
        {
            var start = scan;
            ushort value = bytes[scan++];
            if (value == 0xfe)
            {
                if (scan >= bytes.Length) return null;
                value = (ushort)(0xfe00 | bytes[scan++]);
            }
            if (!GameplayCapabilityOpcodes.TryGet(value, out var opcode)) return null;
            var size = opcode.Operand == System.Reflection.Emit.OperandType.InlineSwitch
                ? SwitchSize(bytes, scan) : OperandSize(opcode.Operand);
            if (size < 0 || size > bytes.Length - scan) return null;
            var token = size == 4 && (opcode.Operand is System.Reflection.Emit.OperandType.InlineMethod or
                System.Reflection.Emit.OperandType.InlineField or System.Reflection.Emit.OperandType.InlineTok)
                ? System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(scan, 4)) : 0;
            result.Add(new Instruction(start, value, token, scan + size));
            scan += size;
        }
        return result.ToImmutable();
    }

    private static int SwitchSize(byte[] bytes, int offset)
    {
        if (bytes.Length - offset < 4) return -1;
        var count = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));
        if (count < 0 || count > (bytes.Length - offset - 4) / 4) return -1;
        return checked(4 + count * 4);
    }

    private static int OperandSize(System.Reflection.Emit.OperandType operand) => operand switch
    {
        System.Reflection.Emit.OperandType.InlineNone => 0,
        System.Reflection.Emit.OperandType.ShortInlineBrTarget or System.Reflection.Emit.OperandType.ShortInlineI or
            System.Reflection.Emit.OperandType.ShortInlineVar => 1,
        System.Reflection.Emit.OperandType.InlineVar => 2,
        System.Reflection.Emit.OperandType.InlineI8 or System.Reflection.Emit.OperandType.InlineR => 8,
        System.Reflection.Emit.OperandType.InlineSwitch => -1,
        System.Reflection.Emit.OperandType.InlineBrTarget or System.Reflection.Emit.OperandType.InlineField or
            System.Reflection.Emit.OperandType.InlineI or System.Reflection.Emit.OperandType.InlineMethod or
            System.Reflection.Emit.OperandType.InlineSig or System.Reflection.Emit.OperandType.InlineString or
            System.Reflection.Emit.OperandType.InlineTok or System.Reflection.Emit.OperandType.InlineType or
            System.Reflection.Emit.OperandType.ShortInlineR => 4,
        _ => -1,
    };
}
