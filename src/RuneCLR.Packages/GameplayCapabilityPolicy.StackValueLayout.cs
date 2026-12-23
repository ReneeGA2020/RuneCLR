using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static RuneCLR.Packages.TrustedDelegateProvider;

namespace RuneCLR.Packages;

public static partial class GameplayCapabilityPolicy
{
    private sealed partial class Inspection
    {
        private readonly record struct ValueLayout(int Size, int Alignment);
        private sealed record StackValue(Node Type, ValueLayout Layout);
        private const int StackAllocationAlignment = 16;
        private const int MaxLayoutSize = 4096;
        private ImmutableDictionary<string, StackValueDefinition>? ownedStackValues;
        private readonly Dictionary<(string Assembly, string Name), ValueLayout?> privateValueLayouts = [];
        private readonly Dictionary<Type, ValueLayout?> runtimeValueLayouts = [];

        private static int AlignValue(int value, int alignment) =>
            (value + alignment - 1) & -alignment;

        private static ValueLayout? ScalarLayout(string name) => name switch
        {
            "System.Boolean" or "System.Byte" or "System.SByte" => new(1, 1),
            "System.Char" or "System.Int16" or "System.UInt16" => new(2, 2),
            "System.Int32" or "System.UInt32" or "System.Single" => new(4, 4),
            "System.Int64" or "System.UInt64" or "System.Double" => new(8, 8),
            _ => null
        };

        private static ValueLayout? SequentialLayout(IEnumerable<ValueLayout?> fields, int pack, int size)
        {
            if (pack == 0) pack = 8;
            if (pack is < 1 or > 128 || (pack & (pack - 1)) != 0 || size is < 0 or > MaxLayoutSize)
                return null;
            int offset = 0, alignment = 1;
            foreach (var element in fields)
            {
                if (element is not { } field) return null;
                int fieldAlign = Math.Min(pack, field.Alignment);
                alignment = Math.Max(alignment, fieldAlign);
                offset = AlignValue(offset, fieldAlign) + field.Size;
                if (offset > MaxLayoutSize) return null;
            }
            if (offset == 0 || size != 0 && size < offset) return null;
            int width = AlignValue(Math.Max(offset, size), alignment);
            return width <= MaxLayoutSize ? new(width, alignment) : null;
        }

        private ValueLayout? ResolveValueLayout(Node type, int depth = 0)
        {
            if (depth >= 32) return null;
            if (type.Kind == NodeKind.Primitive) return ScalarLayout(type.Name);
            if (type.Kind != NodeKind.Named ||
                type.SignatureKind != (byte)SignatureTypeKind.ValueType && type.SignatureKind != 0) return null;
            if (type.Assembly == ownIdentity || privateDelegateDefinitions?.ContainsKey(type.Assembly) == true)
            {
                if (type.Assembly == ownIdentity && !type.DefinitionHandle.IsNil &&
                    EnumStorage(type.DefinitionHandle) is var storage && ElementWidth(storage) is > 0 and var enumWidth)
                    return new(enumWidth, enumWidth);
                var key = (type.Assembly, type.Name);
                if (privateValueLayouts.TryGetValue(key, out var prior)) return prior;
                privateValueLayouts[key] = null;
                var definitions = type.Assembly == ownIdentity
                    ? ownedStackValues ??= ReadStackValues(metadata, EvidenceDecoder)
                    : privateDelegateDefinitions![type.Assembly].StackValues;
                return privateValueLayouts[key] = definitions.TryGetValue(type.Name, out var layout) &&
                    VerifiedRuntimeType(layout.BaseType) == typeof(ValueType)
                    ? SequentialLayout(layout.Fields.Select(field => ResolveValueLayout(field, depth + 1)), layout.Pack, 0)
                    : null;
            }
            return VerifiedRuntimeType(type) is { } verified ? ResolveRuntimeValueLayout(verified, depth + 1) : null;
        }

        private ValueLayout? ResolveRuntimeValueLayout(Type type, int depth)
        {
            if (depth >= 32 || !type.IsValueType || type.IsByRefLike || type.IsGenericType ||
                type.IsPointer || type.IsFunctionPointer || type.IsEnum) return null;
            if (type.IsPrimitive) return ScalarLayout(type.FullName!);
            if (runtimeValueLayouts.TryGetValue(type, out var prior)) return prior;
            runtimeValueLayouts[type] = null;
            if (!type.IsLayoutSequential || resolveVerifiedRuntime is null ||
                !ReferenceEquals(resolveVerifiedRuntime(type.Assembly.GetName()), type.Assembly) ||
                type.StructLayoutAttribute is not { } attr) return null;
            var calculated = SequentialLayout(type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .OrderBy(field => field.MetadataToken)
                .Select(field => ResolveRuntimeValueLayout(field.FieldType, depth + 1)), attr.Pack, attr.Size);
            // Check the managed size on the running target. Marshal.SizeOf describes
            // marshalled storage and cannot establish the managed stack layout.
            if (calculated is not { } proven ||
                (bool)typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences))!
                    .MakeGenericMethod(type).Invoke(null, null)! ||
                (int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!.MakeGenericMethod(type).Invoke(null, null)! != proven.Size ||
                (int)typeof(Inspection).GetMethod(nameof(ManagedValueAlignment), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(type).Invoke(null, null)! != proven.Alignment)
                return null;
            return runtimeValueLayouts[type] = proven;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AlignmentProbe<T> where T : struct
        {
            public byte Prefix;
            public T Value;
        }

        private static int ManagedValueAlignment<T>() where T : struct
        {
            AlignmentProbe<T> probe = default;
            return checked((int)Unsafe.ByteOffset(ref probe.Prefix, ref Unsafe.As<T, byte>(ref probe.Value)));
        }

        private StackValue? DescribeStackValue(int token)
        {
            var handle = MetadataTokens.EntityHandle(token);
            if (handle.Kind is not (HandleKind.TypeReference or HandleKind.TypeDefinition)) return null;
            var type = EvidenceDecoder.Type(handle);
            return ResolveValueLayout(type) is { } layout ? new(type, layout) : null;
        }

        private bool SameStackValue(Node actual, Node expected) =>
            (actual.Kind == NodeKind.Named && expected.Kind == NodeKind.Named &&
             actual.Name == expected.Name && actual.Assembly == expected.Assembly) ||
            actual.Same(expected, SameRuntimeType);

        private bool MatchesStackValue(int token, Node expected) =>
            DescribeStackValue(token) is { } actual && SameStackValue(actual.Type, expected);
    }
}
