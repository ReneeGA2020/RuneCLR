using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using RuneCLR.Compiler;
using RuneCLR.Packages;
using RuneCLR.Runtime;

internal static class CapabilityCases
{
    internal static IEnumerable<(string Name, Action Run)> Cases()
    {
        foreach (var (name, body) in new (string, string)[]
        {
            ("Object.GetType", "_ = new object().GetType();"),
            ("Type.GetType", "_ = System.Type.GetType(\"System.Environment\");"),
            ("Activator", "_ = System.Activator.CreateInstance<object>();"),
            ("GC", "System.GC.Collect();"),
            ("Environment", "_ = System.Environment.GetEnvironmentVariable(\"PATH\");"),
            ("reflection", "_ = System.Type.GetType(\"System.Object\")!.GetMethods();"),
            ("Task", "_ = System.Threading.Tasks.Task.Delay(1);"),
            ("delegate invocation", "System.Action action = () => { }; _ = action.DynamicInvoke();")
        })
        {
            var captured = body;
            yield return ($"Capability profile rejects {name} available in fixed references", () => RejectSource(Script(captured)));
        }
        yield return ("Capability profile rejects forbidden calls in unused helpers and constructors", HiddenMethods);
        yield return ("Capability profile rejects forbidden signature-only and generic argument types", ForbiddenSignatures);
        yield return ("Capability profile rejects unsafe pointer IL because SecurityAction is not approved", PointerSignature);
        yield return ("Capability profile rejects a pointer signature without executing it", PointerSignatureBlob);
        yield return ("Capability profile rejects an author ref struct because IsByRefLikeAttribute is not approved", RefStructRejected);
        yield return ("Capability profile rejects unsafe function-pointer IL because SecurityAction is not approved", FunctionPointerSignature);
        yield return ("Capability profile rejects finalizers, module initializers and ThreadStatic state", UnsupportedLifecycle);
        yield return ("Capability profile rejects threading and IO even with explicit wider references", WiderReferences);
        foreach (var (name, opcode) in new (string, byte[])[]
        {
            ("calli", [0x29]), ("jmp", [0x27]), ("localloc", [0xfe, 0x0f]), ("ldtoken", [0xd0])
        })
        {
            var capturedName = name; var capturedOpcode = opcode;
            yield return ($"Capability profile rejects synthetic {name} IL without executing it", () => ForbiddenOpcode(capturedName, capturedOpcode));
        }
        yield return ("Source capability rejection publishes no output and permits a safe recovery package", RejectedPublication);
        yield return ("Raw IL capability rejection publishes no output", RejectedImport);
        yield return ("Capability inspection covers unused private dependency methods", PrivateDependency);
        yield return ("Loader rejects forbidden entry IL after all content hashes are recomputed", RehashedEntry);
        yield return ("Loader rejects forbidden private IL after all content hashes are recomputed", RehashedDependency);
        yield return ("Capability profile cannot downgrade to the previous unrestricted input profile", RehashedProfileDowngrade);
        yield return ("Capability inspection rejects a framework reference with a spoofed public-key token", FrameworkIdentitySpoof);
        yield return ("Capability inspection binds private references by full identity instead of simple name", PrivateIdentityBinding);
        yield return ("Allowed collections, arithmetic and author exceptions retain clean session lifecycle", SafeLifecycle);
        yield return ("An author constructor runs before OnStart and the session still retires", AuthorConstructor);
        yield return ("An author static constructor runs before OnStart and the session still retires", AuthorStaticConstructor);
        yield return ("A throwing author constructor fails before OnStart and the next package still runs", AuthorConstructorFailure);
        yield return ("A throwing author static constructor fails before OnStart and the next package still runs", AuthorStaticConstructorFailure);
        yield return ("Generic, nested, abstract, internal and inherited entry shapes are rejected before run", UnsupportedEntryShapes);
        yield return ("Parameterized constructors and overloaded, explicit, or generic callbacks are rejected before run", UnsupportedCallbackShapes);
        yield return ("A throwing instance field initializer fails before OnStart, and a static field initializer runs only once touched", ThrowingFieldInitializers);
        yield return ("A throwing OnStart keeps the log, releases the entity, and the next package still runs", OnStartFailureRecovery);
        yield return ("An entry that does not implement IMapScript is rejected before run", MissingInterfaceRejected);
        yield return ("A throwing OnTick keeps the earlier log and the next package still runs", OnTickFailureRecovery);
        yield return ("A throwing OnStop is reported on its own and still releases the entity", OnStopFailureRecovery);
        yield return ("Custom delegates and async OnStart are rejected before run", RejectDelegateAndAsync);
        yield return ("An author exception filter runs, handles the failure, and the next package still runs", ExceptionFilterRecovery);
        yield return ("The cooperative API budget stops a second log but not a computation loop", CooperativeBudgetDoesNotStopLoop);
        yield return ("Schedule, resource, and posted-event APIs are rejected before run", RejectHostSchedulingApis);
        yield return ("Remaining schedule, work, and resource accessors are rejected before run", RejectRemainingHostAccessors);
        yield return ("A Signal subscription is rejected because Action is not approved", RejectSignalSubscription);
        yield return ("The approved MapId accessor runs and the next package still runs", ApprovedMapId);
        yield return ("An author Charge call spends the cooperative budget and the next package still runs", AuthorCharge);
        yield return ("An author DestroyEntity releases the entity and the next package still runs", AuthorDestroyEntity);
        yield return ("Destroying an unknown entity fails before OnStart and the next package still runs", DestroyUnknownEntity);
        yield return ("A blank or overlong entity name fails before OnStart and the next package still runs", RejectBadEntityNames);
        yield return ("A null or overlong log fails before OnStart and the next package still runs", RejectBadLogs);
        yield return ("A second log or entity at the host limit fails and the next package still runs", HostCountLimits);
        yield return ("A caught host log limit still stops the session and the next package still runs", CaughtHostLimit);
        yield return ("A caught host entity limit still stops the session and the next package still runs", CaughtEntityLimit);
        yield return ("OnStop runs after a caught entity limit but cannot log and the next package still runs", OnStopAfterCaughtEntityLimit);
        yield return ("An empty OnStop after a caught entity limit adds no OnStop error and the next package still runs", EmptyOnStopAfterCaughtEntityLimit);
        yield return ("A latched log limit is raised again from OnStop but not from an empty OnStop", LatchedLogLimitOnStop);
        yield return ("A latched entity limit blocks SpawnEntity in OnStop and the next package still runs", LatchedLimitBlocksSpawnInOnStop);
        yield return ("A latched log limit blocks SpawnEntity in OnStop and the next package still runs", LatchedLogLimitBlocksSpawnInOnStop);
        yield return ("Reading MapId in OnStop after a latched log limit adds no OnStop error and the next package still runs", LatchedLogLimitAllowsMapIdInOnStop);
        yield return ("A caught log limit in OnStart skips OnTick and the next package still runs", CaughtLogLimitSkipsOnTick);
        yield return ("A caught log limit on the first tick skips the next tick and the next package still runs", CaughtLogLimitSkipsNextTick);
        yield return ("A caught log limit is appended after an author tick failure and the next package still runs", AuthorTickThenLatchedLogLimit);
        yield return ("A non-positive Charge fails before OnTick and the next package still runs", NonPositiveCharge);
        yield return ("An author Charge of int.MaxValue exceeds the callback budget before OnTick and the next package still runs", ChargeMaxValueExceedsBudget);
        yield return ("The cooperative budget refills for OnStart, OnTick, and OnStop", CallbackBudgetRefills);
        yield return ("A refilled callback budget still rejects an overspend on the next tick", RefilledBudgetRejectsOverspend);
        yield return ("OnTick observes the host tick index and duration", HostTickIndexAndDuration);
        yield return ("TickCount 0 runs OnStart and OnStop without calling OnTick", TickCountZeroSkipsOnTick);
        yield return ("A negative TickCount is rejected before the author runs", NegativeTickCountRejected);
        yield return ("A zero TickDuration is rejected before the author runs", ZeroTickDurationRejected);
        yield return ("A negative TickDuration is rejected before the author runs", NegativeTickDurationRejected);
        yield return ("The default MapRunOptions run three 50 millisecond ticks", DefaultRunOptions);
        yield return ("An entity spawned in OnStart is destroyed on the first tick and the second destroy fails", EntitySurvivesUntilDestroy);
        yield return ("Session completion releases an entity the author did not destroy", SessionReleasesLiveEntity);
        yield return ("A caught second destroy does not stop the session", CaughtSecondDestroy);
        yield return ("Destroying one entity leaves the other for session completion", PartialDestroyReleasesSurvivor);
        yield return ("OnStop can destroy an entity spawned in OnStart", OnStopDestroysLiveEntity);
        yield return ("A second destroy in OnStop keeps the completed tick", SecondDestroyInOnStop);
        yield return ("An empty log string is stored", EmptyLogStringStored);
        yield return ("A log of one space is stored unchanged", WhitespaceLogStored);
        yield return ("An entity name of one space is rejected", WhitespaceEntityNameRejected);
        yield return ("A log of exactly 2048 characters is stored", ExactLogLimitStored);
    }

