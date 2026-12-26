using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using RuneCLR.Packages;

#if RUNECLR_PACKAGES_REFLECTION
namespace RuneCLR.Packages;
#else
namespace RuneCLR.Runtime;
#endif

/// <summary>Installs a trusted host's policy for the private reflection experiment.
/// This does not enable reflection in versioned gameplay packages or cover every reflection route.</summary>
#if RUNECLR_PACKAGES_REFLECTION
internal
#else
public
#endif
static class PrototypeReflectionPolicy
{
    // Keep the author classification through retirement without retaining a collectible context.
    private static readonly ConditionalWeakTable<AssemblyLoadContext, object> AuthorContexts = new();
    private static readonly Lazy<Func<Action<MemberInfo, object?, object?[]?, int>, IDisposable>> Entry = new(Bind);
    private delegate IDisposable CreateSession(Action<MemberInfo, object?, object?[]?, int> check,
        AssemblyLoadContext context, Action<byte[], string?> admit, out Func<IDisposable> activate);
    private delegate IDisposable CreateSessionFixed(Action<MemberInfo, object?, object?[]?, int> check,
        Action<MemberInfo, object?, int, object?, object?, object?, object?, int> checkFixed,
        AssemblyLoadContext context, Action<byte[], string?> admit, out Func<IDisposable> activate);
    private static readonly Lazy<CreateSession> SessionEntry = new(BindSession);
    private static readonly Lazy<CreateSessionFixed?> SessionFixedEntry = new(TryBindSessionFixed);
    private static readonly Lazy<Func<int>> OriginScanCapability = new(BindOriginScan);

    public static IDisposable Enter(IApiAccessPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var enter = Entry.Value;
        return enter(Checker(policy));
    }

    internal static void Prepare()
    {
        if (!AppContext.TryGetSwitch("RuneCLR.EnableReflectionPolicy", out bool enabled) || !enabled)
            throw new PlatformNotSupportedException("The RuneCLR reflection-policy experiment is disabled.");
        _ = SessionEntry.Value;
    }

    internal static void PrepareOriginScan()
    {
        int capabilities;
        try { capabilities = OriginScanCapability.Value(); }
        catch (PlatformNotSupportedException) { throw; }
        catch (Exception error)
        {
            throw new PlatformNotSupportedException(
                "The runtime reflection-policy origin-scan capability cannot be queried.", error);
        }
        if ((capabilities & 1) == 0)
            throw new PlatformNotSupportedException(
                "The runtime reflection-policy origin-scan capability is unavailable. " +
                "Start the process with RuneCLR.EnableReflectionPolicyOriginScan=true and use a " +
                "runtime that reports capability bit 0.");
    }

    private static Func<int> BindOriginScan()
    {
        try
        {
            var type = typeof(MethodInfo).Assembly.GetType("System.Reflection.RuneCLRReflectionPolicy", false)
                ?? throw new PlatformNotSupportedException(
                    "The runtime does not provide the reflection-policy origin-scan capability.");
            var method = Method(type, "RuneCLR_GetReflectionPolicyCapabilities",
                isStatic: true, typeof(int));
            return method.CreateDelegate<Func<int>>();
        }
        catch (PlatformNotSupportedException) { throw; }
        catch (Exception error)
        {
            throw new PlatformNotSupportedException(
                "The runtime reflection-policy origin-scan capability cannot be bound.", error);
        }
    }

