using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private static readonly Node InlineNull = new(NodeKind.Primitive, "<null>", "", []);
        private int inlineNullBranchDepth;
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

        private string? InlineNumber(Node n) => (InlineAccess(n)?.Store ?? InlineEnumAccess(n)?.Store) switch
        {
            "stind.i1" or "stind.i2" or "stind.i4" => "i4",
            "stind.i8" => "i8",
            "stind.r4" => "r4",
            "stind.r8" => "r8",
            _ => null
        };

        private bool InlineAssignable(Node value, Node target) =>
            value.Same(InlineNull) && IsInlineReference(target) ||
            value.Same(target) && value.DefinitionHandle == target.DefinitionHandle ||
            InlineNumber(value) is { } kind && kind == InlineNumber(target) ||
            IsInlineReference(value) && IsInlineReference(target) && Convertible(value, target);

        private bool IsInlineReference(Node type) => type.Same(InlineNull) || type is { Kind: NodeKind.Primitive, Name: "System.Object" or "System.String" } ||
            type.Kind is NodeKind.SzArray or NodeKind.Array ||
            type is { Kind: NodeKind.Named, SignatureKind: (byte)SignatureTypeKind.Class } &&
            ReferenceDefinition(type) is { IsValueType: false } ||
            type is { Kind: NodeKind.Generic, Children: [var root, ..] } &&
            root.SignatureKind == (byte)SignatureTypeKind.Class &&
            ReferenceDefinition(root) is { IsValueType: false } definition && definition.Parameters.Length == type.Children.Length - 1;

        // A typed class reference is used only as a value. Its managed reference
        // store has the same width and write-barrier requirements as string.
        private string? InlineStore(Node type) => InlineAccess(type)?.Store ?? InlineEnumAccess(type)?.Store ??
            (IsInlineReference(type) ? "stind.ref" : null);

        private (string Load, string Store)? InlineEnumAccess(Node type)
        {
            if (type is not { Kind: NodeKind.Named, SignatureKind: (byte)SignatureTypeKind.ValueType,
                    DefinitionHandle.IsNil: false })
                return null;
            return EnumStorage(type.DefinitionHandle) switch
            {
                SignatureTypeCode.Byte => ("ldind.u1", "stind.i1"),
                SignatureTypeCode.SByte => ("ldind.i1", "stind.i1"),
                SignatureTypeCode.UInt16 => ("ldind.u2", "stind.i2"),
                SignatureTypeCode.Int16 => ("ldind.i2", "stind.i2"),
                SignatureTypeCode.UInt32 => ("ldind.u4", "stind.i4"),
                SignatureTypeCode.Int32 => ("ldind.i4", "stind.i4"),
                SignatureTypeCode.UInt64 or SignatureTypeCode.Int64 => ("ldind.i8", "stind.i8"),
                _ => null
            };
        }

        private bool IsInlineTuple(Node type) => type is { Kind: NodeKind.Generic, Children.Length: > 1 } &&
            VerifiedRuntimeType(type.Children[0]) is { IsValueType: true, Namespace: "System" } definition &&
            definition.Assembly == typeof(ValueTuple).Assembly &&
            definition.Name.StartsWith("ValueTuple`", StringComparison.Ordinal);

        private static Node? InlineLoad(LookupInstruction op, ImmutableArray<Node> locals, ImmutableArray<Node> arguments)
        {
            if (TryGetInteger(op, out _) || op.Name == "ldc.i4.m1") return RuntimeType(typeof(int));
            if (op.Name == "ldstr") return RuntimeType(typeof(string));
            if (op.Name == "ldnull") return InlineNull;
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

        private Node? ReadOwnedValueField(LookupInstruction op, Node? input)
        {
            if (op.Name != "ldfld" || input is not
                    { Kind: NodeKind.Named,
                        DefinitionHandle.IsNil: false } receiver ||
                receiver.Assembly != ownIdentity ||
                !IsRuntimeType(metadata.GetTypeDefinition(receiver.DefinitionHandle).BaseType, typeof(ValueType)) ||
                MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.FieldDefinition } token)
                return null;
            var field = metadata.GetFieldDefinition((FieldDefinitionHandle)token);
            if (field.GetDeclaringType() != receiver.DefinitionHandle ||
                (field.Attributes & FieldAttributes.Static) != 0) return null;
            CheckEncodedSignature(field.Signature, SignatureKind.Field);
            var value = field.DecodeSignature(EvidenceDecoder, null);
            return IsReaderValue(value) || IsInlineReference(value) ? value : null;
        }

        private bool IsInlineNullable(Node type) => type is { Kind: NodeKind.Generic, Children: [var root, var item] } &&
            IsRuntimeType(root, typeof(Nullable<>)) &&
            (InlineNumber(item) is not null || IsRuntimeStruct(item) || ResolveValueLayout(item) is not null);

        private bool IsRuntimeStruct(Node value) => value.SignatureKind == (byte)SignatureTypeKind.ValueType &&
            VerifiedRuntimeType(value) is { IsValueType: true, IsByRefLike: false, IsGenericType: false };

        private Node? InlineScalarMember(LookupInstruction op, Node receiver)
        {
            if (op.Name is not ("call" or "ldfld") || !IsRuntimeStruct(receiver) ||
                MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.MemberReference } token) return null;
            var member = metadata.GetMemberReference((MemberReferenceHandle)token);
            if (op.Name == "ldfld")
                return TryReadElementField(metadata, EvidenceDecoder, receiver, token, out _) ? EvidenceDecoder.Field(member) : null;
            if (member.GetKind() != MemberReferenceKind.Method || VerifiedRuntimeType(receiver) is not { } owner ||
                VerifiedRuntimeType(EvidenceDecoder.Type(member.Parent)) != owner ||
                EvidenceDecoder.Method(member.Signature) is not { Header: 0x20, Arity: 0, Parameters: [], Return: var result } ||
                InlineNumber(result) is null) return null;
            var name = metadata.GetString(member.Name);
            return owner.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Any(p => p.GetMethod is { IsPublic: true } getter && getter.Name == name &&
                    getter.GetParameters().Length == 0 && RuntimeType(getter.ReturnType).Same(result)) ? result : null;
        }

        // Model only the values above the destination. There is no instruction that
        // can take that reference as input except the final, type-matched store.
        private bool ConsumeInlineStore(List<LookupInstruction> ops, ref int i, Node element,
            ImmutableArray<Node> locals, ImmutableArray<Node> arguments, Dictionary<int, int> targets,
            int stop = -1, ImmutableArray<Node> prefix = default)
        {
            var values = new Stack<Node>();
            if (i < ops.Count && ops[i].Name == "initobj" && ResolveValueLayout(element) is not null &&
                SameElement(MetadataTokens.EntityHandle(ops[i].Value), element))
            {
                i++;
                return true;
            }
            var begin = i;
            int alternative = -1, join = -1;
            while (i < ops.Count && i - begin < 128)
            {
                signatureWork.Charge(0);
                if (i == stop)
                    return !prefix.IsDefault && values.Count == prefix.Length &&
                        values.Reverse().Zip(prefix).All(pair => InlineAssignable(pair.First, pair.Second));
                var op = ops[i++];
                if (op.Name == "nop") continue;
                if (op.Name == "dup" && values.TryPeek(out var nullReceiver) && IsInlineReference(nullReceiver) &&
                    ConsumeInlineNullBranch(ops, ref i, element, locals, arguments, targets, values)) continue;
                if (op.Name == "stobj" || op.Name.StartsWith("stind.", StringComparison.Ordinal))
                {
                    if (stop >= 0) return false;
                    if (alternative >= 0 && op.Offset != join) return false;
                    if (values.Count != 1 || !InlineAssignable(values.Pop(), element)) return false;
                    return InlineStore(element) is { } store ? op.Name == store :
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
                    if (i < ops.Count && ReadOwnedValueField(ops[i], value) is { } fieldValue)
                    {
                        values.Push(fieldValue);
                        i++;
                        continue;
                    }
                    if (i < ops.Count && ops[i].Name == "ldflda" && value.Assembly == ownIdentity &&
                        !value.DefinitionHandle.IsNil &&
                        IsRuntimeType(metadata.GetTypeDefinition(value.DefinitionHandle).BaseType, typeof(ValueType)))
                    {
                        values.Push(value);
                        continue;
                    }
                    if (InlineAccess(value) is null && !value.Same(element) && !IsInlineReference(value) && !IsInlineTuple(value) &&
                        ResolveValueLayout(value) is null && !(value.Kind == NodeKind.Named && !value.DefinitionHandle.IsNil &&
                          IsRuntimeType(metadata.GetTypeDefinition(value.DefinitionHandle).BaseType, typeof(object))))
                        return false;
                    values.Push(value);
                    continue;
                }
                if (op.Name == "ldelem")
                {
                    if (!values.TryPop(out var index) || !IsInt(index) ||
                        !values.TryPop(out var array) ||
                        array is not { Kind: NodeKind.SzArray, Children: [var item] } ||
                        ResolveValueLayout(item) is null ||
                        !MatchesStackValue(op.Value, item)) return false;
                    // The CLR bounds-checks this value load. No element address is produced.
                    values.Push(item);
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
                if (op.Name is "conv.i1" or "conv.u1" or "conv.i2" or "conv.u2" or "conv.i8" or "conv.u8" or "conv.i4" or "conv.u4" or "conv.r4" or "conv.r8")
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
                    if ((uint)slot >= locals.Length ||
                        (InlineNumber(locals[slot]) is null && !IsInlineTransportValue(locals[slot])) ||
                        !values.TryPop(out var temp) || !InlineAssignable(temp, locals[slot])) return false;
                    continue;
                }
                // Consume addresses only as immediate value receivers. The
                // inline-buffer destination is never on the modeled value stack.
                if (op.Name is "ldloca.s" or "ldloca" or "ldflda" or "ldarga" or "ldarga.s")
                {
                    Node receiver;
                    if (op.Name is "ldarga" or "ldarga.s")
                    {
                        if ((uint)op.Value >= arguments.Length) return false;
                        var candidate = arguments[op.Value];
                        if (IsInlineNullable(candidate) && TryConsumeNullableRead(ops, ref i, candidate, values))
                            continue;
                        if (candidate is not { Kind: NodeKind.Named, SignatureKind: (byte)SignatureTypeKind.ValueType } argument) return false;
                        receiver = argument;
                    }
                    else if (op.Name == "ldflda")
                    {
                        if (MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.FieldDefinition } fieldToken) return false;
                        var field = metadata.GetFieldDefinition((FieldDefinitionHandle)fieldToken);
                        if ((field.Attributes & FieldAttributes.Static) != 0 || !Receiver(field.GetDeclaringType())) return false;
                        CheckEncodedSignature(field.Signature, SignatureKind.Field);
                        receiver = field.DecodeSignature(EvidenceDecoder, null);
                    }
                    else
                    {
                        if ((uint)op.Value >= locals.Length) return false;
                        receiver = locals[op.Value];
                        if (IsInlineNullable(receiver) && TryConsumeNullableRead(ops, ref i, receiver, values))
                            continue;
                        // A default nullable argument is zeroed and immediately copied by value.
                        if (i + 1 < ops.Count && ops[i].Name == "initobj" && Slot(ops[i + 1], "ldloc") == op.Value &&
                            IsInlineNullable(receiver) && receiver.Same(EvidenceDecoder.Type(MetadataTokens.EntityHandle(ops[i].Value))))
                        {
                            values.Push(receiver);
                            i += 2;
                            continue;
                        }
                        if (i < ops.Count && CheckInlineFieldReader(ops[i], receiver) is { } reader)
                        {
                            for (int p = reader.Parameters.Length - 2; p >= 0; p--)
                                if (!values.TryPop(out var arg) || !SameReaderValue(arg, reader.Parameters[p]))
                                    return false;
                            values.Push(reader.Return);
                            i++;
                            continue;
                        }

                        if (i < ops.Count && ResolveValueLayout(receiver) is not null &&
                            CheckRuntimeValueCall(ops[i]) is
                                { Receiver: { } owner, Signature: { Parameters: [], Return: var result } } &&
                            VerifiedRuntimeType(receiver) is { } actual &&
                            ReferenceEquals(actual, VerifiedRuntimeType(owner)) && IsReaderValue(result))
                        {
                            values.Push(result);
                            i++;
                            continue;
                        }

                        if (i < ops.Count && ops[i].Name == "call" &&
                            MetadataTokens.EntityHandle(ops[i].Value) is { Kind: HandleKind.MemberReference } getterToken &&
                            ReadProviderValueGetter(getterToken, receiver) is { } fieldValue)
                        {
                            values.Push(fieldValue);
                            i++;
                            continue;
                        }

                        if (i < ops.Count && ops[i].Name == "initobj" &&
                            receiver.Same(element) && ResolveValueLayout(receiver) is not null &&
                            SameElement(MetadataTokens.EntityHandle(ops[i].Value), receiver))
                        {
                            i++;
                            continue;
                        }
                        // A separate managed value local may be updated before
                        // its copy is stored in the span. The destination span
                        // reference is still absent from this modeled stack.
                        if (ResolveValueLayout(receiver) is not null && receiver.Assembly == ownIdentity &&
                            receiver.Kind == NodeKind.Named && !receiver.DefinitionHandle.IsNil)
                        {
                            values.Push(new(NodeKind.ByRef, "", "", [receiver]));
                            continue;
                        }
                    }
                    if (i < ops.Count && InlineScalarMember(ops[i], receiver) is { } scalar)
                    {
                        values.Push(scalar);
                        i++;
                        continue;
                    }
                    if (i < ops.Count && ops[i].Name == "call" && MetadataTokens.EntityHandle(ops[i].Value) is
                        { Kind: HandleKind.MethodDefinition } getterHandle &&
                        receiver is { Kind: NodeKind.Named, SignatureKind: (byte)SignatureTypeKind.ValueType,
                            DefinitionHandle.IsNil: false })
                    {
                        var getter = metadata.GetMethodDefinition((MethodDefinitionHandle)getterHandle);
                        var shape = EvidenceDecoder.Method(getter.Signature);
                        if (getter.GetDeclaringType() != receiver.DefinitionHandle ||
                            shape is not { Header: 0x20, Arity: 0, Parameters: [] } ||
                            !metadata.GetString(getter.Name).StartsWith("get_", StringComparison.Ordinal) ||
                            !IsInlineElement(shape.Return)) return false;
                        values.Push(shape.Return);
                        i++;
                    }
                    else
                    {
                        if (!ConsumeInlineFormatting(ops, ref i, receiver)) return false;
                        values.Push(RuntimeType(typeof(string)));
                    }
                    continue;
                }
                if (op.Name == "ldsfld")
                {
                    if (MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.FieldDefinition } staticField)
                        return false;
                    var field = metadata.GetFieldDefinition((FieldDefinitionHandle)staticField);
                    if ((field.Attributes & FieldAttributes.Static) == 0 || field.GetRelativeVirtualAddress() != 0)
                        return false;
                    CheckEncodedSignature(field.Signature, SignatureKind.Field);
                    var fieldType = field.DecodeSignature(EvidenceDecoder, null);
                    if (!IsInlineElement(fieldType)) return false;
                    values.Push(fieldType);
                    continue;
                }
                if (op.Name == "ldfld")
                {
                    var fieldHandle = MetadataTokens.EntityHandle(op.Value);
                    if (fieldHandle.Kind == HandleKind.MemberReference)
                    {
                        var member = metadata.GetMemberReference((MemberReferenceHandle)fieldHandle);
                        if (member.GetKind() != MemberReferenceKind.Field || !values.TryPop(out var receiver)) return false;
                        var owner = EvidenceDecoder.Type(member.Parent);
                        Node fieldValue;
                        if (IsInlineTuple(owner) && owner.Same(receiver, SameRuntimeType))
                            fieldValue = EvidenceDecoder.Field(member).Substitute(owner.Children.RemoveAt(0));
                        else if (ResolveValueLayout(receiver) is not null && TryReadElementField(metadata, EvidenceDecoder,
                            receiver, fieldHandle, out _))
                            fieldValue = EvidenceDecoder.Field(member);
                        else return false;
                        if (!IsInlineElement(fieldValue)) return false;
                        values.Push(fieldValue);
                        continue;
                    }
                    if (fieldHandle is not { Kind: HandleKind.FieldDefinition } token) return false;
                    var field = metadata.GetFieldDefinition((FieldDefinitionHandle)token);
                    if ((field.Attributes & FieldAttributes.Static) != 0 || !Receiver(field.GetDeclaringType())) return false;
                    CheckEncodedSignature(field.Signature, SignatureKind.Field);
                    var fieldType = field.DecodeSignature(EvidenceDecoder, null);
                    if (InlineAccess(fieldType) is null && !fieldType.Same(element) &&
                        !IsInlineReference(fieldType) && !IsInlineTransportValue(fieldType)) return false;
                    values.Push(fieldType);
                    continue;
                }
                if (op.Name == "box")
                {
                    var boxed = EvidenceDecoder.Type(MetadataTokens.EntityHandle(op.Value));
                    if (boxed.Kind != NodeKind.Named || !values.TryPop(out var scalar) || InlineAccess(scalar) is not { } scalarAccess ||
                        scalarAccess.Type == typeof(string) || !ResolvesRuntimeType(boxed.Assembly, scalarAccess.Type) ||
                        boxed.Name != scalarAccess.Type.FullName) return false;
                    values.Push(RuntimeType(typeof(object)));
                    continue;
                }
                if (op.Name == "newobj")
                {
                    var constructor = MetadataTokens.EntityHandle(op.Value);
                    var constructed = constructor.Kind switch
                    {
                        HandleKind.MethodDefinition => EvidenceDecoder.Type(metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType())
                            with { SignatureKind = (byte)SignatureTypeKind.ValueType },
                        HandleKind.MemberReference => EvidenceDecoder.Type(metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent),
                        _ => null
                    };
                    bool reference = constructed is not null && ReferenceDefinition(constructed) is { IsValueType: false };
                    if (constructed?.Kind == NodeKind.Named) constructed = constructed with
                        { SignatureKind = (byte)(reference ? SignatureTypeKind.Class : SignatureTypeKind.ValueType) };
                    if (constructed is null || !(reference ? ConsumeInlineReferenceConstructor(op, constructed, values)
                        : ConsumeInlineValueConstructor(op, constructed, values))) return false;
                    values.Push(constructed);
                    continue;
                }
                if (op.Name is not ("call" or "callvirt")) return false;
                var handle = MetadataTokens.EntityHandle(op.Value);
                if (op.Name == "call" && handle.Kind == HandleKind.MethodDefinition &&
                    ConsumeInlineLocalValueCall((MethodDefinitionHandle)handle, values)) continue;
                MethodShape method;
                Node callOwner;
                bool verifiedPeerResult = false;
                if (handle.Kind == HandleKind.MethodDefinition)
                {
                    var definition = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                    method = EvidenceDecoder.Method(definition.Signature);
                    callOwner = EvidenceDecoder.Type(definition.GetDeclaringType()) with { SignatureKind = (byte)SignatureTypeKind.Class };
                }
                else if (handle.Kind == HandleKind.MemberReference)
                {
                    var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
                    callOwner = EvidenceDecoder.Type(member.Parent);
                    if (callOwner.Kind == NodeKind.Named && ReferenceDefinition(callOwner) is { IsValueType: false })
                        callOwner = callOwner with { SignatureKind = (byte)SignatureTypeKind.Class };
                    method = EvidenceDecoder.Method(member.Signature);
                    if (callOwner.Kind == NodeKind.Generic)
                        method = method with { Return = method.Return.Substitute(callOwner.Children.RemoveAt(0)),
                            Parameters = method.Parameters.Select(p => p.Substitute(callOwner.Children.RemoveAt(0))).ToImmutableArray() };
                }
                else return false;
                if (method.Header != 0x20 && (method.Header != 0 || op.Name != "call")) return false;
                if (method.Arity != 0) return false;
                for (int p = method.Parameters.Length - 1; p >= 0; p--)
                {
                    var parameter = method.Parameters[p];
                    if (InlineAccess(parameter) is null && !IsInlineReference(parameter) && !IsInlineNullable(parameter) && ResolveValueLayout(parameter) is null ||
                        !values.TryPop(out var arg) ||
                        !InlineAssignable(arg, parameter)) return false;
                }
                if (method.Header == 0x20)
                {
                    if (!values.TryPop(out var receiver) || !IsInlineReference(callOwner) || !InlineAssignable(receiver, callOwner)) return false;
                    verifiedPeerResult = method.Return.Kind == NodeKind.Named && IsReaderValue(method.Return) &&
                        CheckByValueCall(op) is { Receiver: { } target } && InlineAssignable(receiver, target);
                }
                if (InlineAccess(method.Return) is null && !method.Return.Same(element) &&
                    !IsInlineReference(method.Return) && !(ResolveValueLayout(method.Return) is not null &&
                        (CheckByValueCall(op) is not null || CheckRuntimeValueCall(op) is not null)) &&
                    !verifiedPeerResult && !IsProviderValueGetter(handle, method)) return false;
                values.Push(method.Return);
            }
            return false;

            bool Receiver(TypeDefinitionHandle owner) =>
                values.TryPop(out var obj) && obj.Assembly == ownIdentity && !owner.IsNil && obj.DefinitionHandle == owner;
        }

        // The destination reference is below (and absent from) this value stack.
        // Model only the compiler's forward ?? and ?. reference-value patterns;
        // unique incoming edges and Protect still audit the entire initializer.
        private bool ConsumeInlineNullBranch(List<LookupInstruction> ops, ref int i, Node element,
            ImmutableArray<Node> locals, ImmutableArray<Node> arguments, Dictionary<int, int> targets, Stack<Node> values)
        {
            if (values.Count != 1 || i + 2 >= ops.Count || !IsInlineReference(element) ||
                ops[i].Name is not ("brtrue" or "brtrue.s") || ops[i + 1].Name != "pop") return false;
            var branch = ops[i];
            int destination = branch.End + branch.Value;
            if (destination <= branch.End || !targets.TryGetValue(destination, out int source) || source != branch.Offset) return false;
            int target = ops.FindIndex(i + 2, op => op.Offset == destination);
            if (target < 0) return false;
            if (ops[target].Name == "stind.ref" && InlineAssignable(values.Peek(), element))
            {
                if (++inlineNullBranchDepth > 16) { inlineNullBranchDepth--; return false; }
                bool proven;
                try
                {
                    int alternative = i + 2;
                    proven = ConsumeInlineStore(ops, ref alternative, element, locals, arguments, targets, target, [element]);
                }
                finally { inlineNullBranchDepth--; }
                if (!proven) return false;
                values.Pop(); values.Push(element);
                targets.Remove(destination); i = target;
                return true;
            }
            if (i + 4 >= ops.Count || target != i + 4 || ops[i + 2].Name != "ldnull" ||
                ops[i + 3].Name is not ("br" or "br.s") || target + 1 >= ops.Count ||
                ops[i + 3].End + ops[i + 3].Value != ops[target + 1].Offset ||
                !targets.TryGetValue(ops[target + 1].Offset, out int joinSource) || joinSource != ops[i + 3].Offset ||
                !InlineReferenceGetter(ops[target], values.Peek(), out var result)) return false;
            values.Pop(); values.Push(result);
            targets.Remove(destination); targets.Remove(ops[target + 1].Offset);
            i = target + 1;
            return true;
        }

        private bool InlineReferenceGetter(LookupInstruction op, Node receiver, out Node result)
        {
            result = null!;
            if (op.Name is not ("call" or "callvirt")) return false;
            var handle = MetadataTokens.EntityHandle(op.Value);
            MethodShape shape; Node owner; string name;
            if (handle.Kind == HandleKind.MethodDefinition)
            {
                var method = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                shape = EvidenceDecoder.Method(method.Signature);
                owner = EvidenceDecoder.Type(method.GetDeclaringType()) with { SignatureKind = (byte)SignatureTypeKind.Class };
                name = metadata.GetString(method.Name);
            }
            else if (handle.Kind == HandleKind.MemberReference)
            {
                var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (member.GetKind() != MemberReferenceKind.Method) return false;
                shape = EvidenceDecoder.Method(member.Signature); owner = EvidenceDecoder.Type(member.Parent);
                if (owner.Kind == NodeKind.Generic) shape = shape.Substitute(owner.Children.RemoveAt(0));
                if (owner.Kind == NodeKind.Named && ReferenceDefinition(owner) is { IsValueType: false })
                    owner = owner with { SignatureKind = (byte)SignatureTypeKind.Class };
                name = metadata.GetString(member.Name);
            }
            else return false;
            if (!name.StartsWith("get_", StringComparison.Ordinal) || shape is not { Header: 0x20, Arity: 0, Parameters: [] } ||
                !IsInlineReference(owner) || !InlineAssignable(receiver, owner) || !IsInlineReference(shape.Return)) return false;
            result = shape.Return;
            return true;
        }

        private bool TryConsumeNullableRead(List<LookupInstruction> ops, ref int i, Node nullable, Stack<Node> values)
        {
            if (i >= ops.Count || ops[i].Name != "call" ||
                MetadataTokens.EntityHandle(ops[i].Value) is not { Kind: HandleKind.MemberReference } token)
                return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)token);
            if (member.GetKind() != MemberReferenceKind.Method) return false;
            var owner = EvidenceDecoder.Type(member.Parent);
            if (!owner.Same(nullable, SameRuntimeType)) return false;
            var name = metadata.GetString(member.Name);
            var sig = EvidenceDecoder.Method(member.Signature);
            if (sig is not { Header: 0x20, Arity: 0, Parameters: [] }) return false;
            var item = nullable.Children[1];
            if (name == "get_HasValue" && sig.Return is { Kind: NodeKind.Primitive, Name: "System.Boolean" })
            {
                values.Push(RuntimeType(typeof(bool)));
                i++;
                return true;
            }
            if (name is "GetValueOrDefault" or "get_Value" &&
                sig.Return is { Kind: NodeKind.TypeParameter, Name: "0" })
            {
                values.Push(item);
                i++;
                return true;
            }
            return false;
        }

        private bool ConsumeInlineLocalValueCall(MethodDefinitionHandle handle, Stack<Node> values)
        {
            var method = metadata.GetMethodDefinition(handle);
            if ((method.Attributes & (MethodAttributes.Static | MethodAttributes.Virtual | MethodAttributes.Abstract | MethodAttributes.PinvokeImpl)) != 0 ||
                method.ImplAttributes != MethodImplAttributes.IL || method.RelativeVirtualAddress == 0) return false;
            var shape = EvidenceDecoder.Method(method.Signature);
            if (shape.Header != 0x20 || shape.Arity != 0 || values.Count < shape.Parameters.Length + 1 ||
                shape.Parameters.Any(parameter => ResolveValueLayout(parameter) is null)) return false;
            var operands = values.ToArray();
            var address = operands[shape.Parameters.Length];
            if (address is not { Kind: NodeKind.ByRef, Children: [var receiver] } ||
                receiver.Assembly != ownIdentity || receiver.DefinitionHandle != method.GetDeclaringType() ||
                ResolveValueLayout(receiver) is null) return false;
            for (int i = 0; i < shape.Parameters.Length; i++)
                if (!InlineAssignable(operands[i], shape.Parameters[shape.Parameters.Length - 1 - i])) return false;
            var result = shape.Return;
            bool init = result is { Kind: NodeKind.Modified, Name: "modreq", Children: [var modifier, var unmodified] } &&
                VerifiedRuntimeType(modifier) == typeof(System.Runtime.CompilerServices.IsExternalInit) &&
                unmodified is { Kind: NodeKind.Primitive, Name: "System.Void" };
            if (!init && ResolveValueLayout(result) is null) return false;
            for (int i = 0; i <= shape.Parameters.Length; i++) values.Pop();
            if (!init) values.Push(result);
            return true;
        }

        private bool IsProviderValueGetter(EntityHandle handle, MethodShape shape)
        {
            if (handle.Kind != HandleKind.MemberReference || shape is not { Header: 0x20, Arity: 0, Parameters: [] } ||
                !IsInlineTransportValue(shape.Return)) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
            var owner = EvidenceDecoder.Type(member.Parent);
            // Bind to the exact host-selected image. A matching author TypeRef alone
            // gives no evidence of the declaration or its dispatch behavior.
            return owner.Kind == NodeKind.Named &&
                trustedDelegateProviders?.TryGetValue(owner.Assembly, out var provider) == true &&
                provider.ValueGetters.TryGetValue((owner.Name, metadata.GetString(member.Name)), out var result) &&
                result.Same(shape.Return, SameRuntimeType);
        }


        private Node? ReadProviderValueGetter(EntityHandle handle, Node receiver)
        {
            if (!IsInlineTransportValue(receiver)) return null;
            var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
            if (member.GetKind() != MemberReferenceKind.Method) return null;
            var owner = EvidenceDecoder.Type(member.Parent) with { SignatureKind = (byte)SignatureTypeKind.ValueType };
            if (!owner.Same(receiver)) return null;
            var shape = EvidenceDecoder.Method(member.Signature);
            return IsReaderValue(shape.Return) && IsProviderValueGetter(handle, shape) ? shape.Return : null;
        }

        // These values only travel through managed locals and exact, by-value
        // calls. Provider metadata here never grants a stack-allocation layout.
        private bool IsInlineTransportValue(Node value) => ResolveValueLayout(value) is not null ||
            value is { Kind: NodeKind.Named, SignatureKind: (byte)SignatureTypeKind.ValueType } &&
            trustedDelegateProviders?.TryGetValue(value.Assembly, out var provider) == true &&
            provider.StackValues.TryGetValue(value.Name, out var layout) &&
            VerifiedRuntimeType(layout.BaseType) == typeof(ValueType) &&
            layout.Fields.All(field => ResolveValueLayout(field) is not null);


        // The borrowed argument is an independent local address. Its only
        // permitted uses in the callee copy fields out by value.
        private MethodShape? CheckInlineFieldReader(LookupInstruction call, Node receiver)
        {
            if (call.Name != "call" || receiver is not
                { Kind: NodeKind.Named, SignatureKind: (byte)SignatureTypeKind.ValueType,
                    DefinitionHandle.IsNil: false } || receiver.Assembly != ownIdentity ||
                !IsRuntimeType(metadata.GetTypeDefinition(receiver.DefinitionHandle).BaseType, typeof(ValueType)) ||
                MetadataTokens.EntityHandle(call.Value) is not { Kind: HandleKind.MethodDefinition } token)
                return null;
            var method = metadata.GetMethodDefinition((MethodDefinitionHandle)token);
            if ((method.Attributes & (MethodAttributes.Static | MethodAttributes.Virtual |
                    MethodAttributes.Abstract | MethodAttributes.PinvokeImpl)) != MethodAttributes.Static ||
                method.ImplAttributes != MethodImplAttributes.IL || method.RelativeVirtualAddress == 0 ||
                metadata.GetTypeDefinition(method.GetDeclaringType()).GetGenericParameters().Count != 0) return null;
            var shape = EvidenceDecoder.Method(method.Signature);
            int borrow = shape.Parameters.Length - 1;
            if (shape.Header != 0 || shape.Arity != 0 || borrow < 0 || !IsReaderValue(shape.Return) ||
                shape.Parameters[borrow] is not { Kind: NodeKind.ByRef, Children: [var target] } ||
                !target.Same(receiver) || target.DefinitionHandle != receiver.DefinitionHandle ||
                shape.Parameters.Take(borrow).Any(parameter => !IsReaderValue(parameter))) return null;

            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            if (body.Size > 1024 || !body.ExceptionRegions.IsEmpty) return null;
            var ops = DecodeLookupInstructions(body.GetILBytes()!);
            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                if (op.Name is "jmp" or "calli" || Slot(op, "starg") == borrow || Slot(op, "ldarga") == borrow)
                    return null;
                if (Slot(op, "ldarg") != borrow) continue;
                if (++i == ops.Count || ops[i].Name != "ldfld" ||
                    MetadataTokens.EntityHandle(ops[i].Value) is not { Kind: HandleKind.FieldDefinition } fieldToken)
                    return null;
                var field = metadata.GetFieldDefinition((FieldDefinitionHandle)fieldToken);
                if (field.GetDeclaringType() != receiver.DefinitionHandle ||
                    (field.Attributes & FieldAttributes.Static) != 0) return null;
                CheckEncodedSignature(field.Signature, SignatureKind.Field);
                var type = field.DecodeSignature(EvidenceDecoder, null);
                if (!IsReaderValue(type) &&
                    !(type is { Kind: NodeKind.Generic, Children: [var generic, var inner] } &&
                      IsRuntimeType(generic, typeof(Nullable<>)) && ResolveValueLayout(inner) is not null))
                    return null;
            }
            return shape;
        }

        // Value constructors consume only modeled scalar arguments and produce the
        // exact verified element. The destination never reaches the constructor.
        private bool ConsumeInlineValueConstructor(LookupInstruction op, Node element, Stack<Node> values)
        {
            if (ResolveValueLayout(element) is null) return false;
            var handle = MetadataTokens.EntityHandle(op.Value);
            if (handle.Kind == HandleKind.MethodDefinition)
            {
                var definition = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                if ((definition.Attributes & MethodAttributes.Static) != 0 || definition.RelativeVirtualAddress == 0 ||
                    !metadata.StringComparer.Equals(definition.Name, ".ctor") ||
                    !SameElement(definition.GetDeclaringType(), element)) return false;
                return ConsumeArguments(EvidenceDecoder.Method(definition.Signature), false, out _);
            }
            if (handle.Kind != HandleKind.MemberReference || VerifiedRuntimeType(element) is not { } type) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
            if (member.GetKind() != MemberReferenceKind.Method ||
                !metadata.StringComparer.Equals(member.Name, ".ctor") ||
                !SameElement(member.Parent, element) ||
                !ConsumeArguments(EvidenceDecoder.Method(member.Signature), true, out var parameterTypes)) return false;
            return type.GetConstructor(BindingFlags.Public | BindingFlags.Instance | BindingFlags.ExactBinding,
                binder: null, parameterTypes, modifiers: null) is { };

            bool ConsumeArguments(MethodShape signature, bool runtime, out Type[] parameterTypes)
            {
                parameterTypes = runtime ? new Type[signature.Parameters.Length] : [];
                if (signature is not { Header: 0x20, Arity: 0,
                    Return: { Kind: NodeKind.Primitive, Name: "System.Void" } }) return false;
                for (int i = signature.Parameters.Length - 1; i >= 0; i--)
                {
                    var parameter = signature.Parameters[i];
                    if (!values.TryPop(out var argument) || !InlineAssignable(argument, parameter)) return false;
                    if (InlineNumber(parameter) is not null && InlineAccess(parameter) is { } access)
                    {
                        if (runtime) parameterTypes[i] = access.Type;
                    }
                    else if (runtime || ResolveValueLayout(parameter) is null) return false;
                }
                return true;
            }
        }

        // Managed reference constructors consume only values above the destination;
        // neither the inline-buffer reference nor an element address is an input.
        private bool ConsumeInlineReferenceConstructor(LookupInstruction op, Node constructed, Stack<Node> values)
        {
            if (!IsInlineReference(constructed)) return false;
            var handle = MetadataTokens.EntityHandle(op.Value);
            MethodShape shape;
            if (handle.Kind == HandleKind.MethodDefinition)
            {
                var definition = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                if (!metadata.StringComparer.Equals(definition.Name, ".ctor") ||
                    definition.GetDeclaringType() != constructed.DefinitionHandle ||
                    (definition.Attributes & (MethodAttributes.Static | MethodAttributes.PinvokeImpl)) != 0 ||
                    definition.ImplAttributes != MethodImplAttributes.IL || definition.RelativeVirtualAddress == 0) return false;
                shape = EvidenceDecoder.Method(definition.Signature);
            }
            else if (handle.Kind == HandleKind.MemberReference)
            {
                var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
                if (member.GetKind() != MemberReferenceKind.Method || !metadata.StringComparer.Equals(member.Name, ".ctor")) return false;
                shape = EvidenceDecoder.Method(member.Signature);
                if (constructed.Kind == NodeKind.Generic) shape = shape.Substitute(constructed.Children.RemoveAt(0));
            }
            else return false;
            if (shape is not { Header: 0x20, Arity: 0, Return: { Kind: NodeKind.Primitive, Name: "System.Void" } }) return false;
            for (int i = shape.Parameters.Length - 1; i >= 0; i--)
            {
                var parameter = shape.Parameters[i];
                if (InlineAccess(parameter) is null && !IsInlineReference(parameter) && ResolveValueLayout(parameter) is null ||
                    !values.TryPop(out var argument) || !InlineAssignable(argument, parameter)) return false;
            }
            return true;
        }

        private bool ConsumeInlineFormatting(List<LookupInstruction> ops, ref int i, Node receiver)
        {
            if (i >= ops.Count) return false;
            Type target;
            int parameters = 0;
            bool invariant = false;
            string call;
            if (ops[i].Name == "constrained.")
            {
                var type = EvidenceDecoder.Type(MetadataTokens.EntityHandle(ops[i++].Value));
                if (receiver is not { Kind: NodeKind.Named, SignatureKind: (byte)SignatureTypeKind.ValueType } ||
                    receiver.Name != type.Name || receiver.Assembly != type.Assembly ||
                    receiver.DefinitionHandle != type.DefinitionHandle || receiver.DefinitionHandle.IsNil ||
                    !IsRuntimeType(metadata.GetTypeDefinition(receiver.DefinitionHandle).BaseType, typeof(Enum))) return false;
                target = typeof(object);
                call = "callvirt";
            }
            else
            {
                if (InlineAccess(receiver) is not { } scalar || scalar.Type == typeof(string)) return false;
                target = scalar.Type;
                call = "call";
                if (ops[i].Name == "ldstr") { i++; parameters = 1; }
                if (i < ops.Count && ops[i].Name == "call" && MetadataTokens.EntityHandle(ops[i].Value) is
                    { Kind: HandleKind.MemberReference } cultureToken)
                {
                    var culture = metadata.GetMemberReference((MemberReferenceHandle)cultureToken);
                    if (metadata.StringComparer.Equals(culture.Name, "get_InvariantCulture") &&
                        IsRuntimeType(culture.Parent, typeof(System.Globalization.CultureInfo)) &&
                        EvidenceDecoder.Method(culture.Signature) is { Header: 0, Arity: 0, Parameters: [], Return: var result } &&
                        IsRuntimeType(result, typeof(System.Globalization.CultureInfo)))
                    { invariant = true; parameters++; i++; }
                }
            }
            if (i >= ops.Count || ops[i].Name != call ||
                MetadataTokens.EntityHandle(ops[i++].Value) is not { Kind: HandleKind.MemberReference } token) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)token);
            if (!IsRuntimeType(member.Parent, target) || !metadata.StringComparer.Equals(member.Name, nameof(ToString))) return false;
            var signature = EvidenceDecoder.Method(member.Signature);
            return signature is { Header: 0x20, Arity: 0, Return: { Kind: NodeKind.Primitive, Name: "System.String" } } &&
                signature.Parameters.Length == parameters &&
                (parameters == 0 || (!invariant || IsRuntimeType(signature.Parameters[^1], typeof(IFormatProvider))) &&
                    (parameters == (invariant ? 1 : 0) || signature.Parameters[0] is { Kind: NodeKind.Primitive, Name: "System.String" }));
        }

        private bool ConsumeInlineCondition(string name, Stack<Node> values)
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
        private bool IsInlineFrameworkConsumer(LookupInstruction op, Node element, out Node? separator)
        {
            separator = null;
            if (op.Name is not ("call" or "callvirt" or "newobj") ||
                MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.MemberReference } h) return false;
            var member = metadata.GetMemberReference((MemberReferenceHandle)h);
            var m = EvidenceDecoder.Method(member.Signature);
            if (m.Arity != 0 || m.Parameters.IsEmpty || !SpanOf(m.Parameters[^1], element)) return false;
            if (op.Name == "newobj" && VerifiedRuntimeType(EvidenceDecoder.Type(member.Parent)) == typeof(JsonArray))
                return m.Header == 0x20 && m.Return is { Kind: NodeKind.Primitive, Name: "System.Void" } &&
                    m.Parameters.Length == 1 && metadata.StringComparer.Equals(member.Name, ".ctor") &&
                    element.Name == typeof(JsonNode).FullName && VerifiedRuntimeType(element) == typeof(JsonNode);
            // The bound framework overload copies task references before registering
            // continuations. The result can retain those objects, never the input span.
            if (op.Name == "call" && m.Header == 0 && m.Parameters.Length == 1 &&
                metadata.StringComparer.Equals(member.Name, nameof(Task.WhenAll)) &&
                VerifiedRuntimeType(EvidenceDecoder.Type(member.Parent)) == typeof(Task) &&
                VerifiedRuntimeType(m.Return) == typeof(Task) && VerifiedRuntimeType(element) == typeof(Task)) return true;
            if (op.Name == "call" && m.Header == 0 && m.Parameters.Length == 1 &&
                metadata.StringComparer.Equals(member.Name, nameof(Task.WhenAny)) &&
                VerifiedRuntimeType(EvidenceDecoder.Type(member.Parent)) == typeof(Task) &&
                m.Return is { Kind: NodeKind.Generic, Children: [var taskGeneric, var result] } &&
                VerifiedRuntimeType(taskGeneric) == typeof(Task<>) &&
                VerifiedRuntimeType(result) == typeof(Task) && VerifiedRuntimeType(element) == typeof(Task))
                return true;
            if (op.Name == "callvirt" && IsRuntimeType(member.Parent, typeof(StringBuilder)))
            {
                if (element is not { Kind: NodeKind.Primitive, Name: "System.Object" } || m.Header != 0x20 ||
                    !IsRuntimeType(m.Return, typeof(StringBuilder)) ||
                    m.Parameters is not [{ Kind: NodeKind.Primitive, Name: "System.String" } format, _] ||
                    !metadata.StringComparer.Equals(member.Name, nameof(StringBuilder.AppendFormat))) return false;
                separator = format;
                return true;
            }
            if (op.Name == "callvirt") return false;
            if (op.Name == "call" && m is { Header: 0, Parameters.Length: 1 } &&
                metadata.StringComparer.Equals(member.Name, nameof(JsonTypeInfoResolver.Combine)) &&
                VerifiedRuntimeType(EvidenceDecoder.Type(member.Parent)) == typeof(JsonTypeInfoResolver) &&
                VerifiedRuntimeType(element) == typeof(IJsonTypeInfoResolver) &&
                VerifiedRuntimeType(m.Return) == typeof(IJsonTypeInfoResolver)) return true;
            if (!IsRuntimeType(member.Parent, typeof(string))) return false;
            if (op.Name == "call" && m.Header == 0 &&
                element is { Kind: NodeKind.Primitive, Name: "System.Object" } &&
                m.Return is { Kind: NodeKind.Primitive, Name: "System.String" } &&
                m.Parameters is [{ Kind: NodeKind.Primitive, Name: "System.String" } formatString, _] &&
                metadata.StringComparer.Equals(member.Name, nameof(string.Format)))
            {
                separator = formatString;
                return true;
            }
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
