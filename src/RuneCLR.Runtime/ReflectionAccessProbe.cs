using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using RuneCLR.Packages;

#if RUNECLR_PACKAGES_REFLECTION
namespace RuneCLR.Packages;
#else
namespace RuneCLR.Runtime;
#endif

/// <summary>A trusted-boundary experiment, not automatic interception of author reflection.
/// The shipped gameplay profile still denies general reflection; runtime entry coverage is separate.</summary>
#if RUNECLR_PACKAGES_REFLECTION
internal
#else
public
#endif
sealed class ReflectionAccessProbe(IApiAccessPolicy policy)
{
    private const int InvokeBit = 1 << (int)ApiOperation.Invoke;
    private const int DeclarationInvokeBit = 1 << 16;
    private const int ConstructBit = 1 << (int)ApiOperation.Construct;
    private const int ReadFieldBit = 1 << (int)ApiOperation.ReadField;
    private const int WriteFieldBit = 1 << (int)ApiOperation.WriteField;
    private const int ReferenceBit = 1 << (int)ApiOperation.Reference;

    private const int PrimString = 1 << 0;
    private const int PrimInt32 = 1 << 1;
    private const int PrimBoolean = 1 << 2;
    private const int PrimDouble = 1 << 3;
    private const int PrimSingle = 1 << 4;
    private const int PrimInt64 = 1 << 5;
    private const int PrimUInt32 = 1 << 6;
    private const int PrimByte = 1 << 7;
    private const int PrimInt16 = 1 << 8;
    private const int PrimUInt16 = 1 << 9;
    private const int PrimUInt64 = 1 << 10;
    private const int PrimSByte = 1 << 11;
    private const int PrimChar = 1 << 12;
    private const int PrimDecimal = 1 << 13;

    private static readonly Type TypeVoid = typeof(void);
    private static readonly Type TypeString = typeof(string);
    private static readonly Type TypeInt32 = typeof(int);
    private static readonly Type TypeBoolean = typeof(bool);
    private static readonly Type TypeDouble = typeof(double);
    private static readonly Type TypeSingle = typeof(float);
    private static readonly Type TypeInt64 = typeof(long);
    private static readonly Type TypeUInt32 = typeof(uint);
    private static readonly Type TypeByte = typeof(byte);
    private static readonly Type TypeInt16 = typeof(short);
    private static readonly Type TypeUInt16 = typeof(ushort);
    private static readonly Type TypeUInt64 = typeof(ulong);
    private static readonly Type TypeSByte = typeof(sbyte);
    private static readonly Type TypeChar = typeof(char);
    private static readonly Type TypeDecimal = typeof(decimal);
    private static readonly Type TypeIntPtr = typeof(IntPtr);
    private static readonly Type TypeUIntPtr = typeof(UIntPtr);
    private static readonly Type TypeTypedReference = typeof(TypedReference);

    private readonly IApiAccessPolicy policy = policy ?? throw new ArgumentNullException(nameof(policy));
    private readonly Func<Assembly, bool>? sessionOwns;
    private readonly IStableAuthorReflectionPolicy? stablePolicy;
    private int approvedPrimitives;

    internal ReflectionAccessProbe(IApiAccessPolicy policy, Func<Assembly, bool> sessionOwns) : this(policy)
    {
        this.sessionOwns = sessionOwns;
        stablePolicy = policy as IStableAuthorReflectionPolicy;
    }

    public object? Invoke(MethodInfo method, object? instance, params object?[]? arguments)
    {
        DemandInvocation(method, instance, arguments);
        return method.Invoke(instance, arguments);
    }

    internal void DemandInvocation(MethodInfo method, object? instance, object?[]? arguments,
        bool runtimeDispatch = false, bool declaration = false)
    {
        ArgumentNullException.ThrowIfNull(method);
        var reuse = CanReuse;
        if (reuse && approvals.TryGetValue(method, out var entry))
        {
            var bit = declaration ? DeclarationInvokeBit : InvokeBit;
            if ((Volatile.Read(ref entry.Mask) & bit) != 0)
            {
                if (entry.IsStatic)
                {
                    if (arguments is { Length: > 0 }) DemandArguments(arguments, reuse: true);
                    return;
                }
                if (instance is null)
                    throw Refuse("The invocation requires a compatible receiver.");
                if (ReferenceEquals(instance.GetType(), entry.DeclaringType))
                {
                    if (arguments is { Length: > 0 }) DemandArguments(arguments, reuse: true);
                    return;
                }
            }
        }
        DemandMethod(method, ApiOperation.Invoke, instance, runtimeDispatch, declaration);
        if (arguments is { Length: > 0 }) DemandArguments(arguments, reuse);
    }

