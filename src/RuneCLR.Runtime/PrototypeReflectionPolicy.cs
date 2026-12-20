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
    private static readonly Lazy<CreateSession> SessionEntry = new(BindSession);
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
        var session = SessionEntry.Value(Checker(policy, context), context, admit, out var activate);
        AuthorContexts.GetValue(context, static _ => new object());
        return new ReflectionPolicySession(session, activate);
    }

    private static Action<MemberInfo, object?, object?[]?, int> Checker(IApiAccessPolicy policy, AssemblyLoadContext? context = null)
    {
        bool Owns(Assembly assembly)
        {
            var owner = AssemblyLoadContext.GetLoadContext(assembly);
            if (ReferenceEquals(owner, context)) return true;
            if (owner is { IsCollectible: true } && AuthorContexts.TryGetValue(owner, out _))
                throw new InvalidOperationException("Reflection access: target belongs to another author context.");
            return false;
        }

        var probe = context is null ? new ReflectionAccessProbe(policy) : new ReflectionAccessProbe(policy, Owns);
        return (member, receiver, arguments, operation) =>
        {
            // Wire IDs are independent of the public ApiOperation enum's ordinal values.
            switch (operation, member)
            {
                case (0, MethodInfo method): probe.DemandInvocation(method, receiver, arguments, runtimeDispatch: true); break;
                case (4, MethodInfo method) when method.IsVirtual && !method.IsStatic:
                    probe.DemandInvocation(method, receiver, arguments, runtimeDispatch: true, declaration: true); break;
                case (1, ConstructorInfo constructor): probe.DemandConstruction(constructor, receiver, arguments); break;
                case (2, FieldInfo field) when arguments is null: probe.DemandFieldRead(field, receiver); break;
                case (3, FieldInfo field) when arguments is { Length: 1 }: probe.DemandFieldWrite(field, receiver, arguments[0]); break;
                case (5, Type type) when receiver is null && arguments is null: probe.DemandDefaultConstruction(type); break;
                default: throw new InvalidOperationException("Unsupported reflection-policy operation or metadata shape.");
            }
        };
    }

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
