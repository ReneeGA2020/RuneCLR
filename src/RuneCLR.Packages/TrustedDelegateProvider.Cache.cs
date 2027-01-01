using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;

namespace RuneCLR.Packages;

public sealed partial class TrustedDelegateProvider
{
    private const uint CacheMagic0 = 0x50444352; // "RCDP"
    private const uint CacheMagic1 = 0x00003143; // "C1\0\0"
    private const int CacheFormatVersion = 1;
    private const int MaxCacheBytes = 8 * 1024 * 1024;
    private const int MaxCacheStrings = 262_144;
    private const int MaxCacheCollection = 262_144;
    private const int MaxCacheDepth = 64;

    /// <summary>Serializes this immutable provider evidence snapshot to a compact binary cache payload.
    /// The serialized form stores only pure metadata facts (no reflection handles or image bytes).</summary>
    public byte[] SerializeCache()
    {
        var stringToId = new Dictionary<string, int>(StringComparer.Ordinal);
        var strings = new List<string>(1024);

        int Intern(string value)
        {
            value ??= string.Empty;
            if (!stringToId.TryGetValue(value, out var id))
            {
                id = strings.Count;
                strings.Add(value);
                stringToId.Add(value, id);
            }
            return id;
        }

        using var bodyStream = new MemoryStream(4096);
        using (var w = new BinaryWriter(bodyStream, Encoding.UTF8, leaveOpen: true))
        {
            void WriteNode(Node node)
            {
                w.Write((byte)node.Kind);
                w.Write7BitEncodedInt(Intern(node.Name));
                w.Write7BitEncodedInt(Intern(node.Assembly));
                w.Write(node.SignatureKind);
                w.Write7BitEncodedInt(node.DefinitionHandle.IsNil ? 0 : MetadataTokens.GetToken(node.DefinitionHandle));
                w.Write7BitEncodedInt(node.Children.Length);
                for (var i = 0; i < node.Children.Length; i++)
                    WriteNode(node.Children[i]);
            }

            void WriteMethodShape(MethodShape shape)
            {
                w.Write(shape.Header);
                w.Write7BitEncodedInt(shape.Arity);
                WriteNode(shape.Return);
                w.Write7BitEncodedInt(shape.Parameters.Length);
                for (var i = 0; i < shape.Parameters.Length; i++)
                    WriteNode(shape.Parameters[i]);
            }

            w.Write7BitEncodedInt(Intern(AssemblyIdentity));
            w.Write7BitEncodedInt(Intern(ImageSha256));

            // Definitions
            w.Write7BitEncodedInt(Definitions.Count);
            foreach (var kv in Definitions)
            {
                w.Write7BitEncodedInt(Intern(kv.Key));
                w.Write7BitEncodedInt(kv.Value.Arity);
                w.Write7BitEncodedInt(kv.Value.Methods.Count);
                foreach (var mkv in kv.Value.Methods)
                {
                    w.Write7BitEncodedInt(Intern(mkv.Key));
                    WriteMethodShape(mkv.Value);
                }
            }

            // ReferenceTypes
            w.Write7BitEncodedInt(ReferenceTypes.Count);
            foreach (var kv in ReferenceTypes)
            {
                w.Write7BitEncodedInt(Intern(kv.Key));
                var rt = kv.Value;
                w.Write7BitEncodedInt(rt.Parameters.Length);
                for (var i = 0; i < rt.Parameters.Length; i++)
                    w.Write7BitEncodedInt((int)rt.Parameters[i]);
                w.Write7BitEncodedInt(rt.Parents.Length);
                for (var i = 0; i < rt.Parents.Length; i++)
                    WriteNode(rt.Parents[i]);
                w.Write(rt.IsInterface);
                w.Write(rt.IsValueType);
            }

            // StackValues
            w.Write7BitEncodedInt(StackValues.Count);
            foreach (var kv in StackValues)
            {
                w.Write7BitEncodedInt(Intern(kv.Key));
                var sv = kv.Value;
                WriteNode(sv.BaseType);
                w.Write7BitEncodedInt(sv.Pack);
                w.Write7BitEncodedInt(sv.Fields.Length);
                for (var i = 0; i < sv.Fields.Length; i++)
                    WriteNode(sv.Fields[i]);
            }

            // ValueGetters
            w.Write7BitEncodedInt(ValueGetters.Count);
            foreach (var kv in ValueGetters)
            {
                w.Write7BitEncodedInt(Intern(kv.Key.Owner));
                w.Write7BitEncodedInt(Intern(kv.Key.Name));
                WriteNode(kv.Value);
            }
        }

        using var full = new MemoryStream(checked((int)bodyStream.Length + strings.Count * 16 + 32));
        using (var hw = new BinaryWriter(full, Encoding.UTF8, leaveOpen: true))
        {
            hw.Write(CacheMagic0);
            hw.Write(CacheMagic1);
            hw.Write7BitEncodedInt(CacheFormatVersion);
            hw.Write7BitEncodedInt(strings.Count);
            for (var i = 0; i < strings.Count; i++)
                hw.Write(strings[i]);
            hw.Write7BitEncodedInt((int)bodyStream.Length);
            bodyStream.Position = 0;
            bodyStream.CopyTo(full);
        }
        return full.ToArray();
    }

