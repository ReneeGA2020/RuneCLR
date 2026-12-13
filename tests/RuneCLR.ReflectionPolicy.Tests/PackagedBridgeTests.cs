using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using ReflectionPolicy.CompiledLibrary;
using RuneCLR.Packages;

internal static partial class ReflectionPolicyTests
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ExercisePackagedBridge(bool guard)
    {
        var create = typeof(AssemblyLoadContext).GetMethod("RuneCLR_CreateInterpreterRequired", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, Func<AssemblyLoadContext, AssemblyName, Assembly?>, AssemblyLoadContext>>();
        var context = create("packaged-bridge-author", (_, name) => name.Name == typeof(ReflectionLibrary).Assembly.GetName().Name
            ? typeof(ReflectionLibrary).Assembly : null);
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "author", "ReflectionPolicy.Author.dll");
            var bytes = File.ReadAllBytes(path);
            var basePolicy = GameplayCapabilityPolicy.CreateApiPolicy([AssemblyName.GetAssemblyName(path).FullName!], Contract);
            var policy = new DenyAccess(basePolicy, ApiOperation.Invoke, "ReflectionPolicy.Author.DispatchChild", "Read");
            using var attachment = RequiredAuthorReflection.TryAttach(context, policy)
                ?? throw new InvalidOperationException("The packaged bridge requires an explicit origin-scan configuration.");
            if (guard) Assert(attachment.TryEnableEnvironmentGuard(), "Required environment guard V1 unavailable.");
            var assembly = attachment.LoadOwnedImage(bytes);
            if (guard)
            {
                Assert(!attachment.TryEnableEnvironmentGuard(), "Late enablement must fail.");
                var export = assembly.GetType("ReflectionPolicy.Author.EnvironmentEntry")!
                    .GetMethod("Export")!.CreateDelegate<Func<Func<string, string?>>>();
                var read = export();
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
            foreach (var name in new[] { "Virtual", "LibraryVirtual" })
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

            attachment.Dispose();
            Expect<ObjectDisposedException>(() => attachment.LoadOwnedImage(bytes));
            Expect<InvalidOperationException>(() => property());
            Assert(Count() == 1, "A retired policy let the callback execute.");
            Pass("packaged bridge rejects loading and author reflection after retirement");
            return new WeakReference(context);
        }
        finally { context.Unload(); }
    }
}