    private static string ContractIdentity => ManagedAssemblyInspector.Inspect(Fixtures.ContractAssembly).AssemblyName;
    private static ReferenceProfile Profile() => new(Fixtures.FrameworkReferenceDirectory, Fixtures.ContractAssembly);
    private static byte[] Compile(string source, string name = "CapabilityProbe", IReadOnlyList<string>? extra = null)
    {
        var result = SourceCompiler.Compile(name, [new("Capability.cs", source)],
            CompilerFixture.ApprovedReferences().Concat(extra ?? []).ToArray());
        Check.Assert(result.Succeeded, "Capability fixture did not compile: " + string.Join("; ", result.Diagnostics.Select(item => item.Message)));
        return result.Assembly!;
    }
    private static string Script(string start, string extra = "") => $$"""
        using RuneCLR;
        public sealed class GameScript : IMapScript
        {
            public void OnStart(IMapContext context) { {{start}} }
            public void OnTick(MapTick tick) { }
            public void OnStop() { }
            {{extra}}
        }
        """;
    private static void Validate(byte[] image, IReadOnlyCollection<string>? privateIdentities = null) =>
        GameplayCapabilityPolicy.Validate(image, privateIdentities ?? [], ContractIdentity);
    private static void RejectSource(string source, IReadOnlyList<string>? extra = null)
    {
        var error = Check.Throws<InvalidDataException>(() => Validate(Compile(source, extra: extra)));
        Check.Assert(error.Message.Contains(GameplayCapabilityPolicy.Profile, StringComparison.Ordinal),
            "Capability rejection did not identify the input profile.");
    }
    private static PackageBuildResult Build(string output, string source = SafeScript, IReadOnlyList<string>? dependencies = null) =>
        PackageBuilder.Compile("CapabilityGame", "GameScript", [new("Capability.cs", source)], Profile(), output, dependencies);

    private static void HiddenMethods()
    {
        RejectSource(Script("", "private static void Unused() { System.Environment.Exit(7); }"));
        RejectSource(Script("", "public GameScript() { System.GC.Collect(); }"));
        RejectSource(Script("", "private static int Value = Read(); private static int Read() => System.Environment.TickCount;"));
    }
    private static void PointerSignature() =>
        RejectUnsafe("public static class Probe { public static unsafe int* Read(int* value) => value; }",
            "System.Security.Permissions.SecurityAction");

    private static void FunctionPointerSignature() =>
        RejectUnsafe("public static class Probe { public static unsafe int Call(delegate*<int, int> value, int input) => value(input); }",
            "System.Security.Permissions.SecurityAction");

    private static void RefStructRejected()
{
        var image = Compile("public ref struct Marker { public int Value; }");
        var error = Check.Throws<InvalidDataException>(() => Validate(image));
        Check.Assert(error.Message.Contains("System.Runtime.CompilerServices.IsByRefLikeAttribute", StringComparison.Ordinal) && error.Message.Contains("is not approved", StringComparison.Ordinal), error.Message);
}

    private static void PointerSignatureBlob()
    {
        var image = Compile("public static class Probe { public static ref int Marker(ref int value) => ref value; }");
        var pattern = new byte[] { 0x06, 0x00, 0x01, 0x10, 0x08, 0x10, 0x08 };
        var found = 0;
        for (var i = 0; i <= image.Length - pattern.Length; i++)
        {
            var match = true;
            for (var j = 0; j < pattern.Length; j++)
                if (image[i + j] != pattern[j]) { match = false; break; }
            if (!match) continue;
            found++;
            image[i + 3] = 0x0F;
            image[i + 5] = 0x0F;
        }
        Check.Assert(found == 1, "Expected one ref int signature, found " + found + ".");
        var error = Check.Throws<InvalidDataException>(() => Validate(image));
        Check.Assert(error.Message.Contains("Pointer signatures are unsupported.", StringComparison.Ordinal), error.Message);
    }

    private static void RejectUnsafe(string source, string expected)
    {
        var result = SourceCompiler.Compile("PointerProbe", [new SourceFile("pointer.cs", source)],
            CompilerFixture.ApprovedReferences().ToArray(), allowUnsafe: true);
        Check.Assert(result.Succeeded && result.Assembly is not null,
            "Unsafe fixture did not compile: " + string.Join("; ", result.Diagnostics.Select(item => item.Message)));
        var error = Check.Throws<InvalidDataException>(() => Validate(result.Assembly!));
        Check.Assert(error.Message.Contains(expected, StringComparison.Ordinal), error.Message);
    }