    /// <summary>Deserializes a cached provider evidence snapshot and verifies it matches the expected
    /// assembly identity and SHA-256 hash. Fail-closed: returns false on any malformed or mismatched data.</summary>
    public static bool TryDeserializeCache(ReadOnlySpan<byte> data, string expectedIdentity, string expectedSha256,
        out TrustedDelegateProvider? provider)
    {
        provider = null;
        if (data.Length < 16 || data.Length > MaxCacheBytes || string.IsNullOrEmpty(expectedIdentity) || string.IsNullOrEmpty(expectedSha256))
            return false;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);
            if (r.ReadUInt32() != CacheMagic0 || r.ReadUInt32() != CacheMagic1) return false;
            if (r.Read7BitEncodedInt() != CacheFormatVersion) return false;

            var stringCount = r.Read7BitEncodedInt();
            if ((uint)stringCount > MaxCacheStrings) return false;
            var strings = new string[stringCount];
            for (var i = 0; i < stringCount; i++)
                strings[i] = r.ReadString();

            var bodyLen = r.Read7BitEncodedInt();
            if (bodyLen <= 0 || ms.Length - ms.Position != bodyLen) return false;

            string ReadStr()
            {
                var idx = r.Read7BitEncodedInt();
                if ((uint)idx >= (uint)strings.Length) throw new InvalidDataException("String table index out of range.");
                return strings[idx];
            }

            Node ReadNode(int depth)
            {
                if (depth > MaxCacheDepth) throw new InvalidDataException("Node nesting limit exceeded.");
                var kindByte = r.ReadByte();
                if (kindByte > (byte)NodeKind.Modified) throw new InvalidDataException("Invalid NodeKind.");
                var name = ReadStr();
                var asm = ReadStr();
                var sigKind = r.ReadByte();
                var defToken = r.Read7BitEncodedInt();
                var childCount = r.Read7BitEncodedInt();
                if ((uint)childCount > 1024) throw new InvalidDataException("Node child count out of bounds.");
                ImmutableArray<Node> children;
                if (childCount == 0) children = ImmutableArray<Node>.Empty;
                else
                {
                    var cb = ImmutableArray.CreateBuilder<Node>(childCount);
                    for (var i = 0; i < childCount; i++) cb.Add(ReadNode(depth + 1));
                    children = cb.MoveToImmutable();
                }
                TypeDefinitionHandle defHandle = default;
                if (defToken != 0)
                {
                    var eh = MetadataTokens.EntityHandle(defToken);
                    if (eh.Kind != HandleKind.TypeDefinition) throw new InvalidDataException("Invalid TypeDefinition token.");
                    defHandle = (TypeDefinitionHandle)eh;
                }
                return new Node((NodeKind)kindByte, name, asm, children, sigKind) { DefinitionHandle = defHandle };
            }

            MethodShape ReadMethodShape()
            {
                var header = r.ReadByte();
                var arity = r.Read7BitEncodedInt();
                var ret = ReadNode(0);
                var paramCount = r.Read7BitEncodedInt();
                if ((uint)paramCount > 1024) throw new InvalidDataException("Method parameter count out of bounds.");
                ImmutableArray<Node> parameters;
                if (paramCount == 0) parameters = ImmutableArray<Node>.Empty;
                else
                {
                    var pb = ImmutableArray.CreateBuilder<Node>(paramCount);
                    for (var i = 0; i < paramCount; i++) pb.Add(ReadNode(0));
                    parameters = pb.MoveToImmutable();
                }
                return new MethodShape(header, arity, ret, parameters);
            }

