using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        // The evaluation stack widens small integers. The load and store must still
        // match the exact element type, including signedness on narrow reads.
        private static (string Load, string Store, Type Type)? InlineAccess(Node n) =>
            n.Kind != NodeKind.Primitive ? null : n.Name switch
            {
                "System.Boolean" => ("ldind.u1", "stind.i1", typeof(bool)),
                "System.Byte" => ("ldind.u1", "stind.i1", typeof(byte)),
                "System.SByte" => ("ldind.i1", "stind.i1", typeof(sbyte)),
                "System.Char" => ("ldind.u2", "stind.i2", typeof(char)),
                "System.UInt16" => ("ldind.u2", "stind.i2", typeof(ushort)),
                "System.Int16" => ("ldind.i2", "stind.i2", typeof(short)),
                "System.UInt32" => ("ldind.u4", "stind.i4", typeof(uint)),
                "System.Int32" => ("ldind.i4", "stind.i4", typeof(int)),
                "System.UInt64" => ("ldind.i8", "stind.i8", typeof(ulong)),
                "System.Int64" => ("ldind.i8", "stind.i8", typeof(long)),
                "System.Single" => ("ldind.r4", "stind.r4", typeof(float)),
                "System.Double" => ("ldind.r8", "stind.r8", typeof(double)),
                "System.String" => ("ldind.ref", "stind.ref", typeof(string)),
                _ => null
            };

        private static string? InlineNumber(Node n) => InlineAccess(n)?.Store switch
        {
            "stind.i1" or "stind.i2" or "stind.i4" => "i4",
            "stind.i8" => "i8",
            "stind.r4" => "r4",
            "stind.r8" => "r8",
            _ => null
        };

        private static bool InlineAssignable(Node value, Node target) =>
            value.Same(target) && value.DefinitionHandle == target.DefinitionHandle ||
            InlineNumber(value) is { } kind && kind == InlineNumber(target);

        private static Node? InlineLoad(LookupInstruction op, ImmutableArray<Node> locals, ImmutableArray<Node> arguments)
        {
            if (TryGetInteger(op, out _) || op.Name == "ldc.i4.m1") return RuntimeType(typeof(int));
            if (op.Name is "ldstr" or "ldnull") return RuntimeType(typeof(string));
            if (op.Name == "ldc.i8") return RuntimeType(typeof(long));
            if (op.Name == "ldc.r4") return RuntimeType(typeof(float));
            if (op.Name == "ldc.r8") return RuntimeType(typeof(double));
            int slot = Slot(op);
            if (op.Name is "ldloc" or "ldloc.s" or "ldloc.0" or "ldloc.1" or "ldloc.2" or "ldloc.3")
                return (uint)slot < locals.Length ? locals[slot] : null;
            int arg = op.Name switch
            {
                "ldarg.0" => 0, "ldarg.1" => 1, "ldarg.2" => 2, "ldarg.3" => 3,
                "ldarg.s" or "ldarg" => op.Value, _ => -1
            };
            return (uint)arg < arguments.Length ? arguments[arg] : null;
        }

        // Model only the values above the destination. There is no instruction that
        // can take that reference as input except the final, type-matched store.
        private bool ConsumeInlineStore(List<LookupInstruction> ops, ref int i, Node element,
            ImmutableArray<Node> locals, ImmutableArray<Node> arguments, Dictionary<int, int> targets)
        {
            var values = new Stack<Node>();
            var begin = i;
            int alternative = -1, join = -1;
            while (i < ops.Count && i - begin < 128)
            {
                var op = ops[i++];
                if (op.Name == "stobj" || op.Name.StartsWith("stind.", StringComparison.Ordinal))
                {
                    if (alternative >= 0 && op.Offset != join) return false;
                    if (values.Count != 1 || !InlineAssignable(values.Pop(), element)) return false;
                    return InlineAccess(element) is { } access ? op.Name == access.Store :
                        op.Name == "stobj" && SameElement(MetadataTokens.EntityHandle(op.Value), element);
                }
                // One forward diamond, with an empty value stack on entry to each
                // arm and a single compatible value on both paths to the same store.
                // Only discharge edges with exactly one known source. Protect still
                // rejects any other jump into the initializer (including switches).
                if (op.Operand is System.Reflection.Emit.OperandType.InlineBrTarget or
                    System.Reflection.Emit.OperandType.ShortInlineBrTarget)
                {
                    int destination = op.End + op.Value;
                    if (destination <= op.End || !targets.TryGetValue(destination, out int source) ||
                        source != op.Offset) return false;
                    if (op.Name is "br" or "br.s")
                    {
                        if (join >= 0 || alternative != op.End || values.Count != 1 ||
                            !InlineAssignable(values.Pop(), element)) return false;
                        join = destination;
                    }
                    else
                    {
                        if (alternative >= 0 || !ConsumeInlineCondition(op.Name, values)) return false;
                        alternative = destination;
                    }
                    targets.Remove(destination);
                    continue;
                }
                if (InlineLoad(op, locals, arguments) is { } value)
                {
                    if (InlineAccess(value) is null && !value.Same(element) &&
                        !(value.Kind == NodeKind.Named && !value.DefinitionHandle.IsNil &&
                          IsRuntimeType(metadata.GetTypeDefinition(value.DefinitionHandle).BaseType, typeof(object))))
                        return false;
                    values.Push(value);
                    continue;
                }
                if (op.Name is "neg" or "not")
                {
                    if (!values.TryPeek(out var unary) || InlineNumber(unary) is not { } kind ||
                        op.Name == "not" && kind is not ("i4" or "i8")) return false;
                    continue;
                }
                if (op.Name is "add" or "sub" or "mul" or "div" or "rem" or "and" or "or" or "xor")
                {
                    if (!values.TryPop(out var right) || !values.TryPeek(out var left) ||
                        InlineNumber(left) is not { } kind || kind != InlineNumber(right) ||
                        op.Name is "and" or "or" or "xor" && kind is not ("i4" or "i8")) return false;
                    continue;
                }
                if (op.Name is "conv.i8" or "conv.u8" or "conv.i4" or "conv.u4" or "conv.r4" or "conv.r8")
                {
                    if (!values.TryPop(out var number) || InlineNumber(number) is null) return false;
                    values.Push(RuntimeType(op.Name switch
                    {
                        "conv.i8" or "conv.u8" => typeof(long), "conv.r4" => typeof(float),
                        "conv.r8" => typeof(double), _ => typeof(int)
                    }));
                    continue;
                }
                if (op.Name.StartsWith("stloc", StringComparison.Ordinal))
                {
                    int slot = Slot(op);
                    if ((uint)slot >= locals.Length || InlineNumber(locals[slot]) is null ||
                        !values.TryPop(out var temp) || !InlineAssignable(temp, locals[slot])) return false;
                    continue;
                }
                // Primitive formatting may spill a value, then address that local.
                // Keep the address out of the abstract value stack entirely.
                if (op.Name is "ldloca.s" or "ldloca")
                {
                    if ((uint)op.Value >= locals.Length || InlineAccess(locals[op.Value]) is not { } scalar ||
                        scalar.Type == typeof(string) || i >= ops.Count || ops[i].Name != "call" ||
                        MetadataTokens.EntityHandle(ops[i++].Value) is not { Kind: HandleKind.MemberReference } token)
                        return false;
                    var member = metadata.GetMemberReference((MemberReferenceHandle)token);
                    if (!IsRuntimeType(member.Parent, scalar.Type) || !metadata.StringComparer.Equals(member.Name, nameof(ToString)) ||
                        EvidenceDecoder.Method(member.Signature) is not { Header: 0x20, Arity: 0, Parameters: [],
                            Return: { Kind: NodeKind.Primitive, Name: "System.String" } }) return false;
                    values.Push(RuntimeType(typeof(string)));
                    continue;
                }
                if (op.Name == "ldfld")
                {
                    if (MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.FieldDefinition } token) return false;
                    var field = metadata.GetFieldDefinition((FieldDefinitionHandle)token);
                    if ((field.Attributes & FieldAttributes.Static) != 0 || !Receiver(field.GetDeclaringType())) return false;
                    BoundedSignature.Check(metadata, field.Signature, SignatureKind.Field);
                    var fieldType = field.DecodeSignature(EvidenceDecoder, null);
                    if (InlineAccess(fieldType) is null) return false;
                    values.Push(fieldType);
                    continue;
                }
                if (op.Name is not ("call" or "callvirt")) return false;
                var handle = MetadataTokens.EntityHandle(op.Value);
                MethodShape method;
                if (handle.Kind == HandleKind.MethodDefinition)
                {
                    var definition = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                    method = EvidenceDecoder.Method(definition.Signature);
                    if (method.Header == 0x20)
                    {
                        if (op.Name != "callvirt" || !method.Parameters.IsEmpty || !Receiver(definition.GetDeclaringType()))
                            return false;
                    }
                    else if (method.Header != 0 || op.Name != "call") return false;
                }
                else if (handle.Kind == HandleKind.MemberReference && op.Name == "call")
                {
                    method = EvidenceDecoder.Method(metadata.GetMemberReference((MemberReferenceHandle)handle).Signature);
                    if (method.Header != 0) return false;
                }
                else return false;
                if (method.Arity != 0 || InlineAccess(method.Return) is null && !method.Return.Same(element)) return false;
                for (int p = method.Parameters.Length - 1; p >= 0; p--)
                {
                    var parameter = method.Parameters[p];
                    if (InlineAccess(parameter) is null || !values.TryPop(out var arg) ||
                        !InlineAssignable(arg, parameter)) return false;
                }
                values.Push(method.Return);
            }
            return false;

            bool Receiver(TypeDefinitionHandle owner) =>
                values.TryPop(out var obj) && !owner.IsNil && obj.DefinitionHandle == owner;
        }

        private static bool ConsumeInlineCondition(string name, Stack<Node> values)
        {
            if (name is "brtrue" or "brtrue.s" or "brfalse" or "brfalse.s")
                return values.Count == 1 && InlineNumber(values.Pop()) is "i4" or "i8";
            if (name.EndsWith(".s", StringComparison.Ordinal)) name = name[..^2];
            if (name is not ("beq" or "bne.un" or "blt" or "ble" or "bgt" or "bge" or
                "blt.un" or "ble.un" or "bgt.un" or "bge.un") || values.Count != 2) return false;
            var right = InlineNumber(values.Pop());
            return right is "i4" or "i8" && right == InlineNumber(values.Pop());
        }

        // Immediate non-escaping framework consumers. The normal policy still checks
        // every member; neither arbitrary methods taking a span nor ref returns qualify.
        private bool IsInlineStringConsumer(LookupInstruction op, Node element, out Node? separator)
        {
            separator = null;
            if (op.Name is not ("call" or "newobj") ||
                MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.MemberReference } h) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)h);
            if (!IsRuntimeType(member.Parent, typeof(string))) return false;
            var m = EvidenceDecoder.Method(member.Signature);
            if (m.Arity != 0 || m.Parameters.IsEmpty || !SpanOf(m.Parameters[^1], element)) return false;
            if (op.Name == "newobj")
                return element is { Kind: NodeKind.Primitive, Name: "System.Char" } &&
                    m.Header == 0x20 && m.Return is { Kind: NodeKind.Primitive, Name: "System.Void" } &&
                    m.Parameters.Length == 1 && metadata.StringComparer.Equals(member.Name, ".ctor");
            if (element is not { Kind: NodeKind.Primitive, Name: "System.String" } ||
                m.Header != 0 || !m.Return.Same(element)) return false;
            if (m.Parameters.Length == 1) return metadata.StringComparer.Equals(member.Name, nameof(string.Concat));
            if (m.Parameters is not [{ Kind: NodeKind.Primitive, Name: "System.String" or "System.Char" }, _] ||
                !metadata.StringComparer.Equals(member.Name, nameof(string.Join))) return false;
            separator = m.Parameters[0];
            return true;
        }
    }
}
