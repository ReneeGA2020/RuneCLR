using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace RuneCLR.Packages;

/// <summary>Checks the encoded grammar and its resource bounds before SignatureDecoder allocates
/// collections or recurses. The existing type providers still enforce capability policy.</summary>
internal static class BoundedSignature
{
    private const int MaxMethodBytes = 16 * 1024;
    private const int MaxMethodItems = 4096;
    private const int MaxTypeDepth = 64;
    internal const int MaxNestedTypeSpecificationBytes = 1024;

    // These distinct wire values are both returned as TypeHandle by ReadSignatureTypeCode.
    private const SignatureTypeCode ValueType = (SignatureTypeCode)0x11;
    private const SignatureTypeCode Class = (SignatureTypeCode)0x12;

    // Encoded bytes bound the grammar's work: every node and every coded
    // operand consumes bytes. Charge repeated scans and nested blobs as well
    // as unique entries. Multiple passes over a maximum-sized image fit.
    internal sealed class WorkBudget(int maximum = 4 * ManagedAssemblyInspector.MaximumImageBytes)
    {
        private int remaining = maximum;
        private long chargedUnits;

        internal long ChargedUnits => chargedUnits;

        internal void Charge(int bytes)
        {
            if (bytes >= remaining)
                throw Invalid("Assembly exceeds the cumulative signature inspection budget.");
            remaining -= bytes + 1;
            chargedUnits += (long)bytes + 1;
        }

        internal void ChargeUnits(long units)
        {
            if (units <= 0) return;
            if (units > remaining)
                throw Invalid("Assembly exceeds the cumulative signature inspection budget.");
            remaining -= (int)units;
            chargedUnits += units;
        }
    }

