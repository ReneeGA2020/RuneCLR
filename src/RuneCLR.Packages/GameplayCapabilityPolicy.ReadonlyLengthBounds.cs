using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly Dictionary<int, int?> readonlyLengthGetters = [];

        // This is value evidence, not permission to call a method. Ordinary API,
        // closure and Required/ProtectedJit admission still checks every image.
        private bool TryReadonlyLength(List<LookupInstruction> ops, int alloc, HashSet<int> blocks,
            ImmutableArray<Shape> locals, MethodDefinitionHandle caller, out int maximum, out int first)
        {
            maximum = 0; first = alloc - 7;
            if (first < 0 || Slot(ops[alloc - 5], "stloc") is not (>= 0 and var slot) ||
                (uint)slot >= locals.Length || locals[slot].SignatureName != "System.Int32" ||
                Slot(ops[alloc - 4], "ldloc") != slot || Slot(ops[alloc + 1], "ldloc") != slot ||
                ops[alloc - 6].Name != "call") return false;
            // Exactly one materialized read supplies both byte and element counts.
            if (blocks.Contains(ops[alloc - 6].Offset) || blocks.Contains(ops[alloc - 5].Offset)) return false;
            var call = ops[alloc - 6];
            if (!readonlyLengthGetters.TryGetValue(call.Value, out var bound))
            {
                var token = MetadataTokens.EntityHandle(call.Value);
                bound = token.Kind switch
                {
                    HandleKind.MethodDefinition => InspectReadonlyLength(metadata, pe, EvidenceDecoder, (MethodDefinitionHandle)token),
                    HandleKind.MemberReference => WithPeerMethod((MemberReferenceHandle)token, InspectReadonlyLength),
                    _ => null
                };
                readonlyLengthGetters[call.Value] = bound;
            }
            if (bound is null) return false;
            // Do not infer the receiver's identity from an untyped stack slot.
            var method = metadata.GetMethodDefinition(caller);
            var arguments = EvidenceDecoder.Method(method.Signature).Parameters;
            if ((method.Attributes & MethodAttributes.Static) == 0)
                arguments = arguments.Insert(0, EvidenceDecoder.Type(method.GetDeclaringType()));
            Node? receiver = Slot(ops[first], "ldarg") is var arg && (uint)arg < arguments.Length ? arguments[arg] : null;
            if (ops[first].Name is "ldarga" or "ldarga.s")
                receiver = (uint)ops[first].Value < arguments.Length ? arguments[ops[first].Value] : null;
            if (Slot(ops[first], "ldloca") is var local && (uint)local < locals.Length)
                receiver = DecodeEvidenceLocals(metadata.GetStandaloneSignature(pe.GetMethodBody(method.RelativeVirtualAddress).LocalSignature))[local];
            var target = MetadataTokens.EntityHandle(call.Value);
            var owner = target.Kind == HandleKind.MethodDefinition
                ? EvidenceDecoder.Type(metadata.GetMethodDefinition((MethodDefinitionHandle)target).GetDeclaringType())
                : EvidenceDecoder.Type(metadata.GetMemberReference((MemberReferenceHandle)target).Parent);
            if (receiver is null || !SameStackValue(receiver.Unmodified, owner)) return false;
            maximum = bound.Value;
            return true;
        }

        private int? InspectReadonlyLength(MetadataReader reader, PEReader image, Decoder decoder, MethodDefinitionHandle getter)
        {
            var method = reader.GetMethodDefinition(getter);
            if ((method.Attributes & (MethodAttributes.Static | MethodAttributes.Virtual | MethodAttributes.Abstract | MethodAttributes.PinvokeImpl)) != 0 ||
                method.ImplAttributes != MethodImplAttributes.IL || method.RelativeVirtualAddress == 0 ||
                decoder.Method(method.Signature) is not { Header: 0x20, Arity: 0, Parameters: [], Return: var result } || !IsInt(result)) return null;
            var typeHandle = method.GetDeclaringType(); var type = reader.GetTypeDefinition(typeHandle);
            if (type.GetGenericParameters().Count != 0 || (type.Attributes & TypeAttributes.LayoutMask) != TypeAttributes.SequentialLayout ||
                VerifiedRuntimeType(decoder.Type(type.BaseType)) != typeof(ValueType) ||
                !type.GetCustomAttributes().Any(h => reader.GetCustomAttribute(h).Constructor is { Kind: HandleKind.MemberReference } ctor &&
                    VerifiedRuntimeType(decoder.Type(reader.GetMemberReference((MemberReferenceHandle)ctor).Parent)) == typeof(IsReadOnlyAttribute))) return null;
            var body = image.GetMethodBody(method.RelativeVirtualAddress);
            if (body.Size > 128 || !body.ExceptionRegions.IsEmpty) return null;
            var code = DecodeLookupInstructions(body.GetILBytes()!).Where(op => op.Name != "nop").ToArray();
            if (code is not [{ Name: "ldarg.0" }, { Name: "ldfld", Value: var fieldToken }, { Name: "ret" }] ||
                MetadataTokens.EntityHandle(fieldToken) is not { Kind: HandleKind.FieldDefinition } fieldHandle) return null;
            var field = reader.GetFieldDefinition((FieldDefinitionHandle)fieldHandle);
            if (field.GetDeclaringType() != typeHandle ||
                (field.Attributes & (FieldAttributes.FieldAccessMask | FieldAttributes.Static | FieldAttributes.InitOnly)) !=
                    (FieldAttributes.Private | FieldAttributes.InitOnly) || !IsInt(field.DecodeSignature(decoder, null))) return null;
            var aliases = new HashSet<int> { fieldToken };
            var owner = decoder.Type(typeHandle);
            foreach (var handle in reader.MemberReferences)
            {
                signatureWork.Charge(0);
                var member = reader.GetMemberReference(handle);
                if (member.GetKind() == MemberReferenceKind.Field && reader.StringComparer.Equals(member.Name, reader.GetString(field.Name)) &&
                    SameStackValue(decoder.Type(member.Parent), owner)) aliases.Add(MetadataTokens.GetToken(handle));
            }
            int maximum = 0; // default(T), including an unwritten constructor field.
            foreach (var handle in reader.MethodDefinitions)
            {
                signatureWork.Charge(0);
                var candidate = reader.GetMethodDefinition(handle);
                bool own = candidate.GetDeclaringType() == typeHandle;
                if (candidate.RelativeVirtualAddress == 0) { if (own) return null; else continue; }
                var candidateBody = image.GetMethodBody(candidate.RelativeVirtualAddress);
                var bytes = candidateBody.GetILBytes()!; signatureWork.Charge(bytes.Length);
                var instructions = DecodeLookupInstructions(bytes);
                bool constructor = own && reader.StringComparer.Equals(candidate.Name, ".ctor");
                foreach (var op in instructions)
                    if (op.Operand is System.Reflection.Emit.OperandType.InlineField or System.Reflection.Emit.OperandType.InlineTok && aliases.Contains(op.Value) &&
                        op.Name != "ldfld" && (op.Name != "stfld" || !constructor)) return null;
                if (own && !ProveReadonlyLengthBody(reader, decoder, candidate, candidateBody, instructions, owner, aliases, constructor, ref maximum)) return null;
            }
            return maximum;
        }

        private enum LengthKind { Unknown, Integer, Length, Predicate, This, SpanAddress }
        private readonly record struct LengthValue(LengthKind Kind, int Min = int.MinValue, int Max = int.MaxValue, int Argument = -1, bool Inverted = false)
        {
            internal bool Address => Kind is LengthKind.This or LengthKind.SpanAddress;
        }
        private sealed record LengthState(List<LengthValue> Stack, LengthValue[] Locals, int[] Bounds)
        {
            internal LengthState Copy() => new([.. Stack], (LengthValue[])Locals.Clone(), (int[])Bounds.Clone());
        }

        // Bounded abstract interpretation: only the actual immutable span argument
        // accessor provides a nonnegative source. Unknown calls cannot consume its
        // address or this. Joins keep the weakest bound and every reachable store
        // must prove its value. No loop/call-count bound is inferred here.
        private bool ProveReadonlyLengthBody(MetadataReader reader, Decoder decoder, MethodDefinition method, MethodBodyBlock body,
            List<LookupInstruction> ops, Node owner, HashSet<int> fields, bool constructor, ref int maximum)
        {
            if (ops.Count is 0 or > 1024 || !body.ExceptionRegions.IsEmpty || method.ImplAttributes != MethodImplAttributes.IL) return false;
            var shape = decoder.Method(method.Signature);
            bool instance = (method.Attributes & MethodAttributes.Static) == 0;
            var parameters = instance ? shape.Parameters.Insert(0, owner) : shape.Parameters;
            ImmutableArray<Node> localTypes = [];
            if (!body.LocalSignature.IsNil)
            {
                var localSignature = reader.GetStandaloneSignature(body.LocalSignature);
                BoundedSignature.Check(reader, localSignature.Signature, SignatureKind.LocalVariables, budget: signatureWork);
                localTypes = localSignature.DecodeLocalSignature(decoder, null);
            }
            int localCount = localTypes.Length;
            if (localCount > 128 || parameters.Length > 64) return false;
            var program = ops.Select((op, i) => (op.Offset, i)).ToDictionary(p => p.Offset, p => p.i);
            var states = new Dictionary<int, LengthState>(); var queue = new Queue<int>();
            states[0] = new([], new LengthValue[localCount], Enumerable.Repeat(int.MaxValue, parameters.Length).ToArray()); queue.Enqueue(0);
            int visits = 0;
            while (queue.TryDequeue(out var index))
            {
                if (++visits > 16384) return false;
                signatureWork.Charge(0);
                var state = states[index].Copy(); var op = ops[index]; var stack = state.Stack;
                LengthValue Pop() { var value = stack[^1]; stack.RemoveAt(stack.Count - 1); return value; }
                bool Need(int n) => stack.Count >= n;
                int slot;
                if (op.Name == "nop") { }
                else if (TryGetInteger(op, out var constant) || op.Name == "ldc.i4.m1" && (constant = -1) == -1)
                    stack.Add(new(LengthKind.Integer, constant, constant));
                else if ((slot = Slot(op, "ldarg")) >= 0)
                { if ((uint)slot >= parameters.Length) return false;
                    stack.Add(instance && slot == 0 || parameters[slot] is { Kind: NodeKind.ByRef, Children: [var referred] } && SameStackValue(referred, owner)
                        ? new(LengthKind.This) : default); }
                else if (op.Name is "ldarga" or "ldarga.s")
                {
                    if ((uint)op.Value >= parameters.Length || instance && op.Value == 0) return false;
                    var parameter = parameters[op.Value];
                    stack.Add(SameStackValue(parameter, owner) ? new(LengthKind.This) :
                        parameter is { Kind: NodeKind.Generic, Children: [_, var element] } && SpanOf(parameter, element)
                            ? new(LengthKind.SpanAddress, Argument: op.Value) : default);
                }
                else if (op.Name is "starg" or "starg.s") return false;
                else if ((slot = Slot(op, "ldloc")) >= 0)
                { if ((uint)slot >= state.Locals.Length) return false; stack.Add(state.Locals[slot]); }
                else if ((slot = Slot(op, "stloc")) >= 0)
                { if ((uint)slot >= state.Locals.Length || !Need(1) || stack[^1].Address) return false; state.Locals[slot] = Pop(); }
                else if ((slot = Slot(op, "ldloca")) >= 0)
                { if ((uint)slot >= state.Locals.Length) return false; state.Locals[slot] = default;
                    stack.Add(SameStackValue(localTypes[slot], owner) ? new(LengthKind.This) : default); }
                else if (op.Name == "dup") { if (!Need(1)) return false; stack.Add(stack[^1]); }
                else if (op.Name == "pop") { if (!Need(1)) return false; Pop(); }
                else if (op.Name == "stfld")
                {
                    if (!Need(2)) return false;
                    var value = Pop(); var destination = Pop();
                    if (value.Address || destination.Kind == LengthKind.SpanAddress) return false;
                    if (fields.Contains(op.Value))
                    {
                        if (!constructor || destination.Kind != LengthKind.This || value.Kind is not (LengthKind.Integer or LengthKind.Length) ||
                            value.Min < 0 || value.Max > MaxLayoutSize) return false;
                        maximum = Math.Max(maximum, value.Max);
                    }
                    else if (destination.Kind == LengthKind.This && (MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.FieldDefinition } target ||
                        reader.GetFieldDefinition((FieldDefinitionHandle)target).GetDeclaringType() != method.GetDeclaringType())) return false;
                }
                else if (op.Name is "ldfld" or "ldobj" or "initobj")
                {
                    if (!Need(1)) return false; var address = Pop();
                    if (address.Kind == LengthKind.SpanAddress || address.Kind == LengthKind.This &&
                        (op.Name == "ldfld" ? MetadataTokens.EntityHandle(op.Value) is not { Kind: HandleKind.FieldDefinition } target ||
                            reader.GetFieldDefinition((FieldDefinitionHandle)target).GetDeclaringType() != method.GetDeclaringType()
                            : !SameStackValue(decoder.Type(MetadataTokens.EntityHandle(op.Value)), owner))) return false;
                    if (op.Name != "initobj") stack.Add(default);
                }
                else if (op.Name is "call" or "callvirt" or "newobj")
                {
                    var token = MetadataTokens.EntityHandle(op.Value);
                    var target = token.Kind == HandleKind.MethodSpecification ? reader.GetMethodSpecification((MethodSpecificationHandle)token).Method : token;
                    BlobHandle signature; Node calledOwner; string name;
                    if (target.Kind == HandleKind.MemberReference)
                    { var m = reader.GetMemberReference((MemberReferenceHandle)target); if (m.GetKind() != MemberReferenceKind.Method) return false;
                        signature = m.Signature; calledOwner = decoder.Type(m.Parent); name = reader.GetString(m.Name); }
                    else if (target.Kind == HandleKind.MethodDefinition)
                    { var m = reader.GetMethodDefinition((MethodDefinitionHandle)target); signature = m.Signature;
                        calledOwner = decoder.Type(m.GetDeclaringType()); name = reader.GetString(m.Name); }
                    else return false;
                    BoundedSignature.Check(reader, signature, SignatureKind.Method, budget: signatureWork);
                    var blob = reader.GetBlobReader(signature); var header = blob.ReadSignatureHeader();
                    if (header.CallingConvention != SignatureCallingConvention.Default || header.HasExplicitThis) return false;
                    if (header.IsGeneric) blob.ReadCompressedInteger();
                    int count = blob.ReadCompressedInteger() + (op.Name != "newobj" && header.IsInstance ? 1 : 0);
                    var returnCode = blob.ReadSignatureTypeCode();
                    while (returnCode is SignatureTypeCode.RequiredModifier or SignatureTypeCode.OptionalModifier)
                    { blob.ReadTypeHandle(); returnCode = blob.ReadSignatureTypeCode(); }
                    if (!Need(count)) return false;
                    var values = stack.Skip(stack.Count - count).ToArray();
                    LengthValue output = default;
                    for (int i = 0; i < values.Length; i++)
                    {
                        var value = values[i]; if (!value.Address) continue;
                        var called = decoder.Method(signature);
                        if (i != 0 || op.Name != "call" || token != target || called.Header != 0x20) return false;
                        if (value.Kind == LengthKind.This)
                        { if (constructor || !SameStackValue(calledOwner, owner) || called.Return.Kind == NodeKind.ByRef ||
                                called.Parameters.Any(p => p.Kind == NodeKind.ByRef) || name is ".ctor" or ".cctor") return false; }
                        else
                        {
                            var parameter = parameters[value.Argument];
                            if (parameter is not { Kind: NodeKind.Generic, Children: [_, var element] } ||
                                !SpanOf(parameter, element) || !SameStackValue(calledOwner, parameter)) return false;
                            if (name == "get_Length" && called.Parameters.IsEmpty && IsInt(called.Return))
                                output = new(LengthKind.Length, 0, state.Bounds[value.Argument], value.Argument);
                            else if (name != "get_Item" || called.Parameters is not [var subscript] || !IsInt(subscript) ||
                                called.Return.Unmodified.Kind != NodeKind.ByRef) return false;
                        }
                    }
                    stack.RemoveRange(stack.Count - count, count);
                    // Stack effects on untracked values grant no API/pointer
                    // permission. Original admission still checks each call.
                    if (op.Name == "newobj" || returnCode != SignatureTypeCode.Void) stack.Add(output);
                }
                else if (op.Name is "cgt" or "cgt.un")
                {
                    if (!Need(2)) return false; var right = Pop(); var left = Pop(); if (left.Address || right.Address) return false;
                    stack.Add(left.Kind == LengthKind.Length && right.Kind == LengthKind.Integer && right.Min == right.Max
                        ? new(LengthKind.Predicate, Max: right.Max, Argument: left.Argument) : default);
                }
                else if (op.Name == "switch")
                {
                    if (!Need(1) || Pop().Address) return false;
                    var bytes = body.GetILBytes()!;
                    for (int position = op.Offset + 5; position < op.End; position += 4)
                    {
                        int offset = op.End + System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(position));
                        if (!program.TryGetValue(offset, out var next) || constructor && next <= index || !Enqueue(next, state)) return false;
                    }
                    if (!Enqueue(index + 1, state)) return false; continue;
                }
                else if (op.Operand is System.Reflection.Emit.OperandType.InlineBrTarget or System.Reflection.Emit.OperandType.ShortInlineBrTarget)
                {
                    if (!program.TryGetValue(op.End + op.Value, out var next)) return false;
                    if (constructor && next <= index) return false;
                    LengthValue predicate = default;
                    if (op.Name is "br" or "br.s") { if (!Enqueue(next, state)) return false; continue; }
                    if (op.Name is "brfalse" or "brfalse.s" or "brtrue" or "brtrue.s")
                    { if (!Need(1)) return false; predicate = Pop(); if (predicate.Address) return false; }
                    else
                    {
                        if (!Need(2)) return false; var right = Pop(); var left = Pop(); if (left.Address || right.Address) return false;
                        if (op.Name is "bgt" or "bgt.s" or "bgt.un" or "bgt.un.s" or "ble" or "ble.s" or "ble.un" or "ble.un.s" &&
                            left.Kind == LengthKind.Length && right.Kind == LengthKind.Integer && right.Min == right.Max)
                            predicate = new(LengthKind.Predicate, Max: right.Max, Argument: left.Argument, Inverted: op.Name.StartsWith("ble", StringComparison.Ordinal));
                    }
                    var taken = state.Copy();
                    if (predicate.Kind == LengthKind.Predicate)
                    {
                        bool boundsTaken = predicate.Inverted || op.Name.StartsWith("brfalse", StringComparison.Ordinal);
                        var constrained = boundsTaken ? taken : state;
                        constrained.Bounds[predicate.Argument] = Math.Min(constrained.Bounds[predicate.Argument], predicate.Max);
                        if (constrained.Bounds[predicate.Argument] < 0)
                        { if (!Enqueue(boundsTaken ? index + 1 : next, boundsTaken ? state : taken)) return false; continue; }
                    }
                    if (!Enqueue(next, taken) || !Enqueue(index + 1, state)) return false;
                    continue;
                }
                else if (op.Name is "ret" or "throw")
                {
                    int count = op.Name == "throw" || shape.Return is not { Kind: NodeKind.Primitive, Name: "System.Void" } ? 1 : 0;
                    if (stack.Count != count || count == 1 && Pop().Address) return false; continue;
                }
                else
                {
                    // Unmodelled operations cannot silently hide an address or
                    // manufacture an integer bound. Unsupported IL stays unknown.
                    var effect = op.Name switch
                    {
                        "ldstr" or "ldnull" or "ldc.i8" or "ldc.r4" or "ldc.r8" or "sizeof" or "ldsfld" => (0, 1),
                        "neg" or "not" or "conv.u" or "conv.i4" or "conv.u4" or "box" or "unbox.any" or "castclass" or "isinst" or "ldlen" or "localloc" => (1, 1),
                        "add" or "sub" or "mul" or "mul.ovf.un" or "div" or "rem" or "and" or "or" or "xor" or "clt" or "clt.un" or "ceq" => (2, 1),
                        "ldind.i4" or "ldind.r4" or "ldind.r8" => (1, 1),
                        "stobj" or "stind.i4" or "stind.r4" or "stind.r8" => (2, 0),
                        _ => (-1, -1)
                    };
                    if (effect.Item1 < 0 || !Need(effect.Item1) || stack.Skip(stack.Count - effect.Item1).Any(v => v.Address)) return false;
                    stack.RemoveRange(stack.Count - effect.Item1, effect.Item1);
                    if (effect.Item2 != 0) stack.Add(default);
                }
                if (stack.Count > 64 || !Enqueue(index + 1, state)) return false;
            }
            return true;

            bool Enqueue(int at, LengthState incoming)
            {
                if ((uint)at >= ops.Count) return false;
                if (!states.TryGetValue(at, out var prior)) { states[at] = incoming.Copy(); queue.Enqueue(at); return true; }
                if (prior.Stack.Count != incoming.Stack.Count) return false;
                bool changed = false;
                bool Merge(LengthValue old, LengthValue value, out LengthValue merged)
                {
                    merged = old;
                    if (old == value) return true;
                    if (old.Address || value.Address) return false;
                    merged = old.Kind is LengthKind.Integer or LengthKind.Length && value.Kind is LengthKind.Integer or LengthKind.Length
                        ? new(LengthKind.Integer, Math.Min(old.Min, value.Min), Math.Max(old.Max, value.Max)) : default;
                    changed |= old != merged; return true;
                }
                for (int i = 0; i < prior.Stack.Count; i++)
                { if (!Merge(prior.Stack[i], incoming.Stack[i], out var merged)) return false; prior.Stack[i] = merged; }
                for (int i = 0; i < prior.Locals.Length; i++)
                { if (!Merge(prior.Locals[i], incoming.Locals[i], out var merged)) return false; prior.Locals[i] = merged; }
                for (int i = 0; i < prior.Bounds.Length; i++)
                { int bound = Math.Max(prior.Bounds[i], incoming.Bounds[i]); changed |= bound != prior.Bounds[i]; prior.Bounds[i] = bound; }
                if (changed) queue.Enqueue(at); return true;
            }
        }
    }
}
