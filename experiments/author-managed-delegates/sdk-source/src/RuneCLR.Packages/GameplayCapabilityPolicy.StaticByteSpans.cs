using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly HashSet<int> staticByteSpanConstructors = [];
        private readonly HashSet<int> provenStaticByteSpanConstructors = [];
        private bool decodingStaticByteSpanConstructor;

        private void CollectStaticByteSpanConstructors()
        {
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (member.GetKind() != MemberReferenceKind.Method || metadata.GetString(member.Name) != ".ctor" ||
                    member.Parent.Kind != HandleKind.TypeSpecification ||
                    !metadata.GetBlobBytes(member.Signature).AsSpan().SequenceEqual(new byte[] { 0x20, 0x02, 0x01, 0x0f, 0x01, 0x08 }))
                    continue;
                var parent = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)member.Parent).Signature);
                // Exactly the trusted BCL value type ReadOnlySpan<byte>, not an
                // author-named substitute, mutable Span, other T, or modified type.
                if (parent.ReadByte() != 0x15 || parent.ReadByte() != 0x11 ||
                    !IsInitializerFrameworkType(parent.ReadTypeHandle(), "System", "ReadOnlySpan`1") ||
                    parent.ReadCompressedInteger() != 1 || parent.ReadByte() != 0x05 || parent.RemainingBytes != 0)
                    continue;
                staticByteSpanConstructors.Add(MetadataTokens.GetToken(handle));
            }
        }

        private void CheckStaticByteSpanConstruction(byte[] bytes, ushort opcode, int start, int end,
            int addressStart, int dataStart, int lengthStart, int token, HashSet<int> branchTargets, ImmutableArray<ExceptionRegion> regions,
            ImmutableArray<Shape> locals)
        {
            // C# UTF-8 literals (and constant byte spans) lower to this bounded
            // three-instruction group. No native address is supplied by the author.
            if (opcode is not (0x73 or 0x28) || dataStart < 0 || lengthStart != dataStart + 5 ||
                bytes[dataStart] != 0x7f || !TryConstantLength(bytes, lengthStart, start, out var length))
                throw Invalid("A static byte-span constructor requires adjacent initialized-data address, constant length and construction.");
            var groupStart = dataStart;
            if (opcode == 0x28)
            {
                // Release C# often constructs directly into a local rather than
                // using newobj. Its destination must be the address of an exact
                // ReadOnlySpan<byte> local; a supplied/foreign reference is denied.
                int index = -1;
                if (addressStart >= 0 && bytes[addressStart] == 0x12 && addressStart + 2 == dataStart)
                    index = bytes[addressStart + 1];
                else if (addressStart >= 0 && addressStart + 4 == dataStart && bytes[addressStart] == 0xfe && bytes[addressStart + 1] == 0x0d)
                    index = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(addressStart + 2, 2));
                var constructor = metadata.GetMemberReference((MemberReferenceHandle)MetadataTokens.EntityHandle(token));
                var target = Type(constructor.Parent);
                if (index < 0 || index >= locals.Length || locals[index].Assembly != target.Assembly ||
                    locals[index].SignatureName != target.SignatureName)
                    throw Invalid("A static byte-span call constructor requires an exact owned byte-span local destination.");
                groupStart = addressStart;
            }
            var handle = MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(dataStart + 1, 4)));
            if (handle.Kind != HandleKind.FieldDefinition)
                throw Invalid("A static byte span must use an owned initialized RVA field.");
            var size = BoundedInitializerFieldSize((FieldDefinitionHandle)handle);
            if (size <= 0 || length < 0 || length > size)
                throw Invalid("Static byte-span length exceeds its initialized field extent.");
            if (branchTargets.Any(target => target > groupStart && target < end))
                throw Invalid("A static byte-span initializer cannot have an interior branch/switch entry.");
            foreach (var region in regions)
                if (new[] { region.TryOffset, (long)region.TryOffset + region.TryLength,
                    region.HandlerOffset, (long)region.HandlerOffset + region.HandlerLength,
                    region.Kind == ExceptionRegionKind.Filter ? region.FilterOffset : -1L }
                    .Any(boundary => boundary > groupStart && boundary < end))
                    throw Invalid("A static byte-span initializer cannot cross an exception-region boundary.");
            provenStaticByteSpanConstructors.Add(token);
        }

        private static bool TryConstantLength(byte[] bytes, int start, int end, out int length)
        {
            length = -1;
            if (start < 0 || start >= end) return false;
            var opcode = bytes[start];
            if (opcode is >= 0x15 and <= 0x1e && end == start + 1)
                length = opcode - 0x16;
            else if (opcode == 0x1f && end == start + 2)
                length = (sbyte)bytes[start + 1];
            else if (opcode == 0x20 && end == start + 5)
                length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(start + 1, 4));
            else return false;
            return true;
        }
    }
}
