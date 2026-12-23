# Bounded managed-value admission

These are additional static proofs in `managed-il-gameplay-v1`, not new API
permissions or a general IL verifier. Every image still requires ordinary
intake, API policy, loading, lifetime and execution-mode checks.

## Immutable integer lengths

A direct value getter can contribute an allocation bound when its same-image
private `initonly Int32` field belongs to a non-generic sequential readonly value
type. Admission inspects all field references and all constructors, including
explicit parameterless constructors. Default values contribute zero. Every
reachable store must supply a nonnegative bounded value; unknown writes,
field-address escapes and receiver escapes refuse the proof. Exact framework
readonly-span accessors may supply a length constrained along all incoming
control-flow paths. Joins retain the weakest upper bound.

Constructor bodies and their analysis state have fixed limits. Unknown calls,
unmodelled control flow and exhausted work budgets do not establish an invariant.
The allocation still charges the original aligned, method-wide 4096-byte budget,
with the existing layout, loop, handler and local-lifetime restrictions.

## Compiler metadata and local value copies

The standard `unmanaged` generic constraint is recognized only as the exact
verified framework `ValueType modreq(UnmanagedType)` plus the matching generic
parameter flags and `IsUnmanagedAttribute`. The modifier is not permission to
reference `UnmanagedType` as an ordinary type or use any interop operation.

Inline-array helpers still require complete helper and caller proofs. Typed
by-value production can include managed generic receivers, enum-backed value
layouts, value constructors and record updates through independent managed
locals. An element reference is never an argument to those producers. A closed
same-image instance consumer may copy elements out of a readonly view; a
transparent value getter must actually contain only the matching field read.
Open virtual consumers and forwarded span/element addresses remain unproven.
Direct author `Unsafe`/`MemoryMarshal` references retain normal policy refusal.

Managed reference objects may be constructed above the inline destination using
only ordinary managed by-value arguments. Neither the destination nor an element
address is an input to the constructor. Exact invariant-culture scalar formatting
and the verified `JsonTypeInfoResolver.Combine(ReadOnlySpan<IJsonTypeInfoResolver>)`
copying overload can consume these values; their ordinary API decisions remain
independent. Other span consumers still require their own complete proof.

An actual `InternalsVisibleTo` declaration requires additional evidence, rather
than disabling all local compiler lowering. The host supplies the entire selected
author catalog as exact private images and must validate every load against that
catalog. Exactly one active origin guard is required. All selected identities
must have matching image/hash evidence, the current image must match its catalog
entry, and no other catalog image may reference the proven internal helper type.
Forwarded/linked modules, incomplete catalogs, external helper references and
helper type-token uses provide no proof. Unselected friend names are not load
authority. Signature and image scanning share the existing bounded work budget.
The original runtime reflection bridge continues to refuse byref/byref-like
helper invocation and reflected delegate construction.

Managed `??`/`?.` productions use only forward, uniquely entered compiler joins
above the destination, with at most16 nested null-coalescing checks. Both paths
retain compatible reference values; branch/EH protection still audits the whole
initializer. An implicit value-type receiver can supply an immediate own-field
value without exposing its address. The verified readonly-span Task.WhenAll
overload copies/consumes task references, as does the existing Task.WhenAny case;
neither grants arbitrary span consumers or unproven byref producers.

## Own module identifiers

Guarded admission can mark only the exact framework references in a complete
`ldtoken` of an own-image type, `Type.GetTypeFromHandle`, `Type.Module`,
`Module.ModuleVersionId` chain. Nested and constructed generic own types retain
the same image identity. Every use of a marked MemberRef must have that shape;
branches or exception boundaries cannot enter or split the chain. Multiple live
guards, missing/disposed guards, other receivers, address/token uses of getters,
and incomplete chains provide no proof. Inspection work remains bounded.

The marker is limited to the table entry and those proven member signatures.
Fields, locals, author method signatures or other uses of `Module` receive no
permission from it. It does not enable module resolution, enumeration, loading,
native handles, assembly access, or a runtime reflected getter. The embedding
policy must opt into this exact static evidence and retains its ordinary API
rules. Author-domain reflection continues through its existing ownership guard.

## Method-generic managed delegates

Actual selected provider definitions use the same deferred method-variable
binding as standard delegates. A MemberRef has no caller: concrete types are
checked when collecting definitions, and method-variable indices are checked
against each actual calling method's generic parameter ownership and arity.
Constructor/Invoke signatures and handler substitution still match the verified
provider. Missing provider evidence, malformed indices, mismatched handlers and
raw native-integer/function-pointer use retain their original refusals.

Vectors additionally implement the five actual framework generic collection
interfaces: IEnumerable, ICollection, IList, IReadOnlyCollection and IReadOnlyList.
Conversion requires the exact verified interface definition and identical
elements or an existing managed reference conversion. It never boxes value
elements. Multidimensional arrays use Array's real nongeneric metadata, not the
vector-only generic interfaces. CLR covariant array-store checks remain active.

## Private span entry bounds

A private static helper does not by itself have a closed call graph. The
cross-method proof additionally requires exactly one live origin-guard attachment
for the same host policy, a non-generic target, no method-address or token escape,
and a finite bound at every direct call site in the image. Header writes or
unknown address consumers refuse. Fixed primitive stack spans and exact checked
`Slice(start, length)` results can provide bounds. Unbounded callers and cycles
refuse; there is no assumption that invocation counts are bounded.

The existing reflection bridge refuses reflection delegate factories and
byref-like reflective arguments. Without that actual attachment, or after its
disposal, cross-method evidence is unavailable. The registry retains only weak
owners and never repairs or resets runtime state. It does not establish the
Required or ProtectedJit execution mode: the host must still select and verify
that mode through its original runtime contract.

Each policy can retain at most 64 live attachments. At that limit, a new
attachment fails and disposes its unreturned session; successful attachments
are never omitted from the registry. Disposed or expired owners are removed
before checking capacity, so later attachments can reuse that capacity.

The exact verified framework character `Split` overload can consume a local
`Span<Range>` destination by value. Its ordinary API decision remains independent
of this local-lifetime proof. Arbitrary framework or author span consumers are
not granted the same permission.

Packaging regressions exercise independent Debug/Release fixtures and negative
entry/escape cases. Matching private-runtime tests exercise Required policy 1
and ProtectedJit separately, including reflected entry refusal. They do not
execute external author images or establish a deployed product result.
