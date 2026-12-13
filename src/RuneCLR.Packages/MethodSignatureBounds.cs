using System.Reflection.Metadata;

namespace RuneCLR.Packages;

// A wide record may have hundreds of individually small parameter types. Bound
// the total work and each type separately before SignatureDecoder allocates from
// compressed counts or recurses. The normal policy still decodes every type.
internal static class MethodSignatureBounds
{
    internal static void Check(MetadataReader reader, BlobHandle handle)
    {
        var blob = reader.GetBlobReader(handle);
        if (blob.Length > 16 * 1024) throw Invalid("method signature byte budget");
        var header = blob.ReadSignatureHeader();
        if (header.Kind != SignatureKind.Method) throw Invalid("expected method");
        if (header.IsGeneric && blob.ReadCompressedInteger() is < 1 or > ushort.MaxValue)
            throw Invalid("generic arity");
        int count = blob.ReadCompressedInteger();
        if (count > 4096 || count >= blob.RemainingBytes) throw Invalid("parameter count");
        for (int i = 0; i <= count; ++i)
        {
            int start = blob.Offset;
            Type(ref blob, 0);
            if (blob.Offset - start > 512) throw Invalid("individual signature type byte budget");
        }
        if (blob.RemainingBytes != 0) throw Invalid("trailing data");
    }

    private static void Type(ref BlobReader blob, int depth)
    {
        if (depth > 64) throw Invalid("type nesting");
        switch ((SignatureTypeCode)blob.ReadByte())
        {
            case >= SignatureTypeCode.Void and <= SignatureTypeCode.String:
            case SignatureTypeCode.IntPtr or SignatureTypeCode.UIntPtr or SignatureTypeCode.Object or SignatureTypeCode.TypedReference:
                return;
            case SignatureTypeCode.GenericMethodParameter or SignatureTypeCode.GenericTypeParameter:
            case (SignatureTypeCode)0x11 or (SignatureTypeCode)0x12: // VALUETYPE / CLASS
                blob.ReadCompressedInteger();
                return;
            case SignatureTypeCode.RequiredModifier or SignatureTypeCode.OptionalModifier:
                blob.ReadCompressedInteger();
                Type(ref blob, depth + 1);
                return;
            case SignatureTypeCode.ByReference or SignatureTypeCode.Pointer or SignatureTypeCode.SZArray:
                Type(ref blob, depth + 1);
                return;
            case SignatureTypeCode.Array:
                Type(ref blob, depth + 1);
                int rank = blob.ReadCompressedInteger();
                if (rank is < 1 or > 32) throw Invalid("array rank");
                int sizes = blob.ReadCompressedInteger();
                if (sizes > rank) throw Invalid("array sizes");
                for (int i = 0; i < sizes; i++) blob.ReadCompressedInteger();
                int bounds = blob.ReadCompressedInteger();
                if (bounds > rank) throw Invalid("array bounds");
                for (int i = 0; i < bounds; i++) blob.ReadCompressedSignedInteger();
                return;
            case SignatureTypeCode.GenericTypeInstance:
                if (blob.ReadByte() is not (0x11 or 0x12)) throw Invalid("generic type");
                blob.ReadCompressedInteger();
                int count = blob.ReadCompressedInteger();
                if (count is < 1 or > 512 || count > blob.RemainingBytes) throw Invalid("type argument count");
                for (int i = 0; i < count; i++) Type(ref blob, depth + 1);
                return;
            case SignatureTypeCode.FunctionPointer:
                throw Invalid("Function-pointer signatures are unsupported.");
            default:
                throw Invalid("unsupported type or calling convention");
        }
    }

    private static InvalidDataException Invalid(string reason) => new("Invalid method signature: " + reason);
}
