using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly HashSet<TypeReferenceHandle> unmanagedConstraintMarkers = [];
        private readonly Dictionary<TypeSpecificationHandle, EntityHandle> unmanagedConstraintTypes = [];
        private readonly HashSet<GenericParameterConstraintHandle> unmanagedConstraintUses = [];

        // C# encodes `where T : unmanaged` as ValueType modreq(UnmanagedType)
        // plus IsUnmanagedAttribute on that exact generic parameter. This only
        // describes a constraint; it grants no interop type/member/IL authority.
        private void CollectUnmanagedConstraints()
        {
            if (resolveVerifiedRuntime is null) return;
            for (int row = 1; row <= metadata.GetTableRowCount(TableIndex.GenericParamConstraint); row++)
            {
                signatureWork.Charge(0);
                var handle = MetadataTokens.GenericParameterConstraintHandle(row);
                var constraint = metadata.GetGenericParameterConstraint(handle);
                if (constraint.Type.Kind != HandleKind.TypeSpecification) continue;
                var specification = (TypeSpecificationHandle)constraint.Type;
                var encoded = metadata.GetTypeSpecification(specification).Signature;
                BoundedSignature.Check(metadata, encoded, null, budget: signatureWork);
                var blob = metadata.GetBlobReader(encoded);
                if (blob.RemainingBytes < 4 || blob.ReadByte() != 0x1f ||
                    blob.ReadTypeHandle() is not { Kind: HandleKind.TypeReference } modifier ||
                    !IsRuntimeType(modifier, typeof(UnmanagedType)) || blob.ReadByte() != 0x12) continue;
                var baseType = blob.ReadTypeHandle();
                if (blob.RemainingBytes != 0 || !IsRuntimeType(baseType, typeof(ValueType))) continue;
                var parameter = metadata.GetGenericParameter(constraint.Parameter);
                if ((parameter.Attributes & GenericParameterAttributes.SpecialConstraintMask) !=
                    (GenericParameterAttributes.NotNullableValueTypeConstraint | GenericParameterAttributes.DefaultConstructorConstraint)) continue;
                bool marked = false;
                foreach (var attributeHandle in parameter.GetCustomAttributes())
                {
                    var attribute = metadata.GetCustomAttribute(attributeHandle);
                    if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                    var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                    if (IsRuntimeType(constructor.Parent, typeof(IsUnmanagedAttribute)) &&
                        metadata.StringComparer.Equals(constructor.Name, ".ctor") &&
                        metadata.GetBlobBytes(constructor.Signature).AsSpan().SequenceEqual(new byte[] { 0x20, 0, 1 }) &&
                        metadata.GetBlobBytes(attribute.Value).AsSpan().SequenceEqual(new byte[] { 1, 0, 0, 0 })) marked = true;
                }
                if (!marked) continue;
                unmanagedConstraintMarkers.Add((TypeReferenceHandle)modifier);
                unmanagedConstraintTypes[specification] = baseType;
                unmanagedConstraintUses.Add(handle);
            }
        }
    }
}