            var identity = ReadStr();
            var sha256 = ReadStr();
            if (!string.Equals(sha256, expectedSha256, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(identity, expectedIdentity, StringComparison.OrdinalIgnoreCase))
            {
                var parsedActual = new AssemblyName(identity);
                var parsedExpected = new AssemblyName(expectedIdentity);
                if (!string.Equals(parsedActual.FullName, parsedExpected.FullName, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            var defCount = r.Read7BitEncodedInt();
            if ((uint)defCount > 1024) return false;
            var definitions = ImmutableDictionary.CreateBuilder<string, Definition>(StringComparer.Ordinal);
            for (var i = 0; i < defCount; i++)
            {
                var key = ReadStr();
                var arity = r.Read7BitEncodedInt();
                var mCount = r.Read7BitEncodedInt();
                if ((uint)mCount > 256) return false;
                var methods = ImmutableDictionary.CreateBuilder<string, MethodShape>(StringComparer.Ordinal);
                for (var j = 0; j < mCount; j++)
                    methods.Add(ReadStr(), ReadMethodShape());
                definitions.Add(key, new Definition(arity, methods.ToImmutable()));
            }

            var rtCount = r.Read7BitEncodedInt();
            if ((uint)rtCount > MaxCacheCollection) return false;
            var referenceTypes = ImmutableDictionary.CreateBuilder<string, ReferenceType>(StringComparer.Ordinal);
            for (var i = 0; i < rtCount; i++)
            {
                var key = ReadStr();
                var pCount = r.Read7BitEncodedInt();
                if ((uint)pCount > 256) return false;
                var gp = pCount == 0 ? ImmutableArray<GenericParameterAttributes>.Empty : ReadGenericParams(r, pCount);
                var parentCount = r.Read7BitEncodedInt();
                if ((uint)parentCount > 1024) return false;
                ImmutableArray<Node> parents;
                if (parentCount == 0) parents = ImmutableArray<Node>.Empty;
                else
                {
                    var pb = ImmutableArray.CreateBuilder<Node>(parentCount);
                    for (var j = 0; j < parentCount; j++) pb.Add(ReadNode(0));
                    parents = pb.MoveToImmutable();
                }
                var isInterface = r.ReadBoolean();
                var isValueType = r.ReadBoolean();
                referenceTypes.Add(key, new ReferenceType(gp, parents, isInterface, isValueType));
            }

            var svCount = r.Read7BitEncodedInt();
            if ((uint)svCount > MaxCacheCollection) return false;
            var stackValues = ImmutableDictionary.CreateBuilder<string, StackValueDefinition>(StringComparer.Ordinal);
            for (var i = 0; i < svCount; i++)
            {
                var key = ReadStr();
                var baseType = ReadNode(0);
                var pack = r.Read7BitEncodedInt();
                var fCount = r.Read7BitEncodedInt();
                if ((uint)fCount > 4096) return false;
                ImmutableArray<Node> fields;
                if (fCount == 0) fields = ImmutableArray<Node>.Empty;
                else
                {
                    var fb = ImmutableArray.CreateBuilder<Node>(fCount);
                    for (var j = 0; j < fCount; j++) fb.Add(ReadNode(0));
                    fields = fb.MoveToImmutable();
                }
                stackValues.Add(key, new StackValueDefinition(baseType, pack, fields));
            }

            var vgCount = r.Read7BitEncodedInt();
            if ((uint)vgCount > MaxCacheCollection) return false;
            var valueGetters = ImmutableDictionary.CreateBuilder<(string, string), Node>();
            for (var i = 0; i < vgCount; i++)
            {
                var owner = ReadStr();
                var name = ReadStr();
                valueGetters.Add((owner, name), ReadNode(0));
            }

            if (ms.Position != ms.Length) return false;
            provider = new TrustedDelegateProvider(identity, sha256, definitions.ToImmutable(),
                referenceTypes.ToImmutable(), stackValues.ToImmutable(), valueGetters.ToImmutable());
            return true;
        }
        catch
        {
            provider = null;
            return false;
        }

        static ImmutableArray<GenericParameterAttributes> ReadGenericParams(BinaryReader reader, int count)
        {
            var builder = ImmutableArray.CreateBuilder<GenericParameterAttributes>(count);
            for (var i = 0; i < count; i++)
                builder.Add((GenericParameterAttributes)reader.Read7BitEncodedInt());
            return builder.MoveToImmutable();
        }
    }
}