    private static void ForbiddenSignatures()
    {
        // System.Type itself is a supported metadata value for ParameterInfo and
        // other read-only reflection results. Its unrestricted discovery APIs
        // remain outside the surface.
        RejectSource(Script("", "public static System.Reflection.MethodInfo? Unused(System.Type value) => value.GetMethod(\"X\");"));
        RejectSource(Script("", "public static void Generic<T>(T value) { _ = value!.GetType(); }"));
    }
    private static void UnsupportedLifecycle()
    {
        RejectSource(Script("", "~GameScript() { }"));
        RejectSource(Script("") + " public static class Init { [System.Runtime.CompilerServices.ModuleInitializer] public static void Run() { } }");
        RejectSource(Script("", "[System.ThreadStatic] private static int value;"));
    }
    private static void WiderReferences()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "denied-refs");
        RejectSource(Script("System.Threading.Thread.Sleep(1);"), [Path.Combine(directory, "System.Threading.Thread.dll")]);
        RejectSource(Script("_ = System.IO.File.ReadAllText(\"never-opened\");"), [Path.Combine(directory, "System.IO.FileSystem.dll")]);
    }
    private static void ForbiddenOpcode(string name, byte[] opcode)
    {
        var image = Compile("public static class Probe { public static int ProbeMethod() => 123456; }");
        using var pe = new PEReader(new MemoryStream(image));
        var metadata = pe.GetMetadataReader();
        var handle = metadata.MethodDefinitions.First(handle => metadata.GetString(metadata.GetMethodDefinition(handle).Name) == "ProbeMethod");
        var method = metadata.GetMethodDefinition(handle);
        var section = pe.PEHeaders.SectionHeaders.First(section => method.RelativeVirtualAddress >= section.VirtualAddress
            && method.RelativeVirtualAddress < section.VirtualAddress + section.SizeOfRawData);
        var offset = section.PointerToRawData + method.RelativeVirtualAddress - section.VirtualAddress;
        var headerLength = (image[offset] & 3) == 2 ? 1 : (BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(offset, 2)) >> 12) * 4;
        var il = image.AsSpan(offset + headerLength, pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!.Length);
        // Synthetic opcode mutations are inspected only, never loaded or executed.
        il.Clear(); opcode.CopyTo(il);
        if (opcode.Length == 1) BinaryPrimitives.WriteInt32LittleEndian(il[1..], MetadataTokens.GetToken(handle));
        il[^1] = 0x2a;
        var error = Check.Throws<InvalidDataException>(() => Validate(image));
        Check.Assert(error.Message.Contains(name, StringComparison.OrdinalIgnoreCase), "The opcode rejection did not identify " + name + ".");
        Check.Assert(error.Message.Contains("IL offset ", StringComparison.Ordinal), "The opcode rejection did not include an IL offset.");
    }
    private static void RejectedPublication()
    {
        using var temp = new TempDirectory(); var output = Path.Combine(temp.Path, "rejected");
        Check.Throws<InvalidDataException>(() => Build(output, Script("System.GC.Collect();")));
        Check.Assert(!Directory.Exists(output) && !Directory.EnumerateDirectories(temp.Path, ".runeclr-build-*").Any(),
            "Capability rejection left published output or staging files.");
        var safe = Build(output); Check.Assert(safe.Succeeded, "Recovery build failed."); RunSafe(safe.ManifestPath!);
    }
    private static void RejectedImport()
    {
        using var temp = new TempDirectory(); var input = Path.Combine(temp.Path, "input.dll");
        File.WriteAllBytes(input, Compile(Script("_ = new object().GetType();")));
        var output = Path.Combine(temp.Path, "rejected");
        Check.Throws<InvalidDataException>(() => PackageBuilder.Import("Imported", "GameScript", input, Profile(), output));
        Check.Assert(!Directory.Exists(output), "Forbidden imported IL was published.");
    }
    private static string WriteDependency(TempDirectory temp, string source)
    {
        var input = Path.Combine(temp.Path, "PrivateCapability.dll");
        File.WriteAllBytes(input, Compile(source, "PrivateCapability")); return input;
    }
    private static void PrivateDependency()
    {
        using var temp = new TempDirectory();
        var dependency = WriteDependency(temp, "public static class Helper { public static int Value() => 7; private static void Hidden() { System.GC.Collect(); } }");
        var output = Path.Combine(temp.Path, "rejected");
        Check.Throws<InvalidDataException>(() => Build(output, dependencies: [dependency]));
        Check.Assert(!Directory.Exists(output), "Unused forbidden private dependency was published.");
    }
    private static void RehashedEntry()
    {
        using var temp = new TempDirectory(); var built = Build(Path.Combine(temp.Path, "package"));
        Check.Assert(built.Succeeded, "Safe package build failed.");
        var saved = MapPackage.FromManifest(built.ManifestPath!);
        var manifest = PackageManifestIO.Read(built.ManifestPath!);
        ReplaceAndReseal(built.ManifestPath!, manifest.EntryAssembly, Compile(Script("System.GC.Collect();"), "CapabilityGame"));
        var error = Check.Throws<InvalidDataException>(() => MapPackage.FromManifest(built.ManifestPath!));
        Check.Assert(error.Message.Contains(GameplayCapabilityPolicy.Profile, StringComparison.Ordinal), "Loader missed entry assembly capability inspection.");
        Check.Throws<InvalidDataException>(() => new MapRunner().Run(saved));
        var recovery = Build(Path.Combine(temp.Path, "recovery"));
        Check.Assert(recovery.Succeeded, "Safe recovery package build failed."); RunSafe(recovery.ManifestPath!);
    }
    private static void RehashedDependency()
    {
        using var temp = new TempDirectory();
        var dependency = WriteDependency(temp, "public static class Helper { public static int Value() => 7; }");
        var built = Build(Path.Combine(temp.Path, "package"), dependencies: [dependency]);
        Check.Assert(built.Succeeded, "Safe private package build failed.");
        var manifest = PackageManifestIO.Read(built.ManifestPath!);
        ReplaceAndReseal(built.ManifestPath!, manifest.Dependencies[0].Path,
            Compile("public static class Helper { public static int Value() => 7; private static void Hidden() { System.GC.Collect(); } }", "PrivateCapability"));
        var error = Check.Throws<InvalidDataException>(() => MapPackage.FromManifest(built.ManifestPath!));
        Check.Assert(error.Message.Contains(GameplayCapabilityPolicy.Profile, StringComparison.Ordinal), "Loader missed private assembly capability inspection.");
    }
    private static void RehashedProfileDowngrade()
    {
        using var temp = new TempDirectory(); var built = Build(Path.Combine(temp.Path, "package"));
        Check.Assert(built.Succeeded, "Safe package build failed.");
        var manifest = PackageManifestIO.Read(built.ManifestPath!) with { InputProfile = "managed-il-v1" };
        manifest = manifest with { ContentSha256 = PackageManifestIO.ComputeContentSha256(manifest) };
        PackageManifestIO.Write(built.ManifestPath!, manifest);
        var error = Check.Throws<InvalidDataException>(() => MapPackage.FromManifest(built.ManifestPath!));
        Check.Assert(error.Message.Contains("profile", StringComparison.OrdinalIgnoreCase), "Legacy profile rejection did not identify the unsupported profile.");
    }
    private static void FrameworkIdentitySpoof()
    {
        var image = Compile(Script("")); Validate(image);
        using var pe = new PEReader(new MemoryStream(image)); var metadata = pe.GetMetadataReader();
        var reference = metadata.GetAssemblyReference(metadata.AssemblyReferences.First(handle =>
            metadata.GetString(metadata.GetAssemblyReference(handle).Name) == "System.Runtime"));
        var offset = pe.PEHeaders.MetadataStartOffset + metadata.GetHeapMetadataOffset(HeapIndex.Blob)
            + MetadataTokens.GetHeapOffset(reference.PublicKeyOrToken);
        Check.Assert(image[offset] == 8, "Framework fixture does not contain the expected eight-byte token blob.");
        // Change identity metadata only; the framework's legitimate simple name remains intact.
        image[offset + 1] ^= 1;
        var error = Check.Throws<InvalidDataException>(() => Validate(image));
        Check.Assert(error.Message.Contains("System.Runtime", StringComparison.Ordinal)
            && error.Message.Contains(GameplayCapabilityPolicy.Profile, StringComparison.Ordinal),
            "Spoofed framework identity did not fail capability validation.");
    }
    private static void PrivateIdentityBinding()
    {
        using var temp = new TempDirectory();
        var dependency = WriteDependency(temp, "public static class Helper { public static int Value() => 7; }");
        var image = Compile(Script("context.Log(Helper.Value().ToString());"), extra: [dependency]);
        var identity = ManagedAssemblyInspector.Inspect(dependency).AssemblyName;
        Validate(image, [identity]);
        var wrongIdentity = new AssemblyName(identity) { Version = new Version(77, 0, 0, 0) }.FullName!;
        var error = Check.Throws<InvalidDataException>(() => Validate(image, [wrongIdentity]));
        Check.Assert(error.Message.Contains("PrivateCapability", StringComparison.Ordinal)
            && error.Message.Contains(GameplayCapabilityPolicy.Profile, StringComparison.Ordinal),
            "Private reference incorrectly matched an admitted assembly with the same simple name.");
    }
    private static void ReplaceAndReseal(string manifestPath, string relativePath, byte[] replacement)
    {
        var manifest = PackageManifestIO.Read(manifestPath); var hash = Fixtures.Hash(replacement);
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(manifestPath)!, relativePath), replacement);
        manifest = manifest with
        {
            EntrySha256 = manifest.EntryAssembly == relativePath ? hash : manifest.EntrySha256,
            Files = manifest.Files.Select(file => file.Path == relativePath ? file with { Sha256 = hash } : file).ToArray(),
            Dependencies = manifest.Dependencies.Select(dependency => dependency.Path == relativePath ? dependency with { Sha256 = hash } : dependency).ToArray()
        };
        manifest = manifest with { ContentSha256 = PackageManifestIO.ComputeContentSha256(manifest) };
        PackageManifestIO.Write(manifestPath, manifest);
    }
    private const string SafeScript = """
        using RuneCLR;
        using System;
        using System.Collections.Generic;
        public sealed class GameScript : IMapScript
        {
            private static int starts;
            private IMapContext? context;
            public void OnStart(IMapContext value)
            {
                context = value;
                var values = new List<int> { -3, 4 };
                var counts = new Dictionary<string, int>();
                int sum = 0;
                foreach (var item in values) sum += Math.Abs(item);
                counts["sum"] = Identity(Math.Max(sum, 1));
                context.Log("starts=" + (++starts) + ";sum=" + counts["sum"]);
                context.SpawnEntity("safe");
                try { throw new AuthorException("handled"); }
                catch (AuthorException error) { context.Log(error.Message); }
            }
            public void OnTick(MapTick tick) { }
            public void OnStop() { context!.Log("stopped"); }
            private static T Identity<T>(T value) => value;
        }
        public sealed class AuthorException : Exception { public AuthorException(string message) : base(message) { } }
        """;
    private static void AuthorStaticConstructorFailure()
{
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                static GameScript() { throw new AuthorStaticCtorException(); }
                public void OnStart(IMapContext context) { context.Log("started"); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            public sealed class AuthorStaticCtorException : System.Exception { }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "faulty"), source);
        Check.Assert(built.Succeeded, "Throwing static constructor failed compilation.");
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("AuthorStaticCtorException", StringComparison.Ordinal) == true
            && result.Report.Logs.Count == 0
            && result.Report.CreatedEntities == 0 && result.Report.RemainingEntities == 0,
            result.Report.ToString());
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
}

    private static void AuthorConstructorFailure()
{
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public GameScript() { throw new AuthorCtorException(); }
                public void OnStart(IMapContext context) { context.Log("started"); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { contextUnused(); }
                private static void contextUnused() { }
            }
            public sealed class AuthorCtorException : System.Exception { }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "faulty"), source);
        Check.Assert(built.Succeeded, "Throwing constructor failed compilation.");
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("AuthorCtorException", StringComparison.Ordinal) == true
            && result.Report.Logs.Count == 0
            && result.Report.CreatedEntities == 0 && result.Report.RemainingEntities == 0,
            result.Report.ToString());
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
}

    private static void AuthorStaticConstructor()
{
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private static int value;
                static GameScript() { value = 41; }
                public void OnStart(IMapContext context) { context.Log("value=" + value); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "package"), source);
        Check.Assert(built.Succeeded, "Author static constructor failed compilation.");
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed, result.Report.Error ?? "Static constructor script did not finish.");
        Check.Assert(result.Report.Logs.SequenceEqual(new[] { "value=41" }), "Static constructor value was not observed.");
        Check.Collected(result);
}

    private static void AuthorConstructor()
{
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private readonly int value;
                public GameScript() { value = 41; }
                public void OnStart(IMapContext context) { context.Log("value=" + value); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "package"), source);
        Check.Assert(built.Succeeded, "Author constructor failed compilation.");
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed, result.Report.Error ?? "Constructor script did not finish.");
        Check.Assert(result.Report.Logs.SequenceEqual(new[] { "value=41" }), "Constructor value was not observed.");
        Check.Collected(result);
}

    private static void SafeLifecycle()
    {
        using var temp = new TempDirectory(); var built = Build(Path.Combine(temp.Path, "package"));
        Check.Assert(built.Succeeded, "Allowed gameplay fixture failed compilation.");
        for (var cycle = 0; cycle < 3; cycle++) RunSafe(built.ManifestPath!);
    }
    private static void UnsupportedEntryShapes()
    {
        using var temp = new TempDirectory();
        void Reject(string directory, string source, string expected)
        {
            var error = Check.Throws<InvalidDataException>(() =>
            {
                var built = Build(Path.Combine(temp.Path, directory), source);
                var details = built.Diagnostics.Length == 0
                    ? "Build returned without an exception. Succeeded=" + built.Succeeded
                    : string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message));
                throw new InvalidOperationException(details);
            });
            Check.Assert(error.Message.Contains(expected, StringComparison.Ordinal), error.Message);
        }

        Reject("generic", """
            using RuneCLR;
            public sealed class GameScript<T> : IMapScript
            {
                public void OnStart(IMapContext context) { }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """, "Entry type 'GameScript' was not found; nested entries are unsupported.");
        Reject("nested", """
            using RuneCLR;
            public sealed class Holder
            {
                public sealed class GameScript : IMapScript
                {
                    public void OnStart(IMapContext context) { }
                    public void OnTick(MapTick tick) { }
                    public void OnStop() { }
                }
            }
            """, "Entry 'GameScript' must be a public, nonabstract, nongeneric, nonnested class.");
        Reject("abstract", """
            using RuneCLR;
            public abstract class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """, "Entry 'GameScript' must be a public, nonabstract, nongeneric, nonnested class.");
        Reject("internal", """
            using RuneCLR;
            sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """, "Entry 'GameScript' must be a public, nonabstract, nongeneric, nonnested class.");
        Reject("inherited", """
            using RuneCLR;
            public class BaseScript : IMapScript
            {
                public void OnStart(IMapContext context) { }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            public sealed class GameScript : BaseScript { }
            """, "Entry 'GameScript' must directly extend System.Object; inherited entry implementations are unsupported.");
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }

    private static void UnsupportedCallbackShapes()
    {
        using var temp = new TempDirectory();
        void Reject(string directory, string source, string expected)
        {
            var error = Check.Throws<InvalidDataException>(() =>
            {
                var built = Build(Path.Combine(temp.Path, directory), source);
                var details = built.Diagnostics.Length == 0
                    ? "Build returned without an exception. Succeeded=" + built.Succeeded
                    : string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message));
                throw new InvalidOperationException(details);
            });
            Check.Assert(error.Message.Contains(expected, StringComparison.Ordinal), error.Message);
        }

        Reject("ctor", """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public GameScript(int value) { }
                public void OnStart(IMapContext context) { }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """, "Entry 'GameScript' needs exactly one public instance parameterless constructor.");
        Reject("overload", """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { }
                public void OnStart(int value) { }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """, "Entry callback 'OnStart' must be one public nongeneric instance method; explicit/inherited/overloaded callbacks are unsupported.");
        Reject("explicit", """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { }
                void IMapScript.OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """, "Entry callback 'OnTick' must be one public nongeneric instance method; explicit/inherited/overloaded callbacks are unsupported.");
        Reject("generic", """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
                public void OnStop<T>() { }
            }
            """, "Entry callback 'OnStop' must be one public nongeneric instance method; explicit/inherited/overloaded callbacks are unsupported.");
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }

    private static void ThrowingFieldInitializers()
    {
        {
            const string source = """
                using RuneCLR;
                public sealed class GameScript : IMapScript
                {
                    private readonly int value = Fail();
                    private static int Fail() => throw new AuthorFieldException();
                    public void OnStart(IMapContext context) { context.Log("started"); }
                    public void OnTick(MapTick tick) { }
                    public void OnStop() { }
                }
                public sealed class AuthorFieldException : System.Exception { }
                """;
            using var temp = new TempDirectory();
            var built = Build(Path.Combine(temp.Path, "faulty"), source);
            Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
            var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
            Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
                && result.Report.Error?.Contains("AuthorFieldException", StringComparison.Ordinal) == true
                && result.Report.Logs.Count == 0
                && result.Report.CreatedEntities == 0 && result.Report.RemainingEntities == 0,
                result.Report.Error ?? result.Report.ToString());
            Check.Collected(result);
            var next = Build(Path.Combine(temp.Path, "next"));
            Check.Assert(next.Succeeded, "Next package failed to compile.");
            RunSafe(next.ManifestPath!);
        }
        {
            const string source = """
                using RuneCLR;
                public sealed class GameScript : IMapScript
                {
                    private static readonly int value = Fail();
                    private readonly int copy = value;
                    private static int Fail() => throw new AuthorStaticFieldException();
                    public void OnStart(IMapContext context) { context.Log("started"); }
                    public void OnTick(MapTick tick) { }
                    public void OnStop() { }
                }
                public sealed class AuthorStaticFieldException : System.Exception { }
                """;
            using var temp = new TempDirectory();
            var built = Build(Path.Combine(temp.Path, "faulty"), source);
            Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
            var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
            Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
                && result.Report.Error?.Contains("TypeInitializationException", StringComparison.Ordinal) == true
                && result.Report.Error.Contains("AuthorStaticFieldException", StringComparison.Ordinal)
                && result.Report.Logs.Count == 0
                && result.Report.CreatedEntities == 0 && result.Report.RemainingEntities == 0,
                result.Report.Error ?? result.Report.ToString());
            Check.Collected(result);
            var next = Build(Path.Combine(temp.Path, "next"));
            Check.Assert(next.Succeeded, "Next package failed to compile.");
            RunSafe(next.ManifestPath!);
        }
        {
            const string source = """
                using RuneCLR;
                public sealed class GameScript : IMapScript
                {
                    private static readonly int value = Fail();
                    private static int Fail() => throw new AuthorStaticFieldException();
                    public void OnStart(IMapContext context) { context.Log("started"); }
                    public void OnTick(MapTick tick) { }
                    public void OnStop() { }
                }
                public sealed class AuthorStaticFieldException : System.Exception { }
                """;
            using var temp = new TempDirectory();
            var built = Build(Path.Combine(temp.Path, "unread"), source);
            Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
            var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
            Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
                && result.Report.Logs.SequenceEqual(new[] { "started" })
                && result.Report.CompletedTicks == 1,
                result.Report.Error ?? result.Report.ToString());
            Check.Collected(result);
        }
    }
    private static void OnStartFailureRecovery()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value)
                {
                    context = value;
                    value.Log("before");
                    value.SpawnEntity("before-start-error");
                    throw new AuthorStartException();
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { context!.Log("stopped"); }
            }
            public sealed class AuthorStartException : System.Exception { }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "faulty"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("AuthorStartException", StringComparison.Ordinal) == true
            && result.Report.CompletedTicks == 0
            && result.Report.Logs.SequenceEqual(new[] { "before", "stopped" })
            && result.Report.CreatedEntities == 1 && result.Report.ReleasedEntities == 1 && result.Report.RemainingEntities == 0,
            result.Report + " logs=[" + string.Join(",", result.Report.Logs) + "]");
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }

    private static void MissingInterfaceRejected()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript
            {
                public void OnStart(IMapContext context) { }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var error = Check.Throws<InvalidDataException>(() =>
        {
            var built = Build(Path.Combine(temp.Path, "missing"), source);
            var details = built.Diagnostics.Length == 0
                ? "Build returned without an exception. Succeeded=" + built.Succeeded
                : string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message));
            throw new InvalidOperationException(details);
        });
        Check.Assert(error.Message.Contains("Entry 'GameScript' must directly implement RuneCLR.IMapScript from '", StringComparison.Ordinal), error.Message);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void OnTickFailureRecovery()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value)
                {
                    context = value;
                    value.Log("started");
                    value.SpawnEntity("alive");
                }
                public void OnTick(MapTick tick)
                {
                    if (tick.Index == 1) throw new AuthorTickException();
                    context!.Log("tick=" + tick.Index);
                }
                public void OnStop() { context!.Log("stopped"); }
            }
            public sealed class AuthorTickException : System.Exception { }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "faulty"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 2 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("AuthorTickException", StringComparison.Ordinal) == true
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.SequenceEqual(new[] { "started", "tick=0", "stopped" })
            && result.Report.CreatedEntities == 1 && result.Report.ReleasedEntities == 1 && result.Report.RemainingEntities == 0,
            (result.Report.Error ?? "") + " logs=[" + string.Join(",", result.Report.Logs) + "] created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }

    private static void OnStopFailureRecovery()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value)
                {
                    context = value;
                    value.Log("started");
                    value.SpawnEntity("alive");
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { throw new AuthorStopException(); }
            }
            public sealed class AuthorStopException : System.Exception { }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "faulty"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.StartsWith("OnStop:", StringComparison.Ordinal) == true
            && result.Report.Error.Contains("AuthorStopException", StringComparison.Ordinal)
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.SequenceEqual(new[] { "started" })
            && result.Report.CreatedEntities == 1 && result.Report.ReleasedEntities == 1 && result.Report.RemainingEntities == 0,
            (result.Report.Error ?? "") + " logs=[" + string.Join(",", result.Report.Logs) + "] created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void RejectDelegateAndAsync()
    {
        const string delegates = """
            using RuneCLR;
            public delegate void AuthorCallback(int value);
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        var delegateError = Check.Throws<InvalidDataException>(() => Validate(Compile(delegates)));
        Check.Assert(delegateError.Message.Contains("Capability profile 'managed-il-gameplay-v1':", StringComparison.Ordinal)
            && delegateError.Message.Contains("Type 'System.MulticastDelegate' is not approved.", StringComparison.Ordinal),
            delegateError.Message);
        const string asyncSource = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public async void OnStart(IMapContext context) { await System.Threading.Tasks.Task.Yield(); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        var asyncError = Check.Throws<InvalidDataException>(() => Validate(Compile(asyncSource)));
        Check.Assert(asyncError.Message.Contains("Type 'System.Runtime.CompilerServices.AsyncStateMachineAttribute' is not approved.", StringComparison.Ordinal), asyncError.Message);
        using var temp = new TempDirectory();
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void ExceptionFilterRecovery()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private static int misses;
                private static int hits;
                public void OnStart(IMapContext context)
                {
                    try { throw new AuthorFilterException("no"); }
                    catch (AuthorFilterException) when (Miss()) { context.Log("wrong"); }
                    catch (AuthorFilterException) when (Hit()) { context.Log("misses=" + misses + ";hits=" + hits); }
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
                private static bool Miss() { misses++; return false; }
                private static bool Hit() { hits++; return true; }
            }
            public sealed class AuthorFilterException : System.Exception
            {
                public AuthorFilterException(string message) : base(message) { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "faulty"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && result.Report.Logs.SequenceEqual(new[] { "misses=1;hits=1" })
            && result.Report.CompletedTicks == 1,
            (result.Report.Error ?? "") + " " + result.Report + " logs=[" + string.Join(",", result.Report.Logs) + "]");
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void CooperativeBudgetDoesNotStopLoop()
    {
        using var temp = new TempDirectory();
        const string loop = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value) { context = value; }
                public void OnTick(MapTick tick)
                {
                    long sum = 0;
                    for (var i = 0; i < 1000; i++) sum += i;
                    context!.Log("sum=" + sum);
                }
                public void OnStop() { }
            }
            """;
        var loopBuilt = Build(Path.Combine(temp.Path, "loop"), loop);
        Check.Assert(loopBuilt.Succeeded, string.Join(" | ", loopBuilt.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var budget = new MapRunOptions { TickCount = 1, OperationBudgetPerCallback = 1 };
        var loopResult = new MapRunner().Run(MapPackage.FromManifest(loopBuilt.ManifestPath!), budget);
        Check.Assert(loopResult.Report.Outcome == MapRunOutcome.Completed
            && loopResult.Report.Logs.SequenceEqual(new[] { "sum=499500" })
            && loopResult.Report.CompletedTicks == 1,
            (loopResult.Report.Error ?? "") + " logs=[" + string.Join(",", loopResult.Report.Logs) + "] " + loopResult.Report);
        Check.Collected(loopResult);
        var loopNext = Build(Path.Combine(temp.Path, "loop-next"));
        Check.Assert(loopNext.Succeeded, "Next package failed to compile.");
        RunSafe(loopNext.ManifestPath!);

        const string logs = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value) { context = value; }
                public void OnTick(MapTick tick)
                {
                    context!.Log("one");
                    context!.Log("two");
                }
                public void OnStop() { }
            }
            """;
        var logBuilt = Build(Path.Combine(temp.Path, "logs"), logs);
        Check.Assert(logBuilt.Succeeded, string.Join(" | ", logBuilt.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var logResult = new MapRunner().Run(MapPackage.FromManifest(logBuilt.ManifestPath!), budget);
        Check.Assert(logResult.Report.Outcome == MapRunOutcome.Failed
            && logResult.Report.Error?.Contains("The cooperative operation budget was exceeded.", StringComparison.Ordinal) == true
            && logResult.Report.CompletedTicks == 0
            && logResult.Report.Logs.SequenceEqual(new[] { "one" }),
            (logResult.Report.Error ?? "") + " logs=[" + string.Join(",", logResult.Report.Logs) + "] " + logResult.Report);
        Check.Collected(logResult);
        var logNext = Build(Path.Combine(temp.Path, "logs-next"));
        Check.Assert(logNext.Succeeded, "Next package failed to compile.");
        RunSafe(logNext.ManifestPath!);
    }
    private static void RejectHostSchedulingApis()
    {
        using var temp = new TempDirectory();
        void Reject(string directory, string call, string member)
        {
            var source = $$"""
                using RuneCLR;
                public sealed class GameScript : IMapScript
                {
                    public void OnStart(IMapContext context) { {{call}} }
                    public void OnTick(MapTick tick) { }
                    public void OnStop() { }
                }
                """;
            var error = Check.Throws<InvalidDataException>(() =>
            {
                var built = Build(Path.Combine(temp.Path, directory), source);
                var details = built.Diagnostics.Length == 0
                    ? "Build returned without an exception. Succeeded=" + built.Succeeded
                    : string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message));
                throw new InvalidOperationException(details);
            });
            Check.Assert(error.Message.Contains("Capability profile 'managed-il-gameplay-v1':", StringComparison.Ordinal)
                && error.Message.Contains(member, StringComparison.Ordinal), error.Message);
        }

        Reject("repeat", "context.Repeat(1, 1);", "Member 'RuneCLR.IMapContext.Repeat' is not approved.");
        Reject("resource", "context.RegisterResource(\"a\");", "Member 'RuneCLR.IMapContext.RegisterResource' is not approved.");
        Reject("posted", "context.Subscribe(1);", "Member 'RuneCLR.IMapContext.Subscribe' is not approved.");
        Reject("work", "context.RequestWork(\"a\");", "Member 'RuneCLR.IMapContext.RequestWork' is not approved.");
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void RejectRemainingHostAccessors()
    {
        using var temp = new TempDirectory();
        void Reject(string directory, string call, string member)
        {
            var source = $$"""
                using RuneCLR;
                public sealed class GameScript : IMapScript
                {
                    public void OnStart(IMapContext context) { {{call}} }
                    public void OnTick(MapTick tick) { }
                    public void OnStop() { }
                }
                """;
            var error = Check.Throws<InvalidDataException>(() =>
            {
                var built = Build(Path.Combine(temp.Path, directory), source);
                var details = built.Diagnostics.Length == 0
                    ? "Build returned without an exception. Succeeded=" + built.Succeeded
                    : string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message));
                throw new InvalidOperationException(details);
            });
            Check.Assert(error.Message.Contains("Capability profile 'managed-il-gameplay-v1':", StringComparison.Ordinal)
                && error.Message.Contains(member, StringComparison.Ordinal), error.Message);
        }

        Reject("schedule", "context.Schedule(1, 1);", "Member 'RuneCLR.IMapContext.Schedule' is not approved.");
        Reject("take-scheduled", "int taken; context.TryTakeScheduled(out taken);", "Member 'RuneCLR.IMapContext.TryTakeScheduled' is not approved.");
        Reject("pending-scheduled", "_ = context.PendingScheduled;", "Member 'RuneCLR.IMapContext.get_PendingScheduled' is not approved.");
        Reject("release-resource", "context.ReleaseResource(\"a\");", "Member 'RuneCLR.IMapContext.ReleaseResource' is not approved.");
        Reject("pending-resources", "_ = context.PendingResources;", "Member 'RuneCLR.IMapContext.get_PendingResources' is not approved.");
        Reject("take-work", "long id; int value; bool ok; context.TryTakeWork(out id, out value, out ok);", "Member 'RuneCLR.IMapContext.TryTakeWork' is not approved.");
        Reject("pending-work", "_ = context.PendingWork;", "Member 'RuneCLR.IMapContext.get_PendingWork' is not approved.");
        Reject("raise-signal", "context.RaiseSignal(1);", "Member 'RuneCLR.IMapContext.RaiseSignal' is not approved.");
        Reject("take-posted", "int postedId; int postedValue; context.TryTakePosted(out postedId, out postedValue);", "Member 'RuneCLR.IMapContext.TryTakePosted' is not approved.");
        Reject("pending-posted", "_ = context.PendingPosted;", "Member 'RuneCLR.IMapContext.get_PendingPosted' is not approved.");
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void RejectSignalSubscription()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.Signal += value => { _ = value; }; }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var error = Check.Throws<InvalidDataException>(() =>
        {
            var built = Build(Path.Combine(temp.Path, "signal"), source);
            var details = built.Diagnostics.Length == 0
                ? "Build returned without an exception. Succeeded=" + built.Succeeded
                : string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message));
            throw new InvalidOperationException(details);
        });
        Check.Assert(error.Message.Contains("Capability profile 'managed-il-gameplay-v1':", StringComparison.Ordinal)
            && error.Message.Contains("Type 'System.Action`1' is not approved.", StringComparison.Ordinal),
            error.Message);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void ApprovedMapId()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.Log(context.MapId); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "map-id"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && result.Report.Logs.SequenceEqual(new[] { "CapabilityGame" })
            && result.Report.CompletedTicks == 1,
            (result.Report.Error ?? "") + " logs=[" + string.Join(",", result.Report.Logs) + "]");
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void AuthorCharge()
    {
        using var temp = new TempDirectory();
        const string charged = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.Charge(1); context.Log("charged"); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        var chargedBuilt = Build(Path.Combine(temp.Path, "charged"), charged);
        Check.Assert(chargedBuilt.Succeeded, string.Join(" | ", chargedBuilt.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var chargedResult = new MapRunner().Run(MapPackage.FromManifest(chargedBuilt.ManifestPath!),
            new MapRunOptions { TickCount = 1, OperationBudgetPerCallback = 2 });
        Check.Assert(chargedResult.Report.Outcome == MapRunOutcome.Completed
            && chargedResult.Report.Logs.SequenceEqual(new[] { "charged" })
            && chargedResult.Report.CompletedTicks == 1,
            (chargedResult.Report.Error ?? "") + " logs=[" + string.Join(",", chargedResult.Report.Logs) + "]");
        Check.Collected(chargedResult);
        var chargedNext = Build(Path.Combine(temp.Path, "charged-next"));
        Check.Assert(chargedNext.Succeeded, "Next package failed to compile.");
        RunSafe(chargedNext.ManifestPath!);

        const string over = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.Charge(2); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        var overBuilt = Build(Path.Combine(temp.Path, "over"), over);
        Check.Assert(overBuilt.Succeeded, string.Join(" | ", overBuilt.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var overResult = new MapRunner().Run(MapPackage.FromManifest(overBuilt.ManifestPath!),
            new MapRunOptions { TickCount = 1, OperationBudgetPerCallback = 1 });
        Check.Assert(overResult.Report.Outcome == MapRunOutcome.Failed
            && overResult.Report.Error?.Contains("The cooperative operation budget was exceeded.", StringComparison.Ordinal) == true
            && overResult.Report.CompletedTicks == 0
            && overResult.Report.Logs.Count == 0,
            (overResult.Report.Error ?? "") + " logs=[" + string.Join(",", overResult.Report.Logs) + "]");
        Check.Collected(overResult);
        var overNext = Build(Path.Combine(temp.Path, "over-next"));
        Check.Assert(overNext.Succeeded, "Next package failed to compile.");
        RunSafe(overNext.ManifestPath!);
    }
    private static void AuthorDestroyEntity()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context)
                {
                    var id = context.SpawnEntity("gone");
                    context.DestroyEntity(id);
                    context.Log("released");
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "destroy"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && result.Report.Logs.SequenceEqual(new[] { "released" })
            && result.Report.CompletedTicks == 1
            && result.Report.CreatedEntities == 1
            && result.Report.ReleasedEntities == 1
            && result.Report.RemainingEntities == 0,
            result.Report + " logs=[" + string.Join(",", result.Report.Logs) + "]");
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void DestroyUnknownEntity()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.DestroyEntity(default); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "unknown"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("The entity does not belong to this session.", StringComparison.Ordinal) == true
            && result.Report.CompletedTicks == 0
            && result.Report.Logs.Count == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            (result.Report.Error ?? "") + " created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void RejectBadEntityNames()
    {
        using var temp = new TempDirectory();
        void Run(string directory, string call, string expected)
        {
            var source = $$"""
                using RuneCLR;
                public sealed class GameScript : IMapScript
                {
                    public void OnStart(IMapContext context) { {{call}} }
                    public void OnTick(MapTick tick) { }
                    public void OnStop() { }
                }
                """;
            var built = Build(Path.Combine(temp.Path, directory), source);
            Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
            var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
            Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
                && result.Report.Error?.Contains(expected, StringComparison.Ordinal) == true
                && result.Report.CompletedTicks == 0
                && result.Report.Logs.Count == 0
                && result.Report.CreatedEntities == 0
                && result.Report.ReleasedEntities == 0
                && result.Report.RemainingEntities == 0,
                (result.Report.Error ?? "") + " created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
            Check.Collected(result);
            var next = Build(Path.Combine(temp.Path, directory + "-next"));
            Check.Assert(next.Succeeded, "Next package failed to compile.");
            RunSafe(next.ManifestPath!);
        }

        Run("blank", "context.SpawnEntity(\"\");", "cannot be an empty string or composed entirely of whitespace");
        Run("overlong", "context.SpawnEntity(new string('a', 129));", "Entity names cannot exceed 128 characters.");
    }
    private static void RejectBadLogs()
    {
        using var temp = new TempDirectory();
        void Run(string directory, string call, string expected)
        {
            var source = $$"""
                using RuneCLR;
                public sealed class GameScript : IMapScript
                {
                    public void OnStart(IMapContext context) { {{call}} }
                    public void OnTick(MapTick tick) { }
                    public void OnStop() { }
                }
                """;
            var built = Build(Path.Combine(temp.Path, directory), source);
            Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
            var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
            Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
                && result.Report.Error?.Contains(expected, StringComparison.Ordinal) == true
                && result.Report.CompletedTicks == 0
                && result.Report.Logs.Count == 0
                && result.Report.CreatedEntities == 0
                && result.Report.ReleasedEntities == 0
                && result.Report.RemainingEntities == 0,
                (result.Report.Error ?? "") + " created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
            Check.Collected(result);
            var next = Build(Path.Combine(temp.Path, directory + "-next"));
            Check.Assert(next.Succeeded, "Next package failed to compile.");
            RunSafe(next.ManifestPath!);
        }

        Run("null-log", "context.Log(null!);", "Value cannot be null");
        Run("overlong-log", "context.Log(new string('a', 2049));", "The session log limit was exceeded.");
    }
    private static void HostCountLimits()
    {
        using var temp = new TempDirectory();
        const string logs = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.Log("one"); context.Log("two"); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        var logBuilt = Build(Path.Combine(temp.Path, "logs"), logs);
        Check.Assert(logBuilt.Succeeded, string.Join(" | ", logBuilt.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var logResult = new MapRunner().Run(MapPackage.FromManifest(logBuilt.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxLogMessages = 1 });
        Check.Assert(logResult.Report.Outcome == MapRunOutcome.Failed
            && logResult.Report.Error?.Contains("The session log limit was exceeded.", StringComparison.Ordinal) == true
            && logResult.Report.Logs.SequenceEqual(new[] { "one" })
            && logResult.Report.CompletedTicks == 0
            && logResult.Report.CreatedEntities == 0
            && logResult.Report.ReleasedEntities == 0
            && logResult.Report.RemainingEntities == 0,
            (logResult.Report.Error ?? "") + " logs=[" + string.Join(",", logResult.Report.Logs) + "] created=" + logResult.Report.CreatedEntities + " released=" + logResult.Report.ReleasedEntities + " remaining=" + logResult.Report.RemainingEntities);
        Check.Collected(logResult);
        var logNext = Build(Path.Combine(temp.Path, "logs-next"));
        Check.Assert(logNext.Succeeded, "Next package failed to compile.");
        RunSafe(logNext.ManifestPath!);

        const string entities = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.SpawnEntity("a"); context.SpawnEntity("b"); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        var entityBuilt = Build(Path.Combine(temp.Path, "entities"), entities);
        Check.Assert(entityBuilt.Succeeded, string.Join(" | ", entityBuilt.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var entityResult = new MapRunner().Run(MapPackage.FromManifest(entityBuilt.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxEntities = 1 });
        Check.Assert(entityResult.Report.Outcome == MapRunOutcome.Failed
            && entityResult.Report.Error?.Contains("The entity limit was exceeded.", StringComparison.Ordinal) == true
            && entityResult.Report.Logs.Count == 0
            && entityResult.Report.CreatedEntities == 1
            && entityResult.Report.ReleasedEntities == 1
            && entityResult.Report.RemainingEntities == 0
            && entityResult.Report.CompletedTicks == 0,
            (entityResult.Report.Error ?? "") + " logs=[" + string.Join(",", entityResult.Report.Logs) + "] created=" + entityResult.Report.CreatedEntities + " released=" + entityResult.Report.ReleasedEntities + " remaining=" + entityResult.Report.RemainingEntities);
        Check.Collected(entityResult);
        var entityNext = Build(Path.Combine(temp.Path, "entities-next"));
        Check.Assert(entityNext.Succeeded, "Next package failed to compile.");
        RunSafe(entityNext.ManifestPath!);
    }
    private static void CaughtHostLimit()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context)
                {
                    try
                    {
                        context.Log("one");
                        context.Log("two");
                    }
                    catch (System.Exception) { }
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "caught"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxLogMessages = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("The session log limit was exceeded.", StringComparison.Ordinal) == true
            && result.Report.Logs.SequenceEqual(new[] { "one" })
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            result.Report + " logs=[" + string.Join(",", result.Report.Logs) + "]");
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void CaughtEntityLimit()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context)
                {
                    try
                    {
                        context.SpawnEntity("a");
                        context.SpawnEntity("b");
                    }
                    catch (System.Exception) { }
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "caught-entity"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxEntities = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("The entity limit was exceeded.", StringComparison.Ordinal) == true
            && result.Report.Logs.Count == 0
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 1
            && result.Report.ReleasedEntities == 1
            && result.Report.RemainingEntities == 0,
            result.Report + " logs=[" + string.Join(",", result.Report.Logs) + "]");
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void OnStopAfterCaughtEntityLimit()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value)
                {
                    context = value;
                    try
                    {
                        context.SpawnEntity("a");
                        context.SpawnEntity("b");
                    }
                    catch (System.Exception) { }
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { context!.Log("stopped"); }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "onstop"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxEntities = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("The entity limit was exceeded.", StringComparison.Ordinal) == true
            && result.Report.Error.Contains("OnStop:", StringComparison.Ordinal)
            && result.Report.Logs.Count == 0
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 1
            && result.Report.ReleasedEntities == 1
            && result.Report.RemainingEntities == 0,
            (result.Report.Error ?? "") + " logs=[" + string.Join(",", result.Report.Logs) + "] " + result.Report);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void EmptyOnStopAfterCaughtEntityLimit()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context)
                {
                    try
                    {
                        context.SpawnEntity("a");
                        context.SpawnEntity("b");
                    }
                    catch (System.Exception) { }
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "empty-onstop"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxEntities = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("The entity limit was exceeded.", StringComparison.Ordinal) == true
            && result.Report.Error.Contains("OnStop:", StringComparison.Ordinal) == false
            && result.Report.Logs.Count == 0
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 1
            && result.Report.ReleasedEntities == 1
            && result.Report.RemainingEntities == 0,
            result.Report.Error ?? "");
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void LatchedLogLimitOnStop()
    {
        using var temp = new TempDirectory();
        const string logging = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value)
                {
                    context = value;
                    try
                    {
                        context.Log("one");
                        context.Log("two");
                    }
                    catch (System.Exception) { }
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { context!.Log("stopped"); }
            }
            """;
        var loggingBuilt = Build(Path.Combine(temp.Path, "logging-stop"), logging);
        Check.Assert(loggingBuilt.Succeeded, string.Join(" | ", loggingBuilt.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var options = new MapRunOptions { TickCount = 1, MaxLogMessages = 1 };
        var loggingResult = new MapRunner().Run(MapPackage.FromManifest(loggingBuilt.ManifestPath!), options);
        Check.Assert(loggingResult.Report.Outcome == MapRunOutcome.Failed
            && loggingResult.Report.Error?.Contains("The session log limit was exceeded.", StringComparison.Ordinal) == true
            && loggingResult.Report.Error?.Contains("OnStop:", StringComparison.Ordinal) == true
            && loggingResult.Report.Logs.SequenceEqual(new[] { "one" })
            && loggingResult.Report.CompletedTicks == 0
            && loggingResult.Report.CreatedEntities == 0
            && loggingResult.Report.ReleasedEntities == 0
            && loggingResult.Report.RemainingEntities == 0,
            (loggingResult.Report.Error ?? "") + " logs=[" + string.Join(",", loggingResult.Report.Logs) + "]");
        Check.Collected(loggingResult);
        var loggingNext = Build(Path.Combine(temp.Path, "logging-next"));
        Check.Assert(loggingNext.Succeeded, "Next package failed to compile.");
        RunSafe(loggingNext.ManifestPath!);

        const string empty = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context)
                {
                    try
                    {
                        context.Log("one");
                        context.Log("two");
                    }
                    catch (System.Exception) { }
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        var emptyBuilt = Build(Path.Combine(temp.Path, "empty-stop"), empty);
        Check.Assert(emptyBuilt.Succeeded, string.Join(" | ", emptyBuilt.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var emptyResult = new MapRunner().Run(MapPackage.FromManifest(emptyBuilt.ManifestPath!), options);
        Check.Assert(emptyResult.Report.Outcome == MapRunOutcome.Failed
            && emptyResult.Report.Error?.Contains("The session log limit was exceeded.", StringComparison.Ordinal) == true
            && emptyResult.Report.Error?.Contains("OnStop:", StringComparison.Ordinal) != true
            && emptyResult.Report.Logs.SequenceEqual(new[] { "one" })
            && emptyResult.Report.CompletedTicks == 0
            && emptyResult.Report.CreatedEntities == 0
            && emptyResult.Report.ReleasedEntities == 0
            && emptyResult.Report.RemainingEntities == 0,
            (emptyResult.Report.Error ?? "") + " logs=[" + string.Join(",", emptyResult.Report.Logs) + "]");
        Check.Collected(emptyResult);
        var emptyNext = Build(Path.Combine(temp.Path, "empty-next"));
        Check.Assert(emptyNext.Succeeded, "Next package failed to compile.");
        RunSafe(emptyNext.ManifestPath!);
    }
    private static void LatchedLimitBlocksSpawnInOnStop()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value)
                {
                    context = value;
                    try
                    {
                        context.SpawnEntity("a");
                        context.SpawnEntity("b");
                    }
                    catch (System.Exception) { }
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { context!.SpawnEntity("c"); }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "spawn-stop"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxEntities = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("The entity limit was exceeded.", StringComparison.Ordinal) == true
            && result.Report.Error?.Contains("OnStop:", StringComparison.Ordinal) == true
            && result.Report.Logs.Count == 0
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 1
            && result.Report.ReleasedEntities == 1
            && result.Report.RemainingEntities == 0,
            result.Report + " logs=[" + string.Join(",", result.Report.Logs) + "]");
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void LatchedLogLimitBlocksSpawnInOnStop()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value)
                {
                    context = value;
                    try
                    {
                        context.Log("one");
                        context.Log("two");
                    }
                    catch (System.Exception) { }
                }
                public void OnTick(MapTick tick) { }
                public void OnStop() { context!.SpawnEntity("c"); }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "log-spawn-stop"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxLogMessages = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("The session log limit was exceeded.", StringComparison.Ordinal) == true
            && result.Report.Error?.Contains("OnStop:", StringComparison.Ordinal) == true
            && result.Report.Error?.Contains("The entity limit was exceeded.", StringComparison.Ordinal) != true
            && result.Report.Logs.SequenceEqual(new[] { "one" })
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            result.Report + " logs=[" + string.Join(",", result.Report.Logs) + "]");
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void LatchedLogLimitAllowsMapIdInOnStop()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value)
                {
                    context = value;
                    try
                    {
                        context.Log("one");
                        context.Log("two");
                    }
                    catch (System.Exception) { }
                }
                public void OnTick(MapTick tick) { }
                public void OnStop()
                {
                    if (context!.MapId != "CapabilityGame") context.Log("bad-id");
                }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "map-id-stop"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxLogMessages = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && result.Report.Error?.Contains("The session log limit was exceeded.", StringComparison.Ordinal) == true
            && result.Report.Error?.Contains("OnStop:", StringComparison.Ordinal) != true
            && result.Report.Logs.SequenceEqual(new[] { "one" })
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            (result.Report.Error ?? "") + " logs=[" + string.Join(",", result.Report.Logs) + "] onStop=" + (result.Report.Error?.Contains("OnStop:", StringComparison.Ordinal) == true));
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void CaughtLogLimitSkipsOnTick()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value)
                {
                    context = value;
                    try
                    {
                        context.Log("one");
                        context.Log("two");
                    }
                    catch (System.Exception) { }
                }
                public void OnTick(MapTick tick) { context!.Log("ticked"); }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "skip-tick"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxLogMessages = 1 });
        var error = result.Report.Error ?? "";
        const string limit = "The session log limit was exceeded.";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && error.Contains(limit, StringComparison.Ordinal)
            && error.IndexOf(limit, StringComparison.Ordinal) == error.LastIndexOf(limit, StringComparison.Ordinal)
            && !error.Contains("OnStop:", StringComparison.Ordinal)
            && result.Report.Logs.SequenceEqual(new[] { "one" })
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            error + " logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks + " onStop=" + error.Contains("OnStop:", StringComparison.Ordinal));
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void CaughtLogLimitSkipsNextTick()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value) { context = value; }
                public void OnTick(MapTick tick)
                {
                    if (tick.Index == 0)
                    {
                        try
                        {
                            context!.Log("one");
                            context.Log("two");
                        }
                        catch (System.Exception) { }
                    }
                    else context!.Log("later");
                }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "skip-next"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 2, MaxLogMessages = 1 });
        var error = result.Report.Error ?? "";
        const string limit = "The session log limit was exceeded.";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && error.Contains(limit, StringComparison.Ordinal)
            && error.IndexOf(limit, StringComparison.Ordinal) == error.LastIndexOf(limit, StringComparison.Ordinal)
            && !error.Contains("OnStop:", StringComparison.Ordinal)
            && result.Report.Logs.SequenceEqual(new[] { "one" })
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            error + " logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks + " onStop=" + error.Contains("OnStop:", StringComparison.Ordinal) + " later=" + result.Report.Logs.Contains("later"));
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void AuthorTickThenLatchedLogLimit()
    {
        const string source = """
            using RuneCLR;
            public sealed class AuthorTickException : System.Exception
            {
                public AuthorTickException() : base("author-tick") { }
            }
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext value) { context = value; }
                public void OnTick(MapTick tick)
                {
                    try
                    {
                        context!.Log("one");
                        context.Log("two");
                    }
                    catch (System.Exception) { }
                    throw new AuthorTickException();
                }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "author-then-limit"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, MaxLogMessages = 1 });
        var error = result.Report.Error ?? "";
        const string author = "AuthorTickException: author-tick";
        const string limit = "RuneCLR.Runtime.MapLimitException: The session log limit was exceeded.";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && error.Contains(author + "; " + limit, StringComparison.Ordinal)
            && !error.Contains("OnStop:", StringComparison.Ordinal)
            && result.Report.Logs.SequenceEqual(new[] { "one" })
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            error + " logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void NonPositiveCharge()
    {
        using var temp = new TempDirectory();
        foreach (var (name, count) in new (string, int)[] { ("zero", 0), ("negative", -1) })
        {
            var source = $$"""
                using RuneCLR;
                public sealed class GameScript : IMapScript
                {
                    private IMapContext? context;
                    public void OnStart(IMapContext context)
                    {
                        this.context = context;
                        context.Charge({{count}});
                        context.Log("after");
                    }
                    public void OnTick(MapTick tick) { context!.Log("ticked"); }
                    public void OnStop() { }
                }
                """;
            var built = Build(Path.Combine(temp.Path, name), source);
            Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
            var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
                new MapRunOptions { TickCount = 1 });
            var error = result.Report.Error ?? "";
            var prefix = "System.ArgumentOutOfRangeException: operations ('" + count + "') must be a non-negative and non-zero value. (Parameter 'operations')";
            var detail = "Actual value was " + count + ".";
            Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
                && (error == prefix + "\n" + detail || error == prefix + "\r\n" + detail)
                && !result.Report.Logs.Contains("after")
                && !result.Report.Logs.Contains("ticked")
                && result.Report.CompletedTicks == 0
                && !error.Contains("OnStop:", StringComparison.Ordinal)
                && result.Report.CreatedEntities == 0
                && result.Report.ReleasedEntities == 0
                && result.Report.RemainingEntities == 0,
                error + " logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks);
            Check.Collected(result);
            var next = Build(Path.Combine(temp.Path, name + "-next"));
            Check.Assert(next.Succeeded, "Next package failed to compile.");
            RunSafe(next.ManifestPath!);
        }
    }
    private static void ChargeMaxValueExceedsBudget()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext context)
                {
                    this.context = context;
                    context.Charge(int.MaxValue);
                }
                public void OnTick(MapTick tick) { context!.Log("ticked"); }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "max"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && error.Contains("The cooperative operation budget was exceeded.", StringComparison.Ordinal)
            && error.Contains("RuneCLR.Runtime.MapLimitException", StringComparison.Ordinal)
            && !error.Contains("ArgumentOutOfRangeException", StringComparison.Ordinal)
            && !error.Contains("OnStop:", StringComparison.Ordinal)
            && !result.Report.Logs.Contains("ticked")
            && result.Report.CompletedTicks == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            error + " logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void CallbackBudgetRefills()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext context)
                {
                    this.context = context;
                    context.Charge(1);
                }
                public void OnTick(MapTick tick) { context!.Charge(1); }
                public void OnStop() { context!.Charge(1); }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "refill"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, OperationBudgetPerCallback = 1 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.Count == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void RefilledBudgetRejectsOverspend()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext context)
                {
                    this.context = context;
                    context.Charge(1);
                }
                public void OnTick(MapTick tick) { context!.Charge(2); }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "overspend"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 1, OperationBudgetPerCallback = 1 });
        var error = result.Report.Error ?? "";
        const string limit = "The cooperative operation budget was exceeded.";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && error.Contains(limit, StringComparison.Ordinal)
            && error.Contains("RuneCLR.Runtime.MapLimitException", StringComparison.Ordinal)
            && !error.Contains("OnStop:", StringComparison.Ordinal)
            && !error.Contains("ArgumentOutOfRangeException", StringComparison.Ordinal)
            && error.IndexOf(limit, StringComparison.Ordinal) == error.LastIndexOf(limit, StringComparison.Ordinal)
            && result.Report.CompletedTicks == 0
            && result.Report.Logs.Count == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void HostTickIndexAndDuration()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext context) { this.context = context; }
                public void OnTick(MapTick tick) { context!.Log(tick.Index + ":" + tick.Delta.Ticks); }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "ticks"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 2, TickDuration = TimeSpan.FromMilliseconds(50) });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 2
            && result.Report.Logs.SequenceEqual(new[] { "0:500000", "1:500000" })
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void TickCountZeroSkipsOnTick()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext context)
                {
                    this.context = context;
                    context.Log("start");
                }
                public void OnTick(MapTick tick) { context!.Log("ticked"); }
                public void OnStop() { context!.Log("stop"); }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "zero-ticks"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!),
            new MapRunOptions { TickCount = 0 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 0
            && result.Report.Logs.SequenceEqual(new[] { "start", "stop" })
            && !result.Report.Logs.Contains("ticked")
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void NegativeTickCountRejected()
    {
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "negative"));
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        Exception? caught = null;
        try
        {
            new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = -1 });
        }
        catch (Exception exception)
        {
            caught = exception;
        }
        var range = caught as ArgumentOutOfRangeException;
        const string prefix = "TickCount ('-1') must be a non-negative value. (Parameter 'TickCount')";
        const string detail = "Actual value was -1.";
        Check.Assert(range is not null
            && range.ParamName == "TickCount"
            && (range.Message == prefix + "\n" + detail || range.Message == prefix + "\r\n" + detail),
            (caught?.GetType().FullName ?? "none") + " param=" + (range?.ParamName ?? "") + " message=[" + (caught?.Message ?? "") + "]");
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void ZeroTickDurationRejected()
    {
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "zero-duration"));
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        Exception? caught = null;
        try
        {
            new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickDuration = TimeSpan.Zero });
        }
        catch (Exception exception)
        {
            caught = exception;
        }
        var range = caught as ArgumentOutOfRangeException;
        const string prefix = "TickDuration ('00:00:00') must be greater than '00:00:00'. (Parameter 'TickDuration')";
        const string detail = "Actual value was 00:00:00.";
        Check.Assert(range is not null
            && range.ParamName == "TickDuration"
            && (range.Message == prefix + "\n" + detail || range.Message == prefix + "\r\n" + detail),
            (caught?.GetType().FullName ?? "none") + " param=" + (range?.ParamName ?? "") + " message=[" + (caught?.Message ?? "") + "]");
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void NegativeTickDurationRejected()
    {
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "negative-duration"));
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        Exception? caught = null;
        try
        {
            new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickDuration = TimeSpan.FromTicks(-1) });
        }
        catch (Exception exception)
        {
            caught = exception;
        }
        var range = caught as ArgumentOutOfRangeException;
        const string prefix = "TickDuration ('-00:00:00.0000001') must be greater than '00:00:00'. (Parameter 'TickDuration')";
        const string detail = "Actual value was -00:00:00.0000001.";
        Check.Assert(range is not null
            && range.ParamName == "TickDuration"
            && (range.Message == prefix + "\n" + detail || range.Message == prefix + "\r\n" + detail),
            (caught?.GetType().FullName ?? "none") + " param=" + (range?.ParamName ?? "") + " message=[" + (caught?.Message ?? "") + "]");
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void DefaultRunOptions()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext context) { this.context = context; }
                public void OnTick(MapTick tick) { context!.Log(tick.Index + ":" + tick.Delta.Ticks); }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "defaults"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions());
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 3
            && result.Report.Logs.SequenceEqual(new[] { "0:500000", "1:500000", "2:500000" })
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void EntitySurvivesUntilDestroy()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                private EntityId id;
                public void OnStart(IMapContext context)
                {
                    this.context = context;
                    id = context.SpawnEntity("a");
                    context.Log("made");
                }
                public void OnTick(MapTick tick)
                {
                    context!.Log("tick" + tick.Index);
                    context.DestroyEntity(id);
                }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "entity"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 2 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && error.Contains("The entity does not belong to this session.", StringComparison.Ordinal)
            && !error.Contains("OnStop:", StringComparison.Ordinal)
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.SequenceEqual(new[] { "made", "tick0", "tick1" })
            && result.Report.CreatedEntities == 1
            && result.Report.ReleasedEntities == 1
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks + " created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void SessionReleasesLiveEntity()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                public void OnStart(IMapContext context)
                {
                    this.context = context;
                    context.SpawnEntity("a");
                    context.Log("made");
                }
                public void OnTick(MapTick tick) { context!.Log("tick"); }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "live"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.SequenceEqual(new[] { "made", "tick" })
            && result.Report.CreatedEntities == 1
            && result.Report.ReleasedEntities == 1
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks + " created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void CaughtSecondDestroy()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                private EntityId first;
                private EntityId second;
                public void OnStart(IMapContext context)
                {
                    this.context = context;
                    first = context.SpawnEntity("a");
                    second = context.SpawnEntity("b");
                    context.Log("made");
                }
                public void OnTick(MapTick tick)
                {
                    context!.Log("tick");
                    try
                    {
                        context.DestroyEntity(first);
                        context.DestroyEntity(first);
                    }
                    catch (System.Exception)
                    {
                        context.Log("gone");
                    }
                    context.DestroyEntity(second);
                    context.Log("kept");
                }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "caught-destroy"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.SequenceEqual(new[] { "made", "tick", "gone", "kept" })
            && result.Report.CreatedEntities == 2
            && result.Report.ReleasedEntities == 2
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks + " created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void PartialDestroyReleasesSurvivor()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                private EntityId first;
                public void OnStart(IMapContext context)
                {
                    this.context = context;
                    first = context.SpawnEntity("a");
                    context.SpawnEntity("b");
                    context.Log("made");
                }
                public void OnTick(MapTick tick)
                {
                    context!.DestroyEntity(first);
                    context.Log("tick");
                }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "partial"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.SequenceEqual(new[] { "made", "tick" })
            && result.Report.CreatedEntities == 2
            && result.Report.ReleasedEntities == 2
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks + " created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void OnStopDestroysLiveEntity()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                private EntityId id;
                public void OnStart(IMapContext context)
                {
                    this.context = context;
                    id = context.SpawnEntity("a");
                    context.Log("made");
                }
                public void OnTick(MapTick tick) { context!.Log("tick"); }
                public void OnStop()
                {
                    context!.DestroyEntity(id);
                    context.Log("stopped");
                }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "onstop"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.SequenceEqual(new[] { "made", "tick", "stopped" })
            && result.Report.CreatedEntities == 1
            && result.Report.ReleasedEntities == 1
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks + " created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void SecondDestroyInOnStop()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                private IMapContext? context;
                private EntityId id;
                public void OnStart(IMapContext context)
                {
                    this.context = context;
                    id = context.SpawnEntity("a");
                    context.Log("made");
                }
                public void OnTick(MapTick tick)
                {
                    context!.DestroyEntity(id);
                    context.Log("tick");
                }
                public void OnStop()
                {
                    context!.DestroyEntity(id);
                    context.Log("stopped");
                }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "second-stop"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && error.Contains("OnStop:", StringComparison.Ordinal)
            && error.Contains("The entity does not belong to this session.", StringComparison.Ordinal)
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.SequenceEqual(new[] { "made", "tick" })
            && !result.Report.Logs.Contains("stopped")
            && result.Report.CreatedEntities == 1
            && result.Report.ReleasedEntities == 1
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks + " created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void EmptyLogStringStored()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.Log(""); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "empty-log"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.Count == 1
            && result.Report.Logs[0] == ""
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join(",", result.Report.Logs) + "] count=" + result.Report.Logs.Count + " ticks=" + result.Report.CompletedTicks);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void WhitespaceLogStored()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.Log(" "); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "space-log"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.Count == 1
            && result.Report.Logs[0] == " "
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join("|", result.Report.Logs) + "] count=" + result.Report.Logs.Count + " ticks=" + result.Report.CompletedTicks);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void WhitespaceEntityNameRejected()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.SpawnEntity(" "); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "space-name"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        var error = result.Report.Error ?? "";
        Check.Assert(result.Report.Outcome == MapRunOutcome.Failed
            && error.Contains("cannot be an empty string or composed entirely of whitespace", StringComparison.Ordinal)
            && result.Report.CompletedTicks == 0
            && result.Report.Logs.Count == 0
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] logs=[" + string.Join("|", result.Report.Logs) + "] ticks=" + result.Report.CompletedTicks + " created=" + result.Report.CreatedEntities + " released=" + result.Report.ReleasedEntities + " remaining=" + result.Report.RemainingEntities);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void ExactLogLimitStored()
    {
        const string source = """
            using RuneCLR;
            public sealed class GameScript : IMapScript
            {
                public void OnStart(IMapContext context) { context.Log(new string('a', 2048)); }
                public void OnTick(MapTick tick) { }
                public void OnStop() { }
            }
            """;
        using var temp = new TempDirectory();
        var built = Build(Path.Combine(temp.Path, "exact-log"), source);
        Check.Assert(built.Succeeded, string.Join(" | ", built.Diagnostics.Select(item => item.Code + ": " + item.Message)));
        var result = new MapRunner().Run(MapPackage.FromManifest(built.ManifestPath!), new MapRunOptions { TickCount = 1 });
        var error = result.Report.Error ?? "";
        var length = result.Report.Logs.Count == 0 ? 0 : result.Report.Logs[0].Length;
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed
            && error.Length == 0
            && result.Report.CompletedTicks == 1
            && result.Report.Logs.Count == 1
            && length == 2048
            && result.Report.CreatedEntities == 0
            && result.Report.ReleasedEntities == 0
            && result.Report.RemainingEntities == 0,
            "outcome=" + result.Report.Outcome + " error=[" + error + "] count=" + result.Report.Logs.Count + " length=" + length + " ticks=" + result.Report.CompletedTicks);
        Check.Collected(result);
        var next = Build(Path.Combine(temp.Path, "next"));
        Check.Assert(next.Succeeded, "Next package failed to compile.");
        RunSafe(next.ManifestPath!);
    }
    private static void RunSafe(string manifestPath)
    {
        var result = new MapRunner().Run(MapPackage.FromManifest(manifestPath), new MapRunOptions { TickCount = 1 });
        Check.Assert(result.Report.Outcome == MapRunOutcome.Completed, result.Report.Error ?? "Allowed gameplay did not finish.");
        Check.Assert(result.Report.Logs.SequenceEqual(new[] { "starts=1;sum=7", "handled", "stopped" }),
            "Allowed gameplay state or exception handling changed.");
        Check.Assert(result.Report.CreatedEntities == 1 && result.Report.ReleasedEntities == 1 && result.Report.RemainingEntities == 0,
            "Allowed gameplay leaked host entities."); Check.Collected(result);
    }
}
