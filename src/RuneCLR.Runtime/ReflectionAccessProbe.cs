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
    private readonly IApiAccessPolicy policy = policy ?? throw new ArgumentNullException(nameof(policy));
    private readonly Func<Assembly, bool>? sessionOwns;

    internal ReflectionAccessProbe(IApiAccessPolicy policy, Func<Assembly, bool> sessionOwns) : this(policy)
        => this.sessionOwns = sessionOwns;

    public object? Invoke(MethodInfo method, object? instance, params object?[]? arguments)
    {
        DemandInvocation(method, instance, arguments);
        return method.Invoke(instance, arguments);
    }

    internal void DemandInvocation(MethodInfo method, object? instance, object?[]? arguments,
        bool runtimeDispatch = false, bool declaration = false)
    {
        ArgumentNullException.ThrowIfNull(method);
        DemandMethod(method, ApiOperation.Invoke, instance, runtimeDispatch, declaration);
        DemandArguments(arguments);
    }

    public object Construct(ConstructorInfo constructor, params object?[]? arguments)
    {
        DemandConstruction(constructor, null, arguments);
        return constructor.Invoke(arguments);
    }

    internal void DemandConstruction(ConstructorInfo constructor, object? instance, object?[]? arguments)
    {
        ArgumentNullException.ThrowIfNull(constructor);
        DemandMethod(constructor, ApiOperation.Construct, instance);
        if (instance is not null)
        {
            if (!constructor.DeclaringType!.IsInstanceOfType(instance))
                throw Refuse("The constructor requires a compatible existing receiver.");
            DemandType(instance.GetType());
        }
        DemandArguments(arguments);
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

    internal void DemandFieldRead(FieldInfo field, object? instance) => DemandField(field, ApiOperation.ReadField, instance);

    internal void DemandFieldWrite(FieldInfo field, object? instance, object? value)
    {
        DemandField(field, ApiOperation.WriteField, instance);
        if (field.IsInitOnly || field.IsLiteral) throw Refuse("Writing readonly or literal fields is unsupported by this probe.");
        if (value is not null) DemandType(value.GetType());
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
        var owned = IsOwnedAccess(method, method.IsStatic, instance);
        if (!owned || !IsApproved(method, operation))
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
            if (owned && CanReuseSignature(method)) Remember(method, operation);
        }
        if (!method.IsStatic && method is not ConstructorInfo)
        {
            if (instance is null || !method.DeclaringType!.IsInstanceOfType(instance))
                throw Refuse("The invocation requires a compatible receiver.");
            if (!owned || !CanReuse || instance.GetType() != method.DeclaringType) DemandType(instance.GetType());
            // A runtime bridge must resolve actual dispatch. Do not check a base method then execute an unchecked override.
            if (!runtimeDispatch && method.IsVirtual && !method.IsFinal && instance.GetType() != method.DeclaringType)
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
        var owned = IsOwnedAccess(field, field.IsStatic, instance);
        if (!owned || !IsApproved(field, operation))
        {
            var target = Describe(field);
            Demand(owned ? target with { IsAuthorOwnedAccess = true } : target, operation);
            DemandType(field.DeclaringType!);
            DemandType(field.FieldType);
            if (owned && CanReuse && IsDataType(field.DeclaringType!) && IsDataType(field.FieldType))
                Remember(field, operation);
        }
        if (!field.IsStatic)
        {
            if (instance is null || !field.DeclaringType!.IsInstanceOfType(instance))
                throw Refuse("The field requires a compatible receiver.");
            if (!owned || !CanReuse || instance.GetType() != field.DeclaringType) DemandType(instance.GetType());
        }
    }

    private void DemandArguments(object?[]? arguments)
    {
        if (arguments is null) return;
        foreach (var value in arguments)
            if (value is not null) DemandType(value.GetType());
    }

    private void DemandType(Type type)
    {
        if (type == typeof(void)) return;
        if (type.IsGenericParameter) return;
        if (type.IsByRef || type.IsPointer || type.IsFunctionPointer || type.IsByRefLike ||
            type == typeof(IntPtr) || type == typeof(UIntPtr) || type == typeof(TypedReference))
            throw Refuse("Byref, native and byref-like types are unsupported by this probe.");
        if (type.IsArray)
        {
            DemandType(type.GetElementType()!);
            return;
        }
        if (IsApproved(type, ApiOperation.Reference)) return;
        Demand(Describe(type), ApiOperation.Reference);
        if (type.IsGenericType)
            foreach (var argument in type.GetGenericArguments()) DemandType(argument);
        if (CanReuse && IsDataType(type)) Remember(type, ApiOperation.Reference);
    }

    // Weak keys are the exact closed runtime members, never names or tokens. The table
    // lives only in this attachment. The bridge still checks origin and dispatch on every call.
    private sealed class Approvals { internal int Mask; }
    private readonly ConditionalWeakTable<MemberInfo, Approvals> approvals = new();
    private bool CanReuse => sessionOwns is not null
        && policy is IStableAuthorReflectionPolicy { EnableAuthorReflectionCache: true };

    private bool IsApproved(MemberInfo member, ApiOperation operation) =>
        CanReuse && approvals.TryGetValue(member, out var entry)
        && (Volatile.Read(ref entry.Mask) & (1 << (int)operation)) != 0;

    private void Remember(MemberInfo member, ApiOperation operation)
    {
        if (CanReuse)
            Interlocked.Or(ref approvals.GetValue(member, static _ => new Approvals()).Mask, 1 << (int)operation);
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
        return receiver is not null && type.IsInstanceOfType(receiver) && sessionOwns(receiver.GetType().Assembly);
    }

    private bool IsDataType(Type type)
    {
        if (type == typeof(void) || type == typeof(string) || type.IsPrimitive) return true;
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