    internal void DemandInvocationFixed(MethodInfo method, object? instance, int argCount,
        object? arg1, object? arg2, object? arg3, object? arg4,
        bool runtimeDispatch = false, bool declaration = false)
    {
        ArgumentNullException.ThrowIfNull(method);
        var reuse = stablePolicy is { EnableAuthorReflectionCache: true };
        if (reuse && approvals.TryGetValue(method, out var entry))
        {
            var bit = declaration ? DeclarationInvokeBit : InvokeBit;
            if ((Volatile.Read(ref entry.Mask) & bit) != 0)
            {
                bool receiverOk;
                if (entry.IsStatic)
                {
                    receiverOk = true;
                }
                else
                {
                    if (instance is null)
                        throw Refuse("The invocation requires a compatible receiver.");
                    receiverOk = ReferenceEquals(instance.GetType(), entry.DeclaringType);
                }
                if (receiverOk)
                {
                    if (argCount == 0) return;
                    if (argCount == 1)
                    {
                        if (arg1 is null) return;
                        var t = arg1.GetType();
                        var mask = Volatile.Read(ref approvedPrimitives);
                        if (ReferenceEquals(t, TypeInt32)) { if ((mask & PrimInt32) != 0) return; }
                        else if (ReferenceEquals(t, TypeString)) { if ((mask & PrimString) != 0) return; }
                        else if (ReferenceEquals(t, TypeBoolean)) { if ((mask & PrimBoolean) != 0) return; }
                        else if (ReferenceEquals(t, TypeSingle)) { if ((mask & PrimSingle) != 0) return; }
                        else if (ReferenceEquals(t, TypeDouble)) { if ((mask & PrimDouble) != 0) return; }
                        else if (ReferenceEquals(t, TypeInt64)) { if ((mask & PrimInt64) != 0) return; }
                        else if (approvals.TryGetValue(t, out var te) && (Volatile.Read(ref te.Mask) & ReferenceBit) != 0) return;
                        DemandType(t);
                        return;
                    }
                    DemandFixedArguments(argCount, arg1, arg2, arg3, arg4, reuse: true);
                    return;
                }
            }
        }
        DemandMethod(method, ApiOperation.Invoke, instance, runtimeDispatch, declaration);
        if (argCount > 0) DemandFixedArguments(argCount, arg1, arg2, arg3, arg4, reuse);
    }

    public object Construct(ConstructorInfo constructor, params object?[]? arguments)
    {
        DemandConstruction(constructor, null, arguments);
        return constructor.Invoke(arguments);
    }

    internal void DemandConstruction(ConstructorInfo constructor, object? instance, object?[]? arguments)
    {
        ArgumentNullException.ThrowIfNull(constructor);
        var reuse = CanReuse;
        if (reuse && instance is null && approvals.TryGetValue(constructor, out var entry)
            && (Volatile.Read(ref entry.Mask) & ConstructBit) != 0)
        {
            if (arguments is { Length: > 0 }) DemandArguments(arguments, reuse: true);
            return;
        }
        DemandMethod(constructor, ApiOperation.Construct, instance);
        if (instance is not null)
        {
            if (!constructor.DeclaringType!.IsInstanceOfType(instance))
                throw Refuse("The constructor requires a compatible existing receiver.");
            DemandType(instance.GetType());
        }
        if (arguments is { Length: > 0 }) DemandArguments(arguments, reuse);
    }

    internal void DemandConstructionFixed(ConstructorInfo constructor, object? instance, int argCount,
        object? arg1, object? arg2, object? arg3, object? arg4)
    {
        ArgumentNullException.ThrowIfNull(constructor);
        var reuse = stablePolicy is { EnableAuthorReflectionCache: true };
        if (reuse && instance is null && approvals.TryGetValue(constructor, out var entry)
            && (Volatile.Read(ref entry.Mask) & ConstructBit) != 0)
        {
            if (argCount == 0) return;
            DemandFixedArguments(argCount, arg1, arg2, arg3, arg4, reuse: true);
            return;
        }
        DemandMethod(constructor, ApiOperation.Construct, instance);
        if (instance is not null)
        {
            if (!constructor.DeclaringType!.IsInstanceOfType(instance))
                throw Refuse("The constructor requires a compatible existing receiver.");
            DemandType(instance.GetType());
        }
        if (argCount > 0) DemandFixedArguments(argCount, arg1, arg2, arg3, arg4, reuse);
    }

