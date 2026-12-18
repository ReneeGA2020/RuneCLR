using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly HashSet<MemberReferenceHandle> provenStaticSpanInitializers = [];

        private bool IsStaticSpanInitializer(byte[] il, int token, FieldDefinitionHandle field,
            HashSet<int> branchTargets, ImmutableArray<ExceptionRegion> regions)
        {
            int call = token + 5;
            if (call > il.Length - 5 || il[call] != 0x28) return false;
            var operand = MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(call + 1, 4)));
            if (!TryStaticSpanInitializer(operand, out _, out int width)) return false;
            int size = CompilerDataSize(field);
            int rva = metadata.GetFieldDefinition(field).GetRelativeVirtualAddress();
            return size >= width && size % width == 0 && rva % width == 0 &&
                !branchTargets.Contains(call) && !regions.Any(region =>
                    Interior(region.TryOffset) || Interior((long)region.TryOffset + region.TryLength) ||
                    Interior(region.HandlerOffset) || Interior((long)region.HandlerOffset + region.HandlerLength) ||
                    region.Kind == ExceptionRegionKind.Filter && Interior(region.FilterOffset));

            bool Interior(long boundary) => boundary > token && boundary < call + 5;
        }

        private bool TryStaticSpanInitializer(EntityHandle operand, out MemberReferenceHandle member, out int width)
        {
            member = default;
            width = 0;
            var target = operand.Kind == HandleKind.MethodSpecification
                ? metadata.GetMethodSpecification((MethodSpecificationHandle)operand).Method
                : operand;
            if (target.Kind != HandleKind.MemberReference) return false;
            var candidate = metadata.GetMemberReference((MemberReferenceHandle)target);
            if (candidate.GetKind() != MemberReferenceKind.Method ||
                !metadata.StringComparer.Equals(candidate.Name, "CreateSpan") ||
                !IsFrameworkTypeReference(candidate.Parent, "System.Runtime.CompilerServices", "RuntimeHelpers"))
                return false;

            BoundedSignature.Check(metadata, candidate.Signature, SignatureKind.Method);
            var signature = metadata.GetBlobReader(candidate.Signature);
            // static ReadOnlySpan<!!0> CreateSpan<!!0>(RuntimeFieldHandle)
            if (signature.ReadByte() != 0x10 || signature.ReadCompressedInteger() != 1 ||
                signature.ReadCompressedInteger() != 1 || signature.ReadByte() != 0x15 ||
                signature.ReadByte() != 0x11 ||
                !IsFrameworkTypeReference(signature.ReadTypeHandle(), "System", "ReadOnlySpan`1") ||
                signature.ReadCompressedInteger() != 1 || signature.ReadByte() != 0x1e ||
                signature.ReadCompressedInteger() != 0 || signature.ReadByte() != 0x11 ||
                !IsFrameworkTypeReference(signature.ReadTypeHandle(), "System", "RuntimeFieldHandle") ||
                signature.RemainingBytes != 0) return false;

            member = (MemberReferenceHandle)target;
            if (operand.Kind == HandleKind.MethodSpecification)
            {
                var spec = metadata.GetMethodSpecification((MethodSpecificationHandle)operand);
                BoundedSignature.Check(metadata, spec);
                var arguments = metadata.GetBlobReader(spec.Signature);
                if (arguments.ReadByte() == 0x0a && arguments.ReadCompressedInteger() == 1 &&
                    arguments.RemainingBytes == 1)
                    width = ElementWidth((SignatureTypeCode)arguments.ReadByte());
            }
            return true;
        }

        private void CheckStaticSpanInitializerUse(byte[] il, ushort opcode, int start, int previous,
            int operand, HashSet<int> branchTargets, ImmutableArray<ExceptionRegion> regions)
        {
            if (!TryStaticSpanInitializer(MetadataTokens.EntityHandle(operand), out var member, out int width)) return;
            if (opcode != 0x28 || width == 0 || previous != start - 5 || previous < 0 || il[previous] != 0xd0 ||
                MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(previous + 1, 4))) is not
                    { Kind: HandleKind.FieldDefinition } field ||
                !IsStaticSpanInitializer(il, previous, (FieldDefinitionHandle)field, branchTargets, regions))
                throw Invalid("A static span initializer requires a direct call consuming an adjacent, aligned compiler data token.");
            provenStaticSpanInitializers.Add(member);
        }
    }
}