    internal static void Check(MetadataReader metadata, MethodSpecification method, WorkBudget? budget = null)
    {
        var signature = method.Method.Kind switch
        {
            HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)method.Method).Signature,
            HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)method.Method).Signature,
            _ => throw Invalid("Invalid method specification target.")
        };
        var target = metadata.GetBlobReader(signature);
        var header = target.ReadSignatureHeader();
        if ((header.RawValue & ~0x20) != 0x10)
            throw Invalid("A method specification requires a managed generic method target.");
        var arity = ReadCount(ref target, MaxMethodItems, minimum: 1, fit: false);
        Check(metadata, method.Signature, SignatureKind.MethodSpecification, arity, budget);
    }

    internal static void Check(MetadataReader metadata, BlobHandle handle, SignatureKind? kind, int methodArity = 0,
        WorkBudget? budget = null)
    {
        var blob = metadata.GetBlobReader(handle);
        var limit = kind switch
        {
            SignatureKind.Method or SignatureKind.MethodSpecification or SignatureKind.LocalVariables => MaxMethodBytes,
            _ => 512
        };
        if (blob.Length > limit)
            throw Invalid($"Signature exceeds the {limit}-byte profile limit.");
        budget?.Charge(blob.Length);

        if (kind is null)
            ReadType(metadata, ref blob, 0);
        else
        {
            var header = blob.ReadSignatureHeader();
            var allowedFlags = kind switch
            {
                SignatureKind.Method => 0x30,
                SignatureKind.Property => 0x20,
                _ => 0
            };
            if ((header.RawValue & ~allowedFlags) != (int)kind.Value)
                throw Invalid("Unsupported signature header. Vararg, explicit-this and unmanaged calling conventions are unsupported.");

            switch (kind)
            {
                case SignatureKind.Field:
                    ReadType(metadata, ref blob, 0, allowByRef: true);
                    break;
                case SignatureKind.Method:
                case SignatureKind.Property:
                    if (header.IsGeneric)
                        ReadCount(ref blob, MaxMethodItems, minimum: 1, fit: false);
                    var count = ReadCount(ref blob, MaxMethodItems);
                    ReadMethodType(metadata, ref blob, allowVoid: kind == SignatureKind.Method, allowByRef: true);
                    for (var i = 0; i < count; i++)
                        ReadMethodType(metadata, ref blob, allowByRef: true);
                    break;
                case SignatureKind.MethodSpecification:
                    var arguments = ReadCount(ref blob, MaxMethodItems, minimum: 1);
                    if (arguments != methodArity)
                        throw Invalid("Method specification argument count does not match the target arity.");
                    for (var i = 0; i < arguments; i++)
                        ReadMethodType(metadata, ref blob);
                    break;
                case SignatureKind.LocalVariables:
                    var locals = ReadCount(ref blob, MaxMethodItems);
                    for (var i = 0; i < locals; i++)
                        ReadMethodType(metadata, ref blob, allowByRef: true, allowPinned: true);
                    break;
            }
        }

        if (blob.RemainingBytes != 0)
            throw Invalid("Trailing signature data.");
    }

    // A large list of ordinary arguments must not enlarge the budget for one type.
    private static void ReadMethodType(MetadataReader metadata, ref BlobReader blob,
        bool allowVoid = false, bool allowByRef = false, bool allowPinned = false)
    {
        var start = blob.Offset;
        ReadType(metadata, ref blob, 0, allowVoid, allowByRef, allowPinned);
        if (blob.Offset - start > 512) throw Invalid("Individual signature type exceeds 512 bytes.");
    }

    private static void ReadTypes(MetadataReader metadata, ref BlobReader blob, int count, int depth,
        bool allowByRef = false, bool allowPinned = false)
    {
        for (var i = 0; i < count; i++)
            ReadType(metadata, ref blob, depth, allowByRef: allowByRef, allowPinned: allowPinned);
    }

    private static void ReadType(MetadataReader metadata, ref BlobReader blob, int depth,
        bool allowVoid = false, bool allowByRef = false, bool allowPinned = false)
    {
        if (depth >= MaxTypeDepth)
            throw Invalid("Encoded signature type nesting exceeds the 64-level profile limit.");

        if (blob.RemainingBytes == 0) throw Invalid("Invalid signature: missing type.");

        switch ((SignatureTypeCode)blob.ReadByte())
        {
            case SignatureTypeCode.Void when allowVoid:
            case SignatureTypeCode.Boolean:
            case SignatureTypeCode.Char:
            case SignatureTypeCode.SByte:
            case SignatureTypeCode.Byte:
            case SignatureTypeCode.Int16:
            case SignatureTypeCode.UInt16:
            case SignatureTypeCode.Int32:
            case SignatureTypeCode.UInt32:
            case SignatureTypeCode.Int64:
            case SignatureTypeCode.UInt64:
            case SignatureTypeCode.Single:
            case SignatureTypeCode.Double:
            case SignatureTypeCode.String:
            case SignatureTypeCode.Object:
            case SignatureTypeCode.IntPtr:
            case SignatureTypeCode.UIntPtr:
            case SignatureTypeCode.TypedReference:
                return;
            case Class:
            case ValueType:
                ReadTypeHandle(metadata, ref blob);
                return;
            case SignatureTypeCode.GenericTypeParameter:
            case SignatureTypeCode.GenericMethodParameter:
                ReadCount(ref blob, MaxMethodItems - 1, fit: false);
                return;
            case SignatureTypeCode.GenericTypeInstance:
                if ((SignatureTypeCode)blob.ReadByte() is not (Class or ValueType))
                    throw Invalid("Invalid generic instance type kind.");
                ReadTypeHandle(metadata, ref blob);
                ReadTypes(metadata, ref blob, ReadCount(ref blob, MaxMethodItems, minimum: 1), depth + 1);
                return;
            case SignatureTypeCode.Array:
                ReadType(metadata, ref blob, depth + 1);
                var rank = ReadCount(ref blob, 32, minimum: 1, fit: false);
                var sizeCount = ReadCount(ref blob, rank);
                for (var i = 0; i < sizeCount; i++) _ = ReadCompressedInteger(ref blob);
                var boundCount = ReadCount(ref blob, rank);
                for (var i = 0; i < boundCount; i++) _ = ReadCompressedInteger(ref blob, signed: true);
                return;
            case SignatureTypeCode.SZArray:
            case SignatureTypeCode.ByReference when allowByRef:
                ReadType(metadata, ref blob, depth + 1);
                return;
            case SignatureTypeCode.Pointer:
                // The gameplay provider retains the exact static byte-span exception.
                ReadType(metadata, ref blob, depth + 1, allowVoid: true);
                return;
            case SignatureTypeCode.FunctionPointer:
                throw Invalid("Function-pointer signatures are unsupported.");
            case SignatureTypeCode.RequiredModifier:
            case SignatureTypeCode.OptionalModifier:
                ReadTypeHandle(metadata, ref blob, allowTypeSpec: true);
                ReadType(metadata, ref blob, depth + 1, allowVoid, allowByRef, allowPinned);
                return;
            case SignatureTypeCode.Pinned when allowPinned:
                ReadType(metadata, ref blob, depth + 1, allowByRef: allowByRef);
                return;
            default:
                throw Invalid("Invalid signature type shape.");
        }
    }

    private static void ReadTypeHandle(MetadataReader metadata, ref BlobReader blob, bool allowTypeSpec = false)
    {
        var coded = ReadCompressedInteger(ref blob);
        var table = (coded & 3) switch
        {
            0 => TableIndex.TypeDef,
            1 => TableIndex.TypeRef,
            2 when allowTypeSpec => TableIndex.TypeSpec,
            _ => throw Invalid("Invalid signature type handle.")
        };
        var row = coded >> 2;
        if (row == 0 || row > metadata.GetTableRowCount(table))
            throw Invalid("Invalid signature type handle row.");
    }

    private static int ReadCount(ref BlobReader blob, int maximum, int minimum = 0, bool fit = true)
    {
        var count = ReadCompressedInteger(ref blob);
        if (count < minimum || count > maximum || (fit && count > blob.RemainingBytes))
            throw Invalid("Signature count is out of bounds.");
        return count;
    }

    private static int ReadCompressedInteger(ref BlobReader blob, bool signed = false)
    {
        var start = blob.Offset;
        var read = signed ? blob.TryReadCompressedSignedInteger(out var value) : blob.TryReadCompressedInteger(out value);
        if (!read) throw Invalid("Invalid compressed integer in signature.");
        var shortest = signed
            ? value is >= -64 and <= 63 ? 1 : value is >= -8192 and <= 8191 ? 2 : 4
            : value <= 0x7f ? 1 : value <= 0x3fff ? 2 : 4;
        if (blob.Offset - start != shortest)
            throw Invalid("Non-canonical compressed integer in signature.");
        return value;
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
