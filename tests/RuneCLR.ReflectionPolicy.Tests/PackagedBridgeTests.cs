using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using ReflectionPolicy.CompiledLibrary;
using RuneCLR.Packages;

internal static partial class ReflectionPolicyTests
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ExercisePackagedBridge(bool guard, bool jit = false)
    {
        var create = typeof(AssemblyLoadContext).GetMethod("RuneCLR_CreateInterpreterRequired", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, Func<AssemblyLoadContext, AssemblyName, Assembly?>, AssemblyLoadContext>>();
        static Assembly? Resolve(AssemblyLoadContext context, AssemblyName name) =>
            name.Name == typeof(ReflectionLibrary).Assembly.GetName().Name ? typeof(ReflectionLibrary).Assembly : null;
        var context = jit ? RequiredAuthorReflection.TryCreateProtectedJit("protected-jit", Resolve)
            ?? throw new InvalidOperationException("Missing protected JIT V1.") : create("packaged-bridge-author", Resolve);
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "author", "ReflectionPolicy.Author.dll");
            var bytes = File.ReadAllBytes(path);
            var basePolicy = GameplayCapabilityPolicy.CreateApiPolicy([AssemblyName.GetAssemblyName(path).FullName!], Contract);
            var policy = new PropertyOwnershipPolicy(
                new DenyAccess(basePolicy, ApiOperation.Invoke, "ReflectionPolicy.Author.DispatchChild", "Read"));
            if (jit)
            {
                using var stream = new MemoryStream(bytes, writable: false);
                Expect<InvalidOperationException>(() => context.LoadFromStream(stream));
                Assert(!context.Assemblies.Any(), "Pre-attachment load reached the author context.");
                var ordinary = new AssemblyLoadContext("ordinary-control", isCollectible: true);
                try { Expect<InvalidOperationException>(() => RequiredAuthorReflection.TryAttach(ordinary, policy)); }
                finally { ordinary.Unload(); }
            }
            using var attachment = RequiredAuthorReflection.TryAttach(context, policy)
                ?? throw new InvalidOperationException("The packaged bridge requires an explicit origin-scan configuration.");
            Assert(attachment.IsProtectedJit == jit, "Unexpected attachment mode.");
            if (guard) Assert(attachment.TryEnableEnvironmentGuard(), "Required environment guard V1 unavailable.");
            var assembly = attachment.LoadOwnedImage(bytes);
            ExercisePropertyOwnership(assembly, bytes, policy, create, Resolve);
            ExerciseCollectionConstruction(assembly, bytes, policy, create, Resolve);
            if (guard)
            {
                Assert(!attachment.TryEnableEnvironmentGuard(), "Late enablement must fail.");
                var export = assembly.GetType("ReflectionPolicy.Author.EnvironmentEntry")!
                    .GetMethod("Export")!.CreateDelegate<Func<Func<string, string?>>>();
                var read = export();
                var environment = assembly.GetType("ReflectionPolicy.Author.EnvironmentEntry")!;
                foreach (var method in new[] { "DirectVariable", "DirectMachine" })
                {
                    var direct = environment.GetMethod(method)!.CreateDelegate<Func<string?>>();
                    Expect<UnauthorizedAccessException>(() => direct());
                }
                Expect<UnauthorizedAccessException>(() => read(null!));
                Expect<ArgumentNullException>(() => Environment.GetEnvironmentVariable(null!));
                Pass("guarded delegate throws before validation, trusted caller retains normal argument checks");
            }
            var entry = assembly.GetType("ReflectionPolicy.Author.DispatchEntry")!;
            int Count() => (int)entry.GetField("Runs")!.GetValue(null)!;
            Func<int> Bind(string name) => entry.GetMethod(name)!.CreateDelegate<Func<int>>();
            var property = Bind("Property");
            Assert(property() == 2 && Count() == 1, "An approved getter did not execute.");
            Pass("packaged bridge checks the actual getter and lets it return");
            foreach (var name in new[] { "Virtual", "LibraryVirtual", "SharedVirtual" })
            {
                var call = Bind(name);
                var error = Expect<InvalidOperationException>(() => call());
                Assert(error.Message.StartsWith("Reflection access:", StringComparison.Ordinal) && Count() == 1,
                    "The denied override executed or failed outside target policy.");
                Pass("packaged bridge rejects the actual override before its body: " + name);
            }

            var libraryCall = Bind("LibraryVirtual");
            static bool Refused(Func<int> call)
            {
                try { _ = call(); return false; }
                catch (InvalidOperationException error)
                {
                    return error.Message.StartsWith("Reflection access:", StringComparison.Ordinal);
                }
            }
            var task = Task.Run(() => Refused(libraryCall));
            Assert(task.Wait(TimeSpan.FromSeconds(5)) && task.Result && Count() == 1,
                "The denied target executed through a task.");
            bool threadRefused = false;
            var thread = new Thread(() => threadRefused = Refused(libraryCall)) { IsBackground = true };
            thread.Start();
            Assert(thread.Join(TimeSpan.FromSeconds(5)) && threadRefused && Count() == 1,
                "The denied target executed through a thread.");
            Pass("packaged bridge checks author origins on task and thread callbacks");

            using var ready = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var pending = Task.Run(() =>
            {
                ready.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) return false;
                try { _ = property(); return false; }
                catch (InvalidOperationException e) { return e.Message.Contains("retired", StringComparison.Ordinal); }
            });
            Assert(ready.Wait(TimeSpan.FromSeconds(10)), "Worker failed to reach retirement barrier.");
            attachment.Dispose();
            resume.Set();
            Assert(pending.Wait(TimeSpan.FromSeconds(10)) && pending.Result && !attachment.IsProtectedJit,
                "A late worker or attachment retained policy access.");
            Expect<ObjectDisposedException>(() => attachment.LoadOwnedImage(bytes));
            Expect<InvalidOperationException>(() => property());
            Assert(Count() == 1, "A retired policy let the callback execute.");
            Pass("packaged bridge rejects loading and author reflection after retirement");
            return new WeakReference(context);
        }
        finally { context.Unload(); }
    }

    private static void ExercisePropertyOwnership(Assembly assembly, byte[] bytes, PropertyOwnershipPolicy policy,
        Func<string, Func<AssemblyLoadContext, AssemblyName, Assembly?>, AssemblyLoadContext> create,
        Func<AssemblyLoadContext, AssemblyName, Assembly?> resolve)
    {
        var entry = assembly.GetType("ReflectionPolicy.Author.PropertyOwnershipEntry", throwOnError: true)!;
        T Bind<T>(string name) where T : Delegate => entry.GetMethod(name)!.CreateDelegate<T>();
        var receiver = Bind<Func<object>>("Create")();
        var read = Bind<Func<object, int>>("Read");
        Bind<Action<object, int>>("Write")(receiver, 23);
        Assert(read(receiver) == 23 && policy.OwnedAccesses == 2, "Expected two verified public property accesses.");
        var writePrivate = Bind<Action<object>>("WritePrivate");
        var call = Bind<Func<object, int>>("CallOrdinary");
        for (var i = 0; i < 3; i++)
        {
            writePrivate(receiver);
            Assert(call(receiver) == 23 && read(receiver) == 23, "Owned invocation failed after warm-up.");
        }
        Assert(policy.OwnedAccesses == 4 && policy.PublicProperties == 2,
            "Only stable exact members may reuse authorization. The property-only fact must stay narrow.");

        var second = create("second-property-owner", resolve);
        try
        {
            using var attachment = RequiredAuthorReflection.TryAttach(second, policy)
                ?? throw new InvalidOperationException("Second guard unavailable.");
            var separate = attachment.LoadOwnedImage(bytes);
            var foreign = separate.GetType(entry.FullName!, true)!.GetMethod("Create")!.CreateDelegate<Func<object>>()();
            var error = Expect<InvalidOperationException>(() => read(foreign));
            Assert(error.Message.Contains("another author context", StringComparison.Ordinal),
                "The other attached author domain must be distinguished from a shared provider.");
        }
        finally { second.Unload(); }

        var other = new AssemblyLoadContext("other-property-owner", isCollectible: true);
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var sameImage = other.LoadFromStream(stream);
            var otherReceiver = sameImage.GetType(entry.FullName!, throwOnError: true)!
                .GetMethod("Create")!.CreateDelegate<Func<object>>()();
            Expect<InvalidOperationException>(() => read(otherReceiver));
            Assert(policy.OwnedAccesses == 4 && policy.UnownedAccesses == 1,
                "The same image in a framework context must not gain author access.");
        }
        finally { other.Unload(); }
        Pass("owned members reuse successful checks and exclude other author and framework contexts");
    }

    private static void ExerciseCollectionConstruction(Assembly assembly, byte[] bytes, PropertyOwnershipPolicy policy,
        Func<string, Func<AssemblyLoadContext, AssemblyName, Assembly?>, AssemblyLoadContext> create,
        Func<AssemblyLoadContext, AssemblyName, Assembly?> resolve)
    {
        var entry = assembly.GetType("ReflectionPolicy.Author.CollectionEntry", true)!;
        var ownType = entry.GetMethod("ItemType")!.CreateDelegate<Func<Type>>()();
        var list = entry.GetMethod("NewList")!.CreateDelegate<Func<Type, object>>();
        var dictionary = entry.GetMethod("NewDictionary")!.CreateDelegate<Func<Type, object>>();
        Assert(list(ownType).GetType().GetGenericArguments()[0] == ownType, "List lost its author type.");
        Assert(dictionary(ownType).GetType().GetGenericArguments()[1] == ownType, "Dictionary lost its author type.");
        var nested = typeof(List<>).MakeGenericType(ownType);
        Assert(list(nested).GetType().GetGenericArguments()[0] == nested, "Nested List lost its type.");
        var mixed = typeof(Dictionary<,>).MakeGenericType(typeof(string), ownType);
        _ = list(mixed);
        Assert(policy.CollectionConstructions == 4, "Expected four verified collection constructions.");
        Expect<InvalidOperationException>(() => entry.GetMethod("NewCapacity")!.CreateDelegate<Func<object>>()());
        var frameworkPrivate = typeof(object).Assembly.GetType("System.RuntimeType", throwOnError: true)!;
        Expect<InvalidOperationException>(() => list(frameworkPrivate));
        var ordinary = new AssemblyLoadContext("collection-framework-control", isCollectible: true);
        try
        {
            using var stream = new MemoryStream(bytes, false);
            var foreign = ordinary.LoadFromStream(stream).GetType(ownType.FullName!, true)!;
            Expect<InvalidOperationException>(() => list(foreign));
        }
        finally { ordinary.Unload(); }
        var other = create("collection-other-author", resolve);
        try
        {
            using var attached = RequiredAuthorReflection.TryAttach(other, policy)
                ?? throw new InvalidOperationException("Missing collection peer guard.");
            var foreign = attached.LoadOwnedImage(bytes).GetType(ownType.FullName!, true)!;
            Expect<InvalidOperationException>(() => dictionary(foreign));
        }
        finally { other.Unload(); }
        Assert(policy.CollectionConstructions == 4, "A foreign or unproved construction acquired evidence.");
        Pass("closed collections accept local data and reject foreign and unproved constructors");
    }
    private sealed class PropertyOwnershipPolicy(IApiAccessPolicy inner) : IStableAuthorReflectionPolicy
    {
        public bool EnableAuthorReflectionCache => true;
        internal int CollectionConstructions { get; private set; }
        internal int OwnedAccesses { get; private set; }
        internal int PublicProperties { get; private set; }
        internal int UnownedAccesses { get; private set; }

        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation)
        {
            if (operation == ApiOperation.Construct && target.TypeName is
                ("System.Collections.Generic.List`1" or "System.Collections.Generic.Dictionary`2") &&
                target.RuntimeMember is { DeclaringTypeIsVisible: false })
            {
                if (!target.IsAuthorDataCollectionConstruction)
                    return ApiDecision.Deny("Collection construction requires verified local arguments.");
                CollectionConstructions++;
                return ApiDecision.Allow;
            }
            if (target.TypeName == "ReflectionPolicy.Author.OwnedPropertyDto")
            {
                if (operation != ApiOperation.Invoke) return ApiDecision.Allow;
                if (!target.IsAuthorOwnedAccess)
                {
                    UnownedAccesses++;
                    return ApiDecision.Deny("The test requires an author-owned member and receiver.");
                }
                if (target.IsSessionOwnedPropertyAccess) PublicProperties++;
                OwnedAccesses++;
                return ApiDecision.Allow;
            }
            return inner.Evaluate(target, operation);
        }
    }
}
