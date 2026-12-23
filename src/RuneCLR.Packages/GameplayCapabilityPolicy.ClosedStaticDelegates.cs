using System.Reflection;
using System.Reflection.Emit;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private static readonly IComparer<LookupInstruction> DelegateInstructionOrder =
            Comparer<LookupInstruction>.Create(static (a, b) => a.Offset.CompareTo(b.Offset));

        // The regular handler check admits open static and closed instance method groups.
        // Only accept a closed static group when the value consumed by newobj can also be checked.
        private bool ProvesBoundDelegateReceiver(List<LookupInstruction> instructions,
            int functionOffset, Node parameter, MethodBodyBlock body, HashSet<int> branchTargets, ImmutableArray<ExceptionRegion> regions)
        {
            int index = instructions.BinarySearch(new(functionOffset, 0, "", default, 0),
                DelegateInstructionOrder);
            if (index <= 0 || AtBoundary(functionOffset)) return false;
            if (!AtBoundary(instructions[index - 1].Offset) &&
                ReadDelegateProducer(instructions, index - 1, AtBoundary) is { } direct &&
                IsBoundReceiverCompatible(direct, parameter)) return true;
            return ProveDelegateReceiverFlow(instructions, index, parameter, body, branchTargets);

            bool AtBoundary(int offset) => branchTargets.Contains(offset) || regions.Any(region =>
                offset == region.TryOffset || offset == (long)region.TryOffset + region.TryLength ||
                offset == region.HandlerOffset || offset == (long)region.HandlerOffset + region.HandlerLength ||
                region.Kind == ExceptionRegionKind.Filter && offset == region.FilterOffset);
        }

        private Node? ReadDelegateProducer(List<LookupInstruction> instructions, int producer, Func<int, bool> atBoundary)
        {
            var op = instructions[producer];
            var decoder = EvidenceDecoder;
            if (op.Name == "call") return VerifiedArrayCallResult(op);
            if (op.Name == "ldsfld" && MetadataTokens.EntityHandle(op.Value) is { Kind: HandleKind.FieldDefinition } fieldToken)
            {
                var field = metadata.GetFieldDefinition((FieldDefinitionHandle)fieldToken);
                if ((field.Attributes & (FieldAttributes.Static | FieldAttributes.InitOnly)) !=
                        (FieldAttributes.Static | FieldAttributes.InitOnly) ||
                    field.GetRelativeVirtualAddress() != 0 ||
                    field.GetDeclaringType() == default ||
                    field.DecodeSignature(EvidenceDecoder, null) is not { } fieldType ||
                    !IsReference(fieldType)) return null;
                var owner = EvidenceDecoder.Type(field.GetDeclaringType());
                if (owner.Assembly != ownIdentity) return null;
                return fieldType;
            }
            if (op.Name == "ldstr")
                return decoder.GetPrimitiveType(PrimitiveTypeCode.String);
            if (op.Name is "castclass" or "isinst")
            {
                var converted = decoder.Type(MetadataTokens.EntityHandle(op.Value));
                return HasKnownReferenceDefinition(converted) ? converted : null;
            }
            if (op.Name == "newobj")
            {
                var ctor = MetadataTokens.EntityHandle(op.Value);
                EntityHandle owner;
                BlobHandle signature;
                switch (ctor.Kind)
                {
                    case HandleKind.MethodDefinition:
                        var definition = metadata.GetMethodDefinition((MethodDefinitionHandle)ctor);
                        if (!metadata.StringComparer.Equals(definition.Name, ".ctor")) return null;
                        owner = definition.GetDeclaringType();
                        signature = definition.Signature;
                        break;
                    case HandleKind.MemberReference:
                        var reference = metadata.GetMemberReference((MemberReferenceHandle)ctor);
                        if (reference.GetKind() != MemberReferenceKind.Method ||
                            !metadata.StringComparer.Equals(reference.Name, ".ctor")) return null;
                        owner = reference.Parent;
                        signature = reference.Signature;
                        break;
                    default:
                        return null;
                }
                var shape = decoder.Method(signature);
                if (shape.Header != 0x20 || shape.Arity != 0 || shape.Return is not
                    { Kind: NodeKind.Primitive, Name: "System.Void" }) return null;
                var constructed = decoder.Type(owner);
                return HasKnownReferenceDefinition(constructed, requireConcrete: true) ? constructed : null;
            }

            // Roslyn may keep a freshly allocated vector on the stack while filling
            // primitive elements. Each recognized store consumes the duplicate only.
            int stores = 0;
            while (producer >= 4 && stores < 64 && IsPrimitiveVectorStore(instructions[producer].Name))
            {
                if (instructions[producer - 3].Name != "dup" ||
                    !TryGetInteger(instructions[producer - 2], out int elementIndex) ||
                    elementIndex < 0 || !TryGetInteger(instructions[producer - 1], out _))
                    return null;
                for (int i = producer - 3; i <= producer; i++)
                    if (atBoundary(instructions[i].Offset)) return null;
                stores++;
                producer -= 4;
            }
            var allocation = instructions[producer];
            if (allocation.Name != "newarr" || stores != 0 && atBoundary(allocation.Offset)) return null;
            var element = decoder.Type(MetadataTokens.EntityHandle(allocation.Value));
            // Primitive type tokens may use names where the delegate signature uses element codes.
            if (element.Kind == NodeKind.Named && VerifiedRuntimeType(element) is { IsPrimitive: true } &&
                element.Name.StartsWith("System.", StringComparison.Ordinal) &&
                Enum.TryParse<PrimitiveTypeCode>(element.Name.AsSpan(7), out var primitive) &&
                element.Name == "System." + primitive)
                element = decoder.GetPrimitiveType(primitive);
            if (element.Kind != NodeKind.Primitive && !HasKnownReferenceDefinition(element))
                return null;
            return decoder.GetSZArrayType(element);

        }

        // Follow the value feeding the binding and each reaching local definition.
        // Edges carrying a stack value may only be fallthrough or an unconditional
        // branch. Locals can be copied, but their addresses must never be exposed.
        private bool ProveDelegateReceiverFlow(List<LookupInstruction> ops, int binding, Node parameter,
            MethodBodyBlock body, HashSet<int> targets)
        {
            if (!body.LocalVariablesInitialized || !body.ExceptionRegions.IsEmpty || ops.Count > 2048)
                return false;
            var locals = body.LocalSignature.IsNil ? [] :
                DecodeEvidenceLocals(metadata.GetStandaloneSignature(body.LocalSignature));
            var offsets = Enumerable.Range(0, ops.Count).ToDictionary(i => ops[i].Offset);
            var predecessors = new List<int>?[ops.Count];
            var addressTaken = new HashSet<int>();
            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                if (Slot(op, "ldloca") is int addressed and >= 0) addressTaken.Add(addressed);
                if (op.Operand == OperandType.InlineSwitch) return false;
                if (op.Operand is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget)
                {
                    if (!offsets.TryGetValue(op.End + op.Value, out var target)) return false;
                    Add(target, i);
                }
                if (i + 1 < ops.Count && op.Name is not ("br" or "br.s" or "leave" or "leave.s" or
                    "ret" or "throw" or "rethrow" or "endfinally" or "endfilter" or "jmp"))
                    Add(i + 1, i);
            }

            int remaining = 512;
            bool typed = false;
            var active = new HashSet<(int, int)>();
            var proven = new HashSet<(int, int)>();
            return ValueBefore(binding, parameter, 0) && typed;

            void Add(int destination, int source) => (predecessors[destination] ??= []).Add(source);

            bool ValueBefore(int index, Node expected, int depth)
            {
                if (index == 0 || --remaining < 0 || depth >= 64 || predecessors[index] is not { } incoming) return false;
                return incoming.All(i => ValueFrom(i, expected, depth + 1));
            }

            bool ValueFrom(int index, Node expected, int depth)
            {
                var op = ops[index];
                if (op.Name is "br" or "br.s") return ValueBefore(index, expected, depth);
                if (op.Operand is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget) return false;
                if (op.Name == "ldnull") return true;
                if (Slot(op, "ldloc") is int local and >= 0)
                    return (uint)local < locals.Length && !addressTaken.Contains(local) &&
                        HasKnownReferenceDefinition(locals[local]) && IsBoundReceiverCompatible(locals[local], expected) &&
                        LocalBefore(index, local, depth);
                if (ReadDelegateProducer(ops, index, targets.Contains) is not { } actual ||
                    !IsBoundReceiverCompatible(actual, expected)) return false;
                typed = true;
                return true;
            }

            bool LocalBefore(int index, int slot, int depth)
            {
                var key = (index, slot);
                if (proven.Contains(key)) return true;
                if (--remaining < 0 || depth >= 64 || !active.Add(key)) return false;
                bool valid = predecessors[index] is not { } incoming || incoming.All(i =>
                    Slot(ops[i], "stloc") == slot ? ValueBefore(i, locals[slot], depth + 1)
                    : LocalBefore(i, slot, depth + 1));
                active.Remove(key);
                if (valid) proven.Add(key);
                return valid;
            }
        }

        // Check the called member against the verified runtime definition before
        // treating its array result as an actual value producer.
        private Node? VerifiedArrayCallResult(LookupInstruction op)
        {
            if (op.Name != "call" || MetadataTokens.EntityHandle(op.Value) is not
                { Kind: HandleKind.MethodSpecification } token) return null;
            var spec = metadata.GetMethodSpecification((MethodSpecificationHandle)token);
            if (spec.Method.Kind != HandleKind.MemberReference) return null;
            var reference = metadata.GetMemberReference((MemberReferenceHandle)spec.Method);
            var owner = EvidenceDecoder.Type(reference.Parent);
            if (reference.GetKind() != MemberReferenceKind.Method ||
                VerifiedRuntimeType(owner) is not { IsGenericType: false } runtime) return null;
            var declared = EvidenceDecoder.Method(reference.Signature);
            var arguments = EvidenceDecoder.MethodArguments(spec);
            if (declared.Header != 0x10 || declared.Arity != arguments.Length ||
                declared.Return.Kind != NodeKind.SzArray) return null;
            var result = declared.Return.Substitute([], arguments);
            var name = metadata.GetString(reference.Name);
            foreach (var method in runtime.GetMember(name, MemberTypes.Method,
                BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).OfType<MethodInfo>())
            {
                if (!method.IsGenericMethodDefinition || method.GetGenericArguments().Length != declared.Arity ||
                    method.CallingConvention != CallingConventions.Standard || !method.ReturnType.IsSZArray)
                    continue;
                var actual = new MethodShape(0x10, declared.Arity, SignatureType(method.ReturnType),
                    method.GetParameters().Select(p => SignatureType(p.ParameterType)).ToImmutableArray());
                if (declared.Same(actual, SameRuntimeType)) return result;
            }
            return null;

            static Node SignatureType(Type type)
            {
                if (type.IsGenericMethodParameter)
                    return RuntimeType(type) with { Kind = NodeKind.MethodParameter };
                if (type.IsSZArray)
                    return new(NodeKind.SzArray, "", "", [SignatureType(type.GetElementType()!)]);
                if (type.IsConstructedGenericType)
                    return new(NodeKind.Generic, "", "", type.GetGenericArguments().Select(SignatureType)
                        .ToImmutableArray().Insert(0, RuntimeType(type.GetGenericTypeDefinition())));
                return RuntimeType(type);
            }
        }

        private bool HasKnownReferenceDefinition(Node type, bool requireConcrete = false)
        {
            if (type.Kind is NodeKind.SzArray or NodeKind.Array) return !requireConcrete;
            var definition = type.Kind == NodeKind.Generic ? type.Children[0] : type;
            return definition.Kind == NodeKind.Named && ReferenceDefinition(definition) is { IsValueType: false } fact
                && (!requireConcrete || !fact.IsInterface);
        }

        private static bool IsPrimitiveVectorStore(string op) => op is "stelem.i1" or "stelem.i2" or "stelem.i4";

        private bool IsBoundReceiverCompatible(Node receiver, Node parameter)
        {
            if (Convertible(receiver, parameter)) return true;
            // Vectors implement IEnumerable<T>; the regular metadata parent walk
            // cannot see that runtime-provided interface on an array signature.
            return receiver.Kind == NodeKind.SzArray && parameter.Kind == NodeKind.Generic &&
                parameter.Children is [var definition, var element] &&
                definition is { Kind: NodeKind.Named, Name: "System.Collections.Generic.IEnumerable`1" } &&
                VerifiedRuntimeType(definition) == typeof(IEnumerable<>) &&
                Convertible(receiver.Children[0], element);
        }
    }
}
