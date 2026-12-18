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
            var policy = new DenyAccess(basePolicy, ApiOperation.Invoke, "ReflectionPolicy.Author.DispatchChild", "Read");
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
}