    internal static ReflectionPolicySession Create(IApiAccessPolicy policy, AssemblyLoadContext context, Action<byte[], string?> admit)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var probe = CreateProbe(policy, context);
        var arrayCheck = WrapArrayCheck(probe);
        IDisposable session;
        Func<IDisposable> activate;
        if (SessionFixedEntry.Value is { } createFixed)
            session = createFixed(arrayCheck, WrapFixedCheck(probe), context, admit, out activate);
        else
            session = SessionEntry.Value(arrayCheck, context, admit, out activate);
        AuthorContexts.GetValue(context, static _ => new object());
        return new ReflectionPolicySession(session, activate);
    }

    private static ReflectionAccessProbe CreateProbe(IApiAccessPolicy policy, AssemblyLoadContext? context)
    {
        if (context is null) return new ReflectionAccessProbe(policy);
        bool Owns(Assembly assembly)
        {
            if (ReferenceEquals(assembly, typeof(object).Assembly)) return false;
            var owner = AssemblyLoadContext.GetLoadContext(assembly);
            if (ReferenceEquals(owner, context)) return true;
            if (owner is { IsCollectible: true } && AuthorContexts.TryGetValue(owner, out _))
                throw new InvalidOperationException("Reflection access: target belongs to another author context.");
            return false;
        }
        return new ReflectionAccessProbe(policy, Owns);
    }

    private static Action<MemberInfo, object?, object?[]?, int> Checker(IApiAccessPolicy policy, AssemblyLoadContext? context = null)
        => WrapArrayCheck(CreateProbe(policy, context));

    private static Action<MemberInfo, object?, object?[]?, int> WrapArrayCheck(ReflectionAccessProbe probe) =>
        (member, receiver, arguments, operation) =>
        {
            // Wire IDs are independent of the public ApiOperation enum's ordinal values.
            if (operation == 0 && member is MethodInfo method)
            {
                probe.DemandInvocation(method, receiver, arguments, runtimeDispatch: true);
                return;
            }
            if (operation == 1 && member is ConstructorInfo constructor)
            {
                probe.DemandConstruction(constructor, receiver, arguments);
                return;
            }
            if (operation == 4 && member is MethodInfo virtualMethod && virtualMethod.IsVirtual && !virtualMethod.IsStatic)
            {
                probe.DemandInvocation(virtualMethod, receiver, arguments, runtimeDispatch: true, declaration: true);
                return;
            }
            if (operation == 2 && member is FieldInfo readField && arguments is null)
            {
                probe.DemandFieldRead(readField, receiver);
                return;
            }
            if (operation == 3 && member is FieldInfo writeField && arguments is { Length: 1 })
            {
                probe.DemandFieldWrite(writeField, receiver, arguments[0]);
                return;
            }
            if (operation == 5 && member is Type type && receiver is null && arguments is null)
            {
                probe.DemandDefaultConstruction(type);
                return;
            }
            throw new InvalidOperationException("Unsupported reflection-policy operation or metadata shape.");
        };

    private static Action<MemberInfo, object?, int, object?, object?, object?, object?, int> WrapFixedCheck(ReflectionAccessProbe probe) =>
        (member, receiver, argCount, arg1, arg2, arg3, arg4, operation) =>
        {
            if (operation == 0 && member is MethodInfo method)
            {
                probe.DemandInvocationFixed(method, receiver, argCount, arg1, arg2, arg3, arg4, runtimeDispatch: true);
                return;
            }
            if (operation == 1 && member is ConstructorInfo constructor)
            {
                probe.DemandConstructionFixed(constructor, receiver, argCount, arg1, arg2, arg3, arg4);
                return;
            }
            if (operation == 4 && member is MethodInfo virtualMethod && virtualMethod.IsVirtual && !virtualMethod.IsStatic)
            {
                probe.DemandInvocationFixed(virtualMethod, receiver, argCount, arg1, arg2, arg3, arg4, runtimeDispatch: true, declaration: true);
                return;
            }
            if (operation == 2 && member is FieldInfo readField && argCount == 0)
            {
                probe.DemandFieldRead(readField, receiver);
                return;
            }
            if (operation == 3 && member is FieldInfo writeField && argCount == 1)
            {
                probe.DemandFieldWrite(writeField, receiver, arg1);
                return;
            }
            if (operation == 5 && member is Type type && receiver is null && argCount == 0)
            {
                probe.DemandDefaultConstruction(type);
                return;
            }
            throw new InvalidOperationException("Unsupported reflection-policy operation or metadata shape.");
        };

    private static Func<Action<MemberInfo, object?, object?[]?, int>, IDisposable> Bind()
    {
        Func<Action<MemberInfo, object?, object?[]?, int>, IDisposable> enter;
        try
        {
#if !RUNECLR_PACKAGES_REFLECTION
            _ = RequiredInterpreterBridge.Bind();
#endif
            var type = typeof(MethodInfo).Assembly.GetType("System.Reflection.RuneCLRReflectionPolicy", throwOnError: true)!;
            var version = Method(type, "RuneCLR_GetReflectionPolicyVersion", true, typeof(int))
                .CreateDelegate<Func<int>>();
            if (version() != 4) throw new PlatformNotSupportedException("Reflection-policy version 4 is required.");
            enter = Method(type, "RuneCLR_EnterReflectionPolicy", true, typeof(IDisposable),
                typeof(Action<MemberInfo, object?, object?[]?, int>))
                .CreateDelegate<Func<Action<MemberInfo, object?, object?[]?, int>, IDisposable>>();
        }
        catch (PlatformNotSupportedException) { throw; }
        catch (Exception error)
        {
            throw new PlatformNotSupportedException("The reflection-policy experiment needs matching private CoreLib/runtime support.", error);
        }

        return enter;
    }

    private static CreateSession BindSession()
    {
        _ = Entry.Value;
        return Method(typeof(MethodInfo).Assembly.GetType("System.Reflection.RuneCLRReflectionPolicy", true)!,
            "RuneCLR_CreateReflectionPolicySession", true, typeof(IDisposable),
            typeof(Action<MemberInfo, object?, object?[]?, int>), typeof(AssemblyLoadContext), typeof(Action<byte[], string?>),
            typeof(Func<IDisposable>).MakeByRefType()).CreateDelegate<CreateSession>();
    }

    private static CreateSessionFixed? TryBindSessionFixed()
    {
        try
        {
            _ = Entry.Value;
            var type = typeof(MethodInfo).Assembly.GetType("System.Reflection.RuneCLRReflectionPolicy", false);
            if (type is null) return null;
            var flags = BindingFlags.NonPublic | BindingFlags.DeclaredOnly | BindingFlags.Static;
            var parameters = new[]
            {
                typeof(Action<MemberInfo, object?, object?[]?, int>),
                typeof(Action<MemberInfo, object?, int, object?, object?, object?, object?, int>),
                typeof(AssemblyLoadContext),
                typeof(Action<byte[], string?>),
                typeof(Func<IDisposable>).MakeByRefType()
            };
            var method = type.GetMethod("RuneCLR_CreateReflectionPolicySessionFixed", flags, binder: null, types: parameters, modifiers: null);
            if (method is null || !method.IsPrivate || !method.IsStatic || method.ReturnType != typeof(IDisposable) || method.IsGenericMethod)
                return null;
            return method.CreateDelegate<CreateSessionFixed>();
        }
        catch
        {
            return null;
        }
    }

    private static MethodInfo Method(Type type, string name, bool isStatic, Type result, params Type[] parameters)
    {
#if RUNECLR_PACKAGES_REFLECTION
        var flags = BindingFlags.NonPublic | BindingFlags.DeclaredOnly |
            (isStatic ? BindingFlags.Static : BindingFlags.Instance);
        var method = type.GetMethod(name, flags, binder: null, types: parameters, modifiers: null);
        if (method is null || !method.IsPrivate || method.IsStatic != isStatic || method.ReturnType != result ||
            method.IsGenericMethod)
            throw new PlatformNotSupportedException("The trusted CoreLib lacks the fixed " + name + " signature.");
        return method;
#else
        return RequiredInterpreterBridge.Method(type, name, isStatic, result, parameters);
#endif
    }
}

internal sealed class ReflectionPolicySession(IDisposable owner, Func<IDisposable> activate) : IDisposable
{
    private IDisposable? _owner = owner;
    private Func<IDisposable>? _activate = activate;
    internal IDisposable Activate() => (_activate ?? throw new ObjectDisposedException(nameof(ReflectionPolicySession)))();
    public void Dispose()
    {
        _activate = null;
        Interlocked.Exchange(ref _owner, null)?.Dispose();
    }
}
