using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Loader;
using System.Text.Json;
using RuneCLR.Experiments;
using SelectionUGC.Refusal;

static class Probe
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool WarmIsa() => Sse2.IsSupported;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool ColdIsa() => Sse2.IsSupported;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool AuthorIsa() => Sse2.IsSupported;

    static int Main(string[] args)
    {
        try
        {
            Run(args[0], args[1]);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Run(string lane, string expectedCoreClr)
    {
        bool warm = WarmIsa();
        AssemblyLoadContext? context = null;
        MethodInfo? author = null;
        if (lane == "late-filter")
        {
            // EEConfig has already opted out. Only the lazily loaded interpreter
            // sees this selector, making an unwanted dispatch observable.
            Environment.SetEnvironmentVariable("DOTNET_Interpreter", "Probe:ColdIsa");
        }
        if (lane is "required" or "late-filter" or "refusal")
        {
            var factory = typeof(AssemblyLoadContext).GetMethod("RuneCLR_CreateInterpreterRequired",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            context = factory.CreateDelegate<Func<string, Func<AssemblyLoadContext, AssemblyName, Assembly?>,
                AssemblyLoadContext>>()("probe", (_, _) => null);
            var policy = typeof(AssemblyLoadContext).GetMethod("RuneCLR_GetExecutionPolicy",
                BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Func<AssemblyLoadContext, int>>();
            if (!context.IsCollectible || policy(context) != 1)
                throw new InvalidOperationException("Required policy was not acknowledged.");
            var assembly = context.LoadFromAssemblyPath(typeof(Probe).Assembly.Location);
            author = assembly.GetType(nameof(Probe))!.GetMethod(nameof(AuthorIsa))!;
            Console.WriteLine($"AuthorIsa={author.Invoke(null, null)}");
        }

        bool cold = ColdIsa();
        Console.WriteLine($"{lane} WarmIsa={warm} ColdIsa={cold}");
        const string message = "alpha <beta> and more text to search for escapes";
        string json = JsonSerializer.Serialize(new { Message = message });
        if (JsonSerializer.Deserialize<Dictionary<string, string>>(json)?["Message"] != message)
            throw new InvalidOperationException("Default JSON round trip failed.");

        using var process = Process.GetCurrentProcess();
        string loaded = process.Modules.Cast<ProcessModule>()
            .Single(m => m.ModuleName.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase)).FileName;
        if (!StringComparer.OrdinalIgnoreCase.Equals(loaded, expectedCoreClr))
            throw new InvalidOperationException($"Unexpected CoreCLR: {loaded}");

        if (author != null) Observe(author, true);
        bool global = lane is "explicit" or "fallback";
        Observe(typeof(Probe).GetMethod(nameof(WarmIsa))!, global);
        Observe(typeof(Probe).GetMethod(nameof(ColdIsa))!, global);
        if (!global && (!warm || !cold))
            throw new InvalidOperationException("Expected SSE2 in ordinary x64 code.");

        if (lane == "refusal")
        {
            var fixture = context!.LoadFromAssemblyPath(typeof(Entry).Assembly.Location);
            var reject = fixture.GetType(typeof(Entry).FullName!)!.GetMethod(nameof(Entry.Reject))!
                .CreateDelegate<Func<int>>();
            try
            {
                reject();
                throw new InvalidOperationException("Required refusal fell back.");
            }
            catch (NotSupportedException ex) when (ex.Message.Contains("declined by the interpreter"))
            {
                Console.WriteLine("Required refusal rejected");
            }
        }
        if (lane == "fallback")
        {
            if (Entry.Reject() != 73) throw new InvalidOperationException("Ordinary fallback failed.");
            Observe(typeof(Entry).GetMethod(nameof(Entry.Reject))!, false);
        }
        GC.KeepAlive(author);
        GC.KeepAlive(context);
    }

    static void Observe(MethodInfo method, bool interpreted)
    {
        var entry = WindowsEntryObservation.Capture(method, interpreted, "returned");
        Console.WriteLine($"{method.Name} interpreted={entry.Interpreted} kind={entry.PrecodeType}");
    }
}
