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
        private bool IsStaticArrayInitializer(byte[] il, int array, int duplicate, int token,
            FieldDefinitionHandle field, HashSet<int> branchTargets, ImmutableArray<ExceptionRegion> regions)
        {
            // Roslyn emits newarr or a rectangular array constructor before dup, ldtoken, call. Keeping the field handle
            // within this basic block ensures no other instruction can consume it.
            var call = token + 5;
            if (array < 0 || array + 5 != duplicate || duplicate + 1 != token ||
                il[duplicate] != 0x25 || call > il.Length - 5 || il[call] != 0x28)
                return false;
            if (il[array] != 0x8D && (il[array] != 0x73 || !IsRectangularArrayInitializerConstructor(
                MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(array + 1, 4))))))
                return false;
            if (branchTargets.Contains(duplicate) || branchTargets.Contains(token) || branchTargets.Contains(call))
                return false;
            foreach (var region in regions)
            {
                if (Interior(region.TryOffset) || Interior((long)region.TryOffset + region.TryLength) ||
                    Interior(region.HandlerOffset) || Interior((long)region.HandlerOffset + region.HandlerLength) ||
                    region.Kind == ExceptionRegionKind.Filter && Interior(region.FilterOffset))
                    return false;
            }
            var target = MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(call + 1, 4)));
            return IsArrayInitializerMethod(target) && CompilerDataSize(field) > 0;

            bool Interior(long boundary) => boundary > array && boundary < call + 5;
        }

        private bool IsRectangularArrayInitializerConstructor(EntityHandle target)
        {
            if (target.Kind != HandleKind.MemberReference) return false;
            var method = metadata.GetMemberReference((MemberReferenceHandle)target);
            if (method.GetKind() != MemberReferenceKind.Method || !metadata.StringComparer.Equals(method.Name, ".ctor") ||
                method.Parent.Kind != HandleKind.TypeSpecification) return false;
            var type = metadata.GetTypeSpecification((TypeSpecificationHandle)method.Parent);
            BoundedSignature.Check(metadata, type.Signature, kind: null);
            var array = metadata.GetBlobReader(type.Signature);
            if (array.ReadSignatureTypeCode() != SignatureTypeCode.Array ||
                array.ReadSignatureTypeCode() is not (SignatureTypeCode.Boolean or SignatureTypeCode.Char or
                    SignatureTypeCode.SByte or SignatureTypeCode.Byte or
                    SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 or
                    SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 or
                    SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 or
                    SignatureTypeCode.Single or SignatureTypeCode.Double)) return false;
            int rank = array.ReadCompressedInteger();
            if (rank is < 2 or > 32 || array.ReadCompressedInteger() != 0) return false;
            int lowerBounds = array.ReadCompressedInteger();
            if (lowerBounds > rank) return false;
            for (int i = 0; i < lowerBounds; i++)
                if (array.ReadCompressedSignedInteger() != 0) return false;
            if (array.RemainingBytes != 0) return false;

            BoundedSignature.Check(metadata, method.Signature, SignatureKind.Method);
            var signature = metadata.GetBlobReader(method.Signature);
            if (signature.ReadByte() != 0x20 || signature.ReadCompressedInteger() != rank ||
                signature.ReadSignatureTypeCode() != SignatureTypeCode.Void) return false;
            for (int i = 0; i < rank; i++)
                if (signature.ReadSignatureTypeCode() != SignatureTypeCode.Int32) return false;
            return signature.RemainingBytes == 0;
        }

        private bool IsArrayInitializerMethod(EntityHandle target)
        {
            if (target.Kind != HandleKind.MemberReference) return false;
            var method = metadata.GetMemberReference((MemberReferenceHandle)target);
            if (method.GetKind() != MemberReferenceKind.Method || !metadata.StringComparer.Equals(method.Name, "InitializeArray") ||
                !IsFrameworkTypeReference(method.Parent, "System.Runtime.CompilerServices", "RuntimeHelpers")) return false;
            var signature = metadata.GetBlobReader(method.Signature);
            return signature.ReadByte() == 0x00 && signature.ReadCompressedInteger() == 2 &&
                signature.ReadByte() == 0x01 && signature.ReadByte() == 0x12 &&
                IsFrameworkTypeReference(signature.ReadTypeHandle(), "System", "Array") &&
                signature.ReadByte() == 0x11 &&
                IsFrameworkTypeReference(signature.ReadTypeHandle(), "System", "RuntimeFieldHandle") &&
                signature.RemainingBytes == 0;
        }

        private bool IsFrameworkTypeReference(EntityHandle handle, string @namespace, string name)
        {
            if (handle.Kind != HandleKind.TypeReference) return false;
            var type = metadata.GetTypeReference((TypeReferenceHandle)handle);
            if (!metadata.StringComparer.Equals(type.Namespace, @namespace) ||
                !metadata.StringComparer.Equals(type.Name, name) ||
                type.ResolutionScope.Kind != HandleKind.AssemblyReference) return false;
            var scope = (AssemblyReferenceHandle)type.ResolutionScope;
            var reference = metadata.GetAssemblyReference(scope);
            return reference.Culture.IsNil && (reference.Flags & (AssemblyFlags.Retargetable | AssemblyFlags.ContentTypeMask)) == 0 &&
                IsTrustedBclAssembly(ReferenceIdentity(scope));
        }

        private int CompilerDataSize(FieldDefinitionHandle handle)
        {
            var field = metadata.GetFieldDefinition(handle);
            const FieldAttributes required = FieldAttributes.Static | FieldAttributes.InitOnly | FieldAttributes.HasFieldRVA;
            var rva = field.GetRelativeVirtualAddress();
            var declaringHandle = field.GetDeclaringType();
            var declaring = metadata.GetTypeDefinition(declaringHandle);
            if ((field.Attributes & required) != required || rva <= 0 ||
                !metadata.StringComparer.Equals(declaring.Name, "<PrivateImplementationDetails>") ||
                !declaring.Namespace.IsNil || !declaring.GetDeclaringType().IsNil ||
                declaring.GetGenericParameters().Count != 0)
                return 0;
            var signature = metadata.GetBlobReader(field.Signature);
            if (signature.ReadByte() != 0x06) return 0;
            var kind = signature.ReadByte();
            var size = (SignatureTypeCode)kind switch
            {
                SignatureTypeCode.Byte or SignatureTypeCode.SByte => 1,
                SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 => 2,
                SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 => 4,
                SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 => 8,
                _ => 0
            };
            if (kind == 0x11)
            {
                var typeHandle = signature.ReadTypeHandle();
                if (typeHandle.Kind != HandleKind.TypeDefinition) return 0;
                var type = metadata.GetTypeDefinition((TypeDefinitionHandle)typeHandle);
                if (type.GetDeclaringType() != declaringHandle ||
                    !metadata.GetString(type.Name).StartsWith("__StaticArrayInitTypeSize=", StringComparison.Ordinal) ||
                    (type.Attributes & TypeAttributes.LayoutMask) != TypeAttributes.ExplicitLayout ||
                    type.GetGenericParameters().Count != 0 || type.GetFields().Count != 0 ||
                    !IsFrameworkTypeReference(type.BaseType, "System", "ValueType"))
                    return 0;
                size = type.GetLayout().Size;
            }
            return signature.RemainingBytes == 0 && size > 0 && size <= ManagedAssemblyInspector.MaximumImageBytes &&
                pe.PEHeaders.SectionHeaders.Any(section => rva >= section.VirtualAddress &&
                    (long)rva - section.VirtualAddress + size <= section.SizeOfRawData) &&
                pe.GetSectionData(rva).Length >= size ? size : 0;
        }
    }
}
