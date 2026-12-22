using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection;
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
            if (!TryStaticSpanInitializer(operand, out _, out int width) || width == 0) return false;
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
                if (arguments.ReadByte() == 0x0a && arguments.ReadCompressedInteger() == 1)
                {
                    var element = arguments.ReadByte();
                    if (element == (byte)SignatureTypeKind.ValueType)
                        width = ElementWidth(EnumStorage(arguments.ReadTypeHandle()));
                    else if (arguments.RemainingBytes == 0)
                        width = ElementWidth((SignatureTypeCode)element);
                }
            }
            return true;
        }

        private SignatureTypeCode EnumStorage(EntityHandle handle)
        {
            SignatureTypeCode storage;
            if (handle.Kind == HandleKind.TypeDefinition)
            {
                var type = metadata.GetTypeDefinition((TypeDefinitionHandle)handle);
                if (!IsFrameworkTypeReference(type.BaseType, "System", "Enum") ||
                    (type.Attributes & (TypeAttributes.LayoutMask | TypeAttributes.Sealed)) != TypeAttributes.Sealed ||
                    !type.GetLayout().IsDefault || type.GetGenericParameters().Count != 0)
                    return SignatureTypeCode.Invalid;
                var instanceFields = type.GetFields().Where(h =>
                    (metadata.GetFieldDefinition(h).Attributes & FieldAttributes.Static) == 0).Take(2).ToArray();
                if (instanceFields is not [var fieldHandle]) return SignatureTypeCode.Invalid;
                var field = metadata.GetFieldDefinition(fieldHandle);
                if (!metadata.StringComparer.Equals(field.Name, "value__") ||
                    (field.Attributes & FieldAttributes.RTSpecialName) == 0 || !field.GetMarshallingDescriptor().IsNil)
                    return SignatureTypeCode.Invalid;
                var signature = metadata.GetBlobReader(field.Signature);
                if (signature.Length != 2 || signature.ReadByte() != (byte)SignatureKind.Field)
                    return SignatureTypeCode.Invalid;
                storage = (SignatureTypeCode)signature.ReadByte();
            }
            else if (handle.Kind == HandleKind.TypeReference &&
                VerifiedRuntimeType(EvidenceDecoder.Type(handle)) is { IsEnum: true } type)
            {
                storage = System.Type.GetTypeCode(Enum.GetUnderlyingType(type)) switch
                {
                    TypeCode.SByte => SignatureTypeCode.SByte,
                    TypeCode.Byte => SignatureTypeCode.Byte,
                    TypeCode.Int16 => SignatureTypeCode.Int16,
                    TypeCode.UInt16 => SignatureTypeCode.UInt16,
                    TypeCode.Int32 => SignatureTypeCode.Int32,
                    TypeCode.UInt32 => SignatureTypeCode.UInt32,
                    TypeCode.Int64 => SignatureTypeCode.Int64,
                    TypeCode.UInt64 => SignatureTypeCode.UInt64,
                    _ => SignatureTypeCode.Invalid
                };
            }
            else return SignatureTypeCode.Invalid;

            return storage is SignatureTypeCode.SByte or SignatureTypeCode.Byte or SignatureTypeCode.Int16 or
                SignatureTypeCode.UInt16 or SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 or
                SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 ? storage : SignatureTypeCode.Invalid;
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
