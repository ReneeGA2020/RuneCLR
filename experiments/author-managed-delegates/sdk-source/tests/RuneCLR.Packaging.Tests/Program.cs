if (args.Length > 0 && args[0] == "--required") return AuthorDelegateExecution.Run(args);
if (args.Length == 2 && args[0] == "--providers") return AuthorDelegateExecution.VerifyProviders(args[1]);
var cases = CompilerCases.Cases().Concat(IntakeCases.Cases()).Concat(ManifestCases.Cases())
    .Concat(PipelineCases.Cases()).Concat(CapabilityCases.Cases()).Concat(HostContractCapabilityCases.Cases())
    .Concat(ApiAccessCases.Cases()).Concat(ApiRuleCases.Cases()).Concat(OpcodeCatalogCases.Cases())
    .Concat(GroupedDelegateCapabilityCases.Cases()).Concat(ExternalHostAdmissionCases.Cases()).Concat(TrustedDelegateCases.Cases())
    .Concat(InitializerCapabilityCases.Cases()).Concat(RectangularArrayCapabilityCases.Cases())
    .Concat(SpanInitializerCapabilityCases.Cases()).Concat(StaticByteSpanCapabilityCases.Cases()).Concat(AuthorDelegateCases.Cases()).ToArray();
var failed = 0;
if (args.Length > 0)
{
    if (args.Length != 2 || args[0] != "--filter" || string.IsNullOrWhiteSpace(args[1]))
    { Console.Error.WriteLine("Usage: RuneCLR.Packaging.Tests [--filter <name-fragment>]"); return 2; }
    cases = cases.Where(c => c.Name.Contains(args[1], StringComparison.OrdinalIgnoreCase)).ToArray();
    if (cases.Length == 0) { Console.Error.WriteLine("No matching test cases."); return 2; }
}
foreach (var (name, run) in cases)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception exception) { failed++; Console.WriteLine($"FAIL {name}: {exception}"); }
}
Console.WriteLine($"{cases.Length - failed}/{cases.Length} packaging tests passed");
return failed == 0 ? 0 : 1;
