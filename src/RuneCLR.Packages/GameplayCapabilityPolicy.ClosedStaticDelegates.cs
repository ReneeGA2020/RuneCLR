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
        private Node? ReadBoundDelegateReceiver(List<LookupInstruction> instructions,
            int functionOffset, HashSet<int> branchTargets, ImmutableArray<ExceptionRegion> regions)
        {
            int index = instructions.BinarySearch(new(functionOffset, 0, "", default, 0),
                DelegateInstructionOrder);
            if (index <= 0 || AtBoundary(functionOffset)) return null;
            int producer = index - 1;
            var op = instructions[producer];
            var decoder = EvidenceDecoder;
            // A local or argument load carries no independently verified
            // value provenance at this binding site.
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
                    if (AtBoundary(instructions[i].Offset)) return null;
                stores++;
                producer -= 4;
            }
            var allocation = instructions[producer];
            if (allocation.Name != "newarr" || stores != 0 && AtBoundary(allocation.Offset)) return null;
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

            bool AtBoundary(int offset) => branchTargets.Contains(offset) || regions.Any(region =>
                offset == region.TryOffset || offset == (long)region.TryOffset + region.TryLength ||
                offset == region.HandlerOffset || offset == (long)region.HandlerOffset + region.HandlerLength ||
                region.Kind == ExceptionRegionKind.Filter && offset == region.FilterOffset);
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
