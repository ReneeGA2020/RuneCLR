using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.CompilerServices;

namespace RuneCLR.Packages;

/// <summary>Attaches target checking to a host-owned interpreter-required or protected JIT author context.</summary>
public sealed class RequiredAuthorReflection : IDisposable
{
    private sealed class AttachedPolicies
    {
        internal readonly List<WeakReference<RequiredAuthorReflection>> Owners = [];
    }
    private static readonly ConditionalWeakTable<IApiAccessPolicy, AttachedPolicies> attachedPolicies = new();

    // Evidence for admission only. Weak owners never keep an author context or
    // its policy session alive. Disposed/missing guards provide no call-graph fact.
    internal static bool HasActiveAdmissionGuard(IApiAccessPolicy policy)
    {
        if (!attachedPolicies.TryGetValue(policy, out var attached)) return false;
        lock (attached)
            return attached.Owners.Count(reference => reference.TryGetTarget(out var owner) && owner.context is not null && owner.session is not null) == 1;
    }
    [ThreadStatic]
    private static PendingImage? pendingImage;
    private sealed class PendingImage(RequiredAuthorReflection owner, byte[] bytes)
    {
        internal RequiredAuthorReflection Owner { get; } = owner;
        internal byte[] Bytes { get; } = bytes;
        internal bool Consumed { get; set; }
    }

    private AssemblyLoadContext? context;
    private ReflectionPolicySession? session;

    private RequiredAuthorReflection(AssemblyLoadContext context) => this.context = context;

    /// <summary>True only for an active attachment to a runtime-created protected JIT context.
    /// This is not a per-method execution witness.</summary>
    public bool IsProtectedJit => context is { } current && IsProtectedContext(current);

    private static bool IsProtectedContext(AssemblyLoadContext current)
    {
        var method = typeof(AssemblyLoadContext).GetMethod("RuneCLR_IsProtectedJitV1",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
        return method is { IsGenericMethod: false } && method.ReturnType == typeof(bool)
            && method.CreateDelegate<Func<bool>>(current)();
    }

    /// <summary>Creates an empty controlled author context on a matching supported runtime.
    /// Null selects the host's existing interpreter-required path, never an ordinary context.
    /// Before loading any bytes the host must attach its policy and validate all author images.</summary>
    public static AssemblyLoadContext? TryCreateProtectedJit(string name,
        Func<AssemblyLoadContext, AssemblyName, Assembly?> resolver)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(resolver);
        var architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        bool desktop = (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && !OperatingSystem.IsAndroid()
            && architecture == System.Runtime.InteropServices.Architecture.X64;
        bool android = OperatingSystem.IsAndroid() && architecture == System.Runtime.InteropServices.Architecture.Arm64;
        if (!desktop && !android)
            return null;

        var factory = typeof(AssemblyLoadContext).GetMethod("RuneCLR_CreateProtectedJitV1",
            BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly, null,
            [typeof(string), typeof(Func<AssemblyLoadContext, AssemblyName, Assembly?>)], null);
        if (factory is null) return null;
        if (!factory.IsPrivate || factory.IsGenericMethod || factory.ReturnType != typeof(AssemblyLoadContext))
            throw new PlatformNotSupportedException("Invalid protected author factory contract.");
        try
        {
            PrototypeReflectionPolicy.Prepare();
            PrototypeReflectionPolicy.PrepareOriginScan();
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }

        var create = factory.CreateDelegate<Func<string, Func<AssemblyLoadContext, AssemblyName, Assembly?>, AssemblyLoadContext?>>();
        var candidate = create(name, resolver);
        if (candidate is null) return null;
        try
        {
            if (!candidate.IsCollectible || candidate.Assemblies.Any() || !IsProtectedContext(candidate))
                throw new PlatformNotSupportedException("Invalid protected author context.");
            return candidate;
        }
        catch
        {
            if (candidate.IsCollectible) candidate.Unload();
            throw;
        }
    }

    /// <summary>Returns null when the host runtime has no active origin scan capability.</summary>
    public static RequiredAuthorReflection? TryAttach(AssemblyLoadContext context, IApiAccessPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(policy);
        if (!context.IsCollectible || context.Assemblies.Any())
            throw new ArgumentException("Reflection policy must be attached before the context loads an author image.", nameof(context));
        try
        {
            PrototypeReflectionPolicy.Prepare();
            PrototypeReflectionPolicy.PrepareOriginScan();
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }

        var owner = new RequiredAuthorReflection(context);
        owner.session = PrototypeReflectionPolicy.Create(policy, context, owner.AdmitOwnedImage);
        try
        {
            // CoreLib begins checking author origins after the first activation.
            using (owner.session.Activate()) { }
            if (owner.IsProtectedJit && !owner.TryEnableEnvironmentGuard())
                throw new PlatformNotSupportedException("The protected author context requires environment guard V1.");
            var attached = attachedPolicies.GetValue(policy, static _ => new());
            lock (attached)
            {
                attached.Owners.RemoveAll(reference => !reference.TryGetTarget(out var previous) || previous.context is null || previous.session is null);
                // A successful but untracked owner could later make multiple
                // live attachments look like exactly one. Fail and dispose the
                // new session rather than omit it from the bounded registry.
                if (attached.Owners.Count >= 64)
                    throw new InvalidOperationException("The policy origin-guard attachment limit was reached.");
                attached.Owners.Add(new(owner));
            }
            return owner;
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    /// <summary>Opt into V1 call and delegate guards before the first owned image.
    /// A missing bridge or an older native runtime leaves admission fail-closed.</summary>
    public bool TryEnableEnvironmentGuard()
    {
        var owner = context ?? throw new ObjectDisposedException(nameof(RequiredAuthorReflection));
        if (owner.Assemblies.Any()) return false;
        var enable = typeof(AssemblyLoadContext).GetMethod("RuneCLR_EnableEnvironmentGuardV1",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
        if (enable is null || enable.ReturnType != typeof(int) || enable.IsGenericMethod) return false;
        try
        {
            return enable.CreateDelegate<Func<int>>(owner)() == 1;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Loads the buffer already verified by the host's normal author admission.</summary>
    public Assembly LoadOwnedImage(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var loadContext = context ?? throw new ObjectDisposedException(nameof(RequiredAuthorReflection));
        var previous = pendingImage;
        var pending = new PendingImage(this, bytes);
        pendingImage = pending;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var assembly = loadContext.LoadFromStream(stream);
            if (!pending.Consumed)
                throw new InvalidOperationException("The Required author load did not pass the runtime policy callback.");
            return assembly;
        }
        finally
        {
            pendingImage = previous;
        }
    }

    private void AdmitOwnedImage(byte[] bytes, string? path)
    {
        if (path is not null || pendingImage is not { Consumed: false } pending ||
            !ReferenceEquals(pending.Owner, this) || !bytes.AsSpan().SequenceEqual(pending.Bytes))
            throw new InvalidOperationException("Author assembly loading requires the host's admitted image.");
        pending.Consumed = true;
    }

    public void Dispose()
    {
        context = null;
        Interlocked.Exchange(ref session, null)?.Dispose();
    }
}
