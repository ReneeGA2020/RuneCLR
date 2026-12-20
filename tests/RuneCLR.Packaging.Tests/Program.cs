var cases = BoundedSignatureCases.Cases().Concat(CompilerCases.Cases()).Concat(IntakeCases.Cases()).Concat(ManifestCases.Cases())
    .Concat(PipelineCases.Cases()).Concat(CapabilityCases.Cases()).Concat(HostContractCapabilityCases.Cases())
    .Concat(ApiAccessCases.Cases()).Concat(ApiRuleCases.Cases()).Concat(OpcodeCatalogCases.Cases())
    .Concat(GroupedDelegateCapabilityCases.Cases()).Concat(ExternalHostAdmissionCases.Cases()).Concat(TrustedDelegateCases.Cases())
    .Concat(ManagedDelegateCompatibilityCases.Cases())
    .Concat(ConstructorLookupCases.Cases()).Concat(InlineArrayCases.Cases()).Concat(CompilerLoweringCases.Cases())
    .Concat(FinalizerCapabilityCases.Cases()).Concat(AssemblyIdentityContractCases.Cases())
    .Concat(IteratorThreadAffinityCases.Cases()).ToArray();
var failed = 0;
foreach (var (name, run) in cases)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception exception) { failed++; Console.WriteLine($"FAIL {name}: {exception}"); }
}
Console.WriteLine($"{cases.Length - failed}/{cases.Length} packaging tests passed");
return failed == 0 ? 0 : 1;