    internal void DemandDefaultConstruction(Type type)
    {
        if (!type.IsValueType || type.ContainsGenericParameters)
            throw Refuse("An implicit default construction requires a closed value type.");
        DemandType(type);
        Demand(Describe(type), ApiOperation.Construct);
    }

    public object? Read(FieldInfo field, object? instance)
    {
        DemandField(field, ApiOperation.ReadField, instance);
        return field.GetValue(instance);
    }

    public void Write(FieldInfo field, object? instance, object? value)
    {
        DemandFieldWrite(field, instance, value);
        field.SetValue(instance, value);
    }

    internal void DemandFieldRead(FieldInfo field, object? instance)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (CanReuse && approvals.TryGetValue(field, out var entry)
            && (Volatile.Read(ref entry.Mask) & ReadFieldBit) != 0)
        {
            if (entry.IsStatic) return;
            if (instance is null) throw Refuse("The field requires a compatible receiver.");
            if (ReferenceEquals(instance.GetType(), entry.DeclaringType)) return;
        }
        DemandField(field, ApiOperation.ReadField, instance);
    }

    internal void DemandFieldWrite(FieldInfo field, object? instance, object? value)
    {
        ArgumentNullException.ThrowIfNull(field);
        var reuse = CanReuse;
        if (reuse && approvals.TryGetValue(field, out var entry)
            && (Volatile.Read(ref entry.Mask) & WriteFieldBit) != 0)
        {
            if (entry.IsStatic)
            {
                if (value is not null) DemandArgType(value.GetType(), reuse: true);
                return;
            }
            if (instance is null) throw Refuse("The field requires a compatible receiver.");
            if (ReferenceEquals(instance.GetType(), entry.DeclaringType))
            {
                if (value is not null) DemandArgType(value.GetType(), reuse: true);
                return;
            }
        }
        DemandField(field, ApiOperation.WriteField, instance);
        if (field.IsInitOnly || field.IsLiteral) throw Refuse("Writing readonly or literal fields is unsupported by this probe.");
        if (value is not null) DemandArgType(value.GetType(), reuse);
    }

    public object? Read(PropertyInfo property, object? instance)
    {
        ArgumentNullException.ThrowIfNull(property);
        return Invoke(property.GetGetMethod(true) ?? throw Refuse("The property has no getter."), instance);
    }

    public void Write(PropertyInfo property, object? instance, object? value)
    {
        ArgumentNullException.ThrowIfNull(property);
        _ = Invoke(property.GetSetMethod(true) ?? throw Refuse("The property has no setter."), instance, value);
    }

    public ApiTarget Inspect(MemberInfo member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var target = Describe(member);
        Demand(target, ApiOperation.ReadMetadata);
        switch (member)
        {
            case Type type: DemandType(type); break;
            case MethodBase method: DemandSignature(method); break;
            case FieldInfo field: DemandType(field.DeclaringType!); DemandType(field.FieldType); break;
        }
        return target;
    }

    public Delegate CreateDelegate(MethodInfo method, Type delegateType, object? instance = null)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(delegateType);
        Demand(Describe(method), ApiOperation.CreateDelegate);
        // Delegate lifetime/dispatch enforcement is not established by the initial probe.
        throw Refuse("Delegate creation is unsupported by this probe.");
    }

    private void DemandMethod(MethodBase method, ApiOperation operation, object? instance,
        bool runtimeDispatch = false, bool declaration = false)
    {
        RequireRuntimeMetadata(method);
        if (method.ContainsGenericParameters || method.IsAbstract && !declaration || method.IsStatic && method is ConstructorInfo)
            throw Refuse("Open, abstract or static-constructor invocation is unsupported by this probe.");
        var isStatic = method.IsStatic;
        var owned = IsOwnedAccess(method, isStatic, instance);
        var approvalBit = declaration && operation == ApiOperation.Invoke ? DeclarationInvokeBit : 1 << (int)operation;
        if (!owned || !IsApprovedBit(method, approvalBit))
        {
            var target = Describe(method);
            if (operation == ApiOperation.Construct && method is ConstructorInfo constructor && instance is null
                && IsAuthorDataCollectionConstructor(constructor))
                target = target with { IsAuthorDataCollectionConstruction = true };
            if (sessionOwns is not null && operation == ApiOperation.Invoke)
                Demand(target, ApiOperation.Reference);
            if (owned && target.RuntimeMember is { DeclaringTypeIsVisible: false, MemberIsPublic: true }
                && method is MethodInfo { IsStatic: false } accessor && IsDeclaredPropertyAccessor(accessor))
                target = target with { IsSessionOwnedPropertyAccess = true };
            Demand(owned ? target with { IsAuthorOwnedAccess = true } : target, operation);
            DemandSignature(method);
            if (owned && CanReuseSignature(method))
                RememberMember(method, method.DeclaringType, isStatic, approvalBit);
        }
        if (!isStatic && method is not ConstructorInfo)
        {
            if (instance is null || !method.DeclaringType!.IsInstanceOfType(instance))
                throw Refuse("The invocation requires a compatible receiver.");
            var receiverType = instance.GetType();
            if (!owned || !CanReuse || !ReferenceEquals(receiverType, method.DeclaringType)) DemandType(receiverType);
            // A runtime bridge must resolve actual dispatch. Do not check a base method then execute an unchecked override.
            if (!runtimeDispatch && method.IsVirtual && !method.IsFinal && !ReferenceEquals(receiverType, method.DeclaringType))
                throw Refuse("Polymorphic reflection dispatch is unsupported by this probe.");
        }
    }

    private static bool IsDeclaredPropertyAccessor(MethodInfo accessor)
    {
        const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Instance
            | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var property in accessor.DeclaringType!.GetProperties(flags))
        {
            if (property.GetMethod == accessor || property.SetMethod == accessor)
                return true;
        }
        return false;
    }

    private void DemandSignature(MethodBase method)
    {
        DemandType(method.DeclaringType!);
        if (method.CallingConvention.HasFlag(CallingConventions.VarArgs))
            throw Refuse("Vararg invocation is unsupported by this probe.");
        if (method is MethodInfo info)
        {
            DemandType(info.ReturnType);
            if (info.IsGenericMethod)
                foreach (var type in info.GetGenericArguments()) DemandType(type);
        }
        foreach (var parameter in method.GetParameters()) DemandType(parameter.ParameterType);
    }

    private void DemandField(FieldInfo field, ApiOperation operation, object? instance)
    {
        ArgumentNullException.ThrowIfNull(field);
        RequireRuntimeMetadata(field);
        var isStatic = field.IsStatic;
        var owned = IsOwnedAccess(field, isStatic, instance);
        var approvalBit = 1 << (int)operation;
        if (!owned || !IsApprovedBit(field, approvalBit))
        {
            var target = Describe(field);
            Demand(owned ? target with { IsAuthorOwnedAccess = true } : target, operation);
            DemandType(field.DeclaringType!);
            DemandType(field.FieldType);
            if (owned && CanReuse
                && (operation != ApiOperation.WriteField || (!field.IsInitOnly && !field.IsLiteral))
                && IsDataType(field.DeclaringType!) && IsDataType(field.FieldType))
                RememberMember(field, field.DeclaringType, isStatic, approvalBit);
        }
        if (!isStatic)
        {
            if (instance is null || !field.DeclaringType!.IsInstanceOfType(instance))
                throw Refuse("The field requires a compatible receiver.");
            var receiverType = instance.GetType();
            if (!owned || !CanReuse || !ReferenceEquals(receiverType, field.DeclaringType)) DemandType(receiverType);
        }
    }

    private void DemandArguments(object?[] arguments, bool reuse)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            if (arguments[i] is { } value)
                DemandArgType(value.GetType(), reuse);
        }
    }

    private void DemandFixedArguments(int count, object? arg1, object? arg2, object? arg3, object? arg4, bool reuse)
    {
        if (arg1 is not null) DemandArgType(arg1.GetType(), reuse);
        if (count > 1)
        {
            if (arg2 is not null) DemandArgType(arg2.GetType(), reuse);
            if (count > 2)
            {
                if (arg3 is not null) DemandArgType(arg3.GetType(), reuse);
                if (count > 3 && arg4 is not null) DemandArgType(arg4.GetType(), reuse);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void DemandArgType(Type type, bool reuse)
    {
        if (reuse)
        {
            var mask = Volatile.Read(ref approvedPrimitives);
            if (mask != 0)
            {
                if (ReferenceEquals(type, TypeInt32)) { if ((mask & PrimInt32) != 0) return; }
                else if (ReferenceEquals(type, TypeString)) { if ((mask & PrimString) != 0) return; }
                else if (ReferenceEquals(type, TypeBoolean)) { if ((mask & PrimBoolean) != 0) return; }
                else if (ReferenceEquals(type, TypeSingle)) { if ((mask & PrimSingle) != 0) return; }
                else if (ReferenceEquals(type, TypeDouble)) { if ((mask & PrimDouble) != 0) return; }
                else if (ReferenceEquals(type, TypeInt64)) { if ((mask & PrimInt64) != 0) return; }
                else
                {
                    var primBit = PrimitiveBitRest(type);
                    if (primBit != 0 && (mask & primBit) != 0) return;
                }
            }
            if (approvals.TryGetValue(type, out var entry)
                && (Volatile.Read(ref entry.Mask) & ReferenceBit) != 0)
                return;
        }
        DemandType(type);
    }

    private static int PrimitiveBit(Type type)
    {
        if (ReferenceEquals(type, TypeInt32)) return PrimInt32;
        if (ReferenceEquals(type, TypeString)) return PrimString;
        if (ReferenceEquals(type, TypeBoolean)) return PrimBoolean;
        if (ReferenceEquals(type, TypeSingle)) return PrimSingle;
        if (ReferenceEquals(type, TypeDouble)) return PrimDouble;
        if (ReferenceEquals(type, TypeInt64)) return PrimInt64;
        return PrimitiveBitRest(type);
    }

    private static int PrimitiveBitRest(Type type)
    {
        if (ReferenceEquals(type, TypeUInt32)) return PrimUInt32;
        if (ReferenceEquals(type, TypeByte)) return PrimByte;
        if (ReferenceEquals(type, TypeInt16)) return PrimInt16;
        if (ReferenceEquals(type, TypeUInt16)) return PrimUInt16;
        if (ReferenceEquals(type, TypeUInt64)) return PrimUInt64;
        if (ReferenceEquals(type, TypeSByte)) return PrimSByte;
        if (ReferenceEquals(type, TypeChar)) return PrimChar;
        if (ReferenceEquals(type, TypeDecimal)) return PrimDecimal;
        return 0;
    }

    private void DemandType(Type type)
    {
        if (ReferenceEquals(type, TypeVoid)) return;
        var reuse = CanReuse;
        if (reuse)
        {
            var primBit = PrimitiveBit(type);
            if (primBit != 0 && (Volatile.Read(ref approvedPrimitives) & primBit) != 0) return;
            if (approvals.TryGetValue(type, out var entry)
                && (Volatile.Read(ref entry.Mask) & ReferenceBit) != 0)
                return;
        }
        if (type.IsGenericParameter) return;
        if (type.IsByRef || type.IsPointer || type.IsFunctionPointer || type.IsByRefLike ||
            ReferenceEquals(type, TypeIntPtr) || ReferenceEquals(type, TypeUIntPtr) || ReferenceEquals(type, TypeTypedReference))
            throw Refuse("Byref, native and byref-like types are unsupported by this probe.");
        if (type.IsArray)
        {
            DemandType(type.GetElementType()!);
            if (reuse && IsDataType(type))
                RememberMember(type, declaringType: null, isStatic: false, ReferenceBit);
            return;
        }
        Demand(Describe(type), ApiOperation.Reference);
        if (type.IsGenericType)
            foreach (var argument in type.GetGenericArguments()) DemandType(argument);
        if (reuse && IsDataType(type))
        {
            var primBit = PrimitiveBit(type);
            if (primBit != 0) Interlocked.Or(ref approvedPrimitives, primBit);
            RememberMember(type, declaringType: null, isStatic: false, ReferenceBit);
        }
    }

    // Weak keys are the exact closed runtime members, never names or tokens. The table
    // lives only in this attachment. The bridge still checks origin and dispatch on every call.
    private sealed class Approvals(Type? declaringType, bool isStatic)
    {
        internal readonly Type? DeclaringType = declaringType;
        internal readonly bool IsStatic = isStatic;
        internal int Mask;
    }
    private readonly ConditionalWeakTable<MemberInfo, Approvals> approvals = new();
    private bool CanReuse => stablePolicy is { EnableAuthorReflectionCache: true };

    private bool IsApprovedBit(MemberInfo member, int bit) =>
        CanReuse && approvals.TryGetValue(member, out var entry)
        && (Volatile.Read(ref entry.Mask) & bit) != 0;

    private void RememberMember(MemberInfo member, Type? declaringType, bool isStatic, int bit)
    {
        if (!CanReuse) return;
        if (!approvals.TryGetValue(member, out var entry))
            entry = approvals.GetValue(member, _ => new Approvals(declaringType, isStatic));
        Interlocked.Or(ref entry.Mask, bit);
    }

    private bool IsAuthorDataCollectionConstructor(ConstructorInfo constructor)
    {
        var type = constructor.DeclaringType!;
        if (sessionOwns is null || !constructor.IsPublic || constructor.IsStatic ||
            constructor.GetParameters().Length != 0 || !type.IsConstructedGenericType ||
            (type.GetGenericTypeDefinition() != typeof(List<>) &&
                type.GetGenericTypeDefinition() != typeof(Dictionary<,>))) return false;
        bool authorType = false;
        return type.GetGenericArguments().All(argument => Check(argument, 0)) && authorType;

        bool Check(Type value, int depth)
        {
            if (depth > 32 || value.IsByRefLike || value.IsPointer || value.IsByRef ||
                value.IsFunctionPointer || value.ContainsGenericParameters || value.Assembly.IsDynamic ||
                typeof(Delegate).IsAssignableFrom(value)) return false;
            if (value == typeof(string) || value.IsPrimitive && value != typeof(IntPtr) && value != typeof(UIntPtr))
                return true;
            if (value.IsArray) return Check(value.GetElementType()!, depth + 1);
            if (sessionOwns(value.Assembly)) authorType = true;
            else if (!value.IsConstructedGenericType ||
                value.GetGenericTypeDefinition() != typeof(List<>) &&
                value.GetGenericTypeDefinition() != typeof(Dictionary<,>) &&
                value.GetGenericTypeDefinition() != typeof(Nullable<>)) return false;
            return !value.IsGenericType || value.GetGenericArguments().All(argument => Check(argument, depth + 1));
        }
    }

    private bool IsOwnedAccess(MemberInfo member, bool isStatic, object? receiver)
    {
        if (sessionOwns is null || member.DeclaringType is not { } type ||
            type.Assembly.IsDynamic || !sessionOwns(type.Assembly))
            return false;
        if (isStatic || member is ConstructorInfo && receiver is null) return true;
        if (receiver is null) return false;
        var receiverType = receiver.GetType();
        if (ReferenceEquals(receiverType, type)) return true;
        return type.IsInstanceOfType(receiver) && sessionOwns(receiverType.Assembly);
    }

    private bool IsDataType(Type type)
    {
        if (ReferenceEquals(type, typeof(void)) || ReferenceEquals(type, typeof(string)) ||
            (type.IsPrimitive && !ReferenceEquals(type, typeof(IntPtr)) && !ReferenceEquals(type, typeof(UIntPtr))) ||
            ReferenceEquals(type, typeof(decimal)))
            return true;
        if (type.IsArray) return IsDataType(type.GetElementType()!);
        if (type.Assembly.IsDynamic || typeof(Delegate).IsAssignableFrom(type)) return false;
        if (sessionOwns?.Invoke(type.Assembly) != true)
        {
            if (!type.IsConstructedGenericType) return false;
            var definition = type.GetGenericTypeDefinition();
            if (definition != typeof(List<>) && definition != typeof(Dictionary<,>) &&
                definition != typeof(Nullable<>)) return false;
        }
        return !type.IsGenericType || type.GetGenericArguments().All(IsDataType);
    }

    private bool CanReuseSignature(MethodBase method) =>
        CanReuse && IsDataType(method.DeclaringType!)
        && (method is not MethodInfo info || IsDataType(info.ReturnType))
        && (!method.IsGenericMethod || method.GetGenericArguments().All(IsDataType))
        && method.GetParameters().All(parameter => IsDataType(parameter.ParameterType));

    // The description table contains only immutable facts. Ownership is resolved on each use.
    private readonly ConditionalWeakTable<MemberInfo, ApiTarget> descriptions = new();

    private ApiTarget Describe(MemberInfo member)
    {
        // Cache only immutable, non-dynamic runtime metadata used by the session bridge.
        if (sessionOwns is not null && member.GetType().Assembly == typeof(object).Assembly &&
            member is not TypeDelegator && member is Type or MethodBase && !member.Module.Assembly.IsDynamic)
        {
            var description = descriptions.GetValue(member, static key => DescribeMetadata(key));
            return description with { IsSessionCode = sessionOwns((member as Type ?? member.DeclaringType!).Assembly) };
        }
        var result = DescribeMetadata(member);
        return sessionOwns is null ? result :
            result with { IsSessionCode = sessionOwns((member as Type ?? member.DeclaringType!).Assembly) };
    }

    private static void RequireRuntimeMetadata(MemberInfo member)
    {
        if (member.GetType().Assembly != typeof(object).Assembly || member is TypeDelegator)
            throw Refuse("Only runtime reflection metadata is supported by this probe.");
    }

    private static ApiTarget DescribeMetadata(MemberInfo member)
    {
        RequireRuntimeMetadata(member);
        var type = member as Type ?? member.DeclaringType ?? throw Refuse("Global members are unsupported by this probe.");
        if (type.IsConstructedGenericType) type = type.GetGenericTypeDefinition();
        var identity = type.Assembly.GetName().FullName!;
        var name = type.FullName ?? throw Refuse("A concrete declaring type name is required.");
        ApiTarget target = member switch
        {
            Type => new(identity, ApiTargetKind.Type, name),
            MethodBase method => new(identity, ApiTargetKind.Method, name, member.Name, Signature(method)),
            FieldInfo => new(identity, ApiTargetKind.Field, name, member.Name),
            _ => throw Refuse("This metadata target is unsupported by the initial probe.")
        };
        var memberIsPublic = member switch
        {
            MethodBase method => method.IsPublic,
            FieldInfo field => field.IsPublic,
            Type runtimeType => runtimeType.IsVisible,
            _ => false
        };
        return target with
        {
            RuntimeMember = new(member.Module.ModuleVersionId, member.MetadataToken,
                (member as Type ?? member.DeclaringType!).IsVisible, memberIsPublic)
        };
    }

    private static ApiMethodSignature Signature(MethodBase method)
    {
        if (method.DeclaringType!.IsConstructedGenericType)
        {
            var definition = method.DeclaringType.GetGenericTypeDefinition();
            const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            method = definition.GetMembers(flags).OfType<MethodBase>()
                .Single(candidate => candidate.Module == method.Module && candidate.MetadataToken == method.MetadataToken);
        }
        if (method is MethodInfo generic && generic.IsGenericMethod) method = generic.GetGenericMethodDefinition();
        return new(method is MethodInfo info ? TypeSignature(info.ReturnType) : "System.Void",
            method.GetParameters().Select(parameter => TypeSignature(parameter.ParameterType)).ToImmutableArray(),
            method.IsGenericMethod ? method.GetGenericArguments().Length : 0, !method.IsStatic);
    }

    private static string TypeSignature(Type type)
    {
        if (type.IsGenericParameter) return (type.DeclaringMethod is null ? "!" : "!!") + type.GenericParameterPosition;
        if (type.IsByRef || type.IsPointer) return TypeSignature(type.GetElementType()!) + (type.IsByRef ? "&" : "*");
        if (type.IsArray) return TypeSignature(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
        if (type.IsGenericType)
            return type.GetGenericTypeDefinition().FullName + "<" + string.Join(",", type.GetGenericArguments().Select(TypeSignature)) + ">";
        return type.FullName ?? type.Name;
    }

    private void Demand(ApiTarget target, ApiOperation operation)
    {
        var decision = policy.Evaluate(target, operation);
        if (!decision.Allowed) throw Refuse(decision.Reason ?? "The target is not approved.");
    }

    private static InvalidOperationException Refuse(string message) => new("Reflection access: " + message);
}
