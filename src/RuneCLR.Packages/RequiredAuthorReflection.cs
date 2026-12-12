using System.Reflection;
using System.Runtime.Loader;

namespace RuneCLR.Packages;

/// <summary>Attaches target checking to a host-owned Required author context.</summary>
public sealed class RequiredAuthorReflection : IDisposable
{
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
            return owner;
        }
        catch
        {
            owner.Dispose();
            throw;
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
