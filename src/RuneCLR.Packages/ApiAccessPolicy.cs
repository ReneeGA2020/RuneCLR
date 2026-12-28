using System.Collections.Immutable;

namespace RuneCLR.Packages;

public enum ApiTargetKind { Assembly, Type, Method, Field }

public enum ApiOperation
{
    Reference, ReadMetadata, Invoke, Construct, ReadField, WriteField, CreateDelegate
}

// Value-only identities can cross the policy boundary without rooting a collectible assembly.
// The legacy policy matches member names; signature/IL validation remains a separate gate.
public sealed record ApiTarget(string AssemblyIdentity, ApiTargetKind Kind,
    string? TypeName = null, string? MemberName = null, ApiMethodSignature? Signature = null)
{
    // Set by trusted IL admission or actual runtime-context ownership, never by an assembly's name.
    public bool IsSessionCode { get; init; }

    // Supplied by the runtime bridge for resolved metadata. Static references have no loaded member.
    public ApiRuntimeMember? RuntimeMember { get; init; }

    internal bool HasValidatedMetadataSignature { get; init; }

    /// <summary>The runtime probe verified a public instance property accessor whose
    /// declaring assembly and actual receiver assembly both belong to this author context.
    /// This describes the operation and grants no access by itself.</summary>
    public bool IsSessionOwnedPropertyAccess { get; internal init; }

    /// <summary>Resolved invocation, construction or field access on an author declaration
    /// with a compatible author receiver when required. Never set by static admission.</summary>
    public bool IsAuthorOwnedAccess { get; internal init; }

    /// <summary>A public parameterless List or Dictionary constructor with closed data arguments
    /// verified against this author context. The policy still decides construction.</summary>
    public bool IsAuthorDataCollectionConstruction { get; internal init; }

    /// <summary>Exact trusted System.Runtime MemberRef, including unmodified ECMA signature.
    /// Identifies the reference only. Admission also requires a guarded Required context.</summary>
    public bool IsEnvironmentReadV1 { get; internal init; }

    /// <summary>Only for a direct CreateSpan reference consuming proven compiler-owned RVA data.</summary>
    public bool IsProvenStaticSpanInitializer { get; internal init; }

    /// <summary>Set by IL admission after proving a default-binder lookup on the verified runtime.</summary>
    public bool IsProvenDefaultBinderLookup { get; internal init; }

    /// <summary>Only for static references consumed exclusively by a checked local inline-array
    /// construction. This is not authority to call the referenced member through reflection.</summary>
    public bool IsProvenInlineArrayAccess { get; internal init; }

    /// <summary>Only for a complete, non-escaping own-type-token to module MVID
    /// read proven by guarded IL admission. Grants no runtime reflection access.</summary>
    public bool IsProvenOwnModuleIdentityRead { get; internal init; }

    /// <summary>Only for a guarded, non-escaping read of an embedded resource from
    /// the current author assembly, after its PE manifest entry and owning type
    /// token were verified. This never authorizes arbitrary Assembly or resource
    /// APIs, external assemblies, files or resource writes.</summary>
    public bool IsProvenOwnEmbeddedResourceRead { get; internal init; }
    public bool IsProvenOwnParameterRead { get; internal init; }

    /// <summary>Only for Roslyn [GeneratedRegex] timeout reads: System.AppContext.GetData("REGEX_DEFAULT_MATCH_TIMEOUT").</summary>
    public bool IsProvenGeneratedRegexTimeoutRead { get; internal init; }

    /// <summary>Only for own-assembly System.Reflection.AssemblyMetadataAttribute reads via CustomAttributeExtensions.</summary>
    public bool IsProvenOwnAssemblyMetadataRead { get; internal init; }

    /// <summary>Only for a complete, non-escaping own-type-token to own-assembly GetTypes()
    /// enumeration proven by IL admission. Grants no arbitrary Assembly reflection access.</summary>
    public bool IsProvenOwnAssemblyTypeEnumeration { get; internal init; }
}

public readonly record struct ApiRuntimeMember(Guid ModuleVersionId, int MetadataToken,
    bool DeclaringTypeIsVisible, bool MemberIsPublic);

public sealed record ApiMethodSignature(string ReturnType, ImmutableArray<string> ParameterTypes,
    int GenericArity, bool IsInstance);

public readonly record struct ApiDecision(bool Allowed, string? Reason)
{
    public static ApiDecision Allow => new(true, null);
    public static ApiDecision Deny(string reason) => new(false, reason);
}

/// <summary>A decision over a resolved target, not an assembly loader or runtime interceptor.</summary>
public interface IApiAccessPolicy
{
    ApiDecision Evaluate(ApiTarget target, ApiOperation operation);
}

/// <summary>Opt-in for policies fixed for the lifetime of a RequiredAuthorReflection attachment.
/// Allows reuse of successful decisions on exact author members and their data types.
/// A policy that can change its decisions must not implement this contract.</summary>
public interface IStableAuthorReflectionPolicy : IApiAccessPolicy
{
    bool EnableAuthorReflectionCache { get; }
}
