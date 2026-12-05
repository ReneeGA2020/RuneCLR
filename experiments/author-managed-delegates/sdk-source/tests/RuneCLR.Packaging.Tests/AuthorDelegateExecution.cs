using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using RuneCLR.Compiler;
using RuneCLR.Packages;

internal static class AuthorDelegateExecution
{
    private static AssemblyLoadContext? pgoRoot;
    private const string Source = """
        using System;
        public delegate int Unary(int n);
        public delegate T Transform<T>(T n);
        public delegate void Notice(object sender, int value);
        public delegate int RefCall(ref int value, out int copy);
        public class Receiver { public virtual int Get(int value) => value + 1; }
        public class Derived : Receiver { public override int Get(int value) => value + 2; }
        public class Container<T> { public delegate T Nested(T value); public static T Echo(T n) => n; }
        public class Events {
            public event Notice Changed;
            public void Raise() => Changed?.Invoke(this, 3);
        }
        public static class Entry {
            static int Target(int n) => n + 1;
            static T Identity<T>(T n) => n;
            static Transform<T> Open<T>() => Identity<T>;
            static Unary Closure(int n) => value => value + n;
            static int Ref(ref int n, out int copy) { copy = ++n; return n; }
            static void Check(bool condition) { if (!condition) throw new InvalidOperationException("delegate behavior"); }
            public static int Run() {
                Unary direct = new Unary(Target); Check(direct(41) == 42);
                Receiver receiver = new Derived(); Unary virt = receiver.Get; Check(virt(42) == 44);
                Unary closed = Closure(3); Check(closed(40) == 43);
                Unary lambda = value => value * 2; Check(lambda(22) == 44);
                Transform<int> generic = Identity<int>; Check(generic(45) == 45);
                Check(Open<int>()(46) == 46);
                Container<int>.Nested nested = Container<int>.Echo; Check(nested(47) == 47);
                RefCall refs = Ref; int n = 2; Check(refs(ref n, out int copy) == 3 && copy == 3 && n == 3);
                int observed = 0; Notice notice = (sender, value) => observed += value;
                var events = new Events(); events.Changed += notice; events.Raise(); events.Changed -= notice; events.Raise(); Check(observed == 3);
                Unary multi = (Unary)Delegate.Combine(direct, lambda); Check(multi(4) == 8);
                multi = (Unary)Delegate.Remove(multi, lambda); Check(multi(4) == 5);
                Action action = () => observed++; action();
                Func<int,int> func = Target; Check(func(1) == 2);
                Predicate<int> predicate = value => value == 3; Check(predicate(3));
                Comparison<int> comparison = (left, right) => left - right; Check(comparison(3,2) == 1);
                Converter<int,string> converter = value => "ok"; Check(converter(1) == "ok");
                EventHandler<int> handler = (sender, value) => observed += value; handler(null, 2);
                Check(observed == 6);
                Provider.Official<int> trusted = Identity<int>; Check(trusted(48) == 48);
                return 4242;
            }
        }
        """;
    public static int Run(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("--required <net9-ref-directory> <evidence-directory>");
        Directory.CreateDirectory(args[2]);
        var references = Directory.GetFiles(args[1], "*.dll");
        byte[] Compile(string name, string source, params string[] extra)
        {
            var result = SourceCompiler.Compile(name, [new("Entry.cs", source)], references.Concat(extra).ToArray());
            Check.Assert(result.Succeeded, string.Join(";", result.Diagnostics.Select(d => d.Message)));
            File.WriteAllBytes(Path.Combine(args[2], name + ".dll"), result.Assembly!);
            return result.Assembly!;
        }
        var provider = Compile("DelegateProvider", "namespace Provider { public delegate T Official<T>(T value); }");
        var providerPath = Path.Combine(args[2], "DelegateProvider.dll");
        var image = Compile("RequiredDelegateAuthor", Source, providerPath);
        var evidence = TrustedDelegateProvider.Create(provider, "Provider.Official`1");
        // Actual product policy is pinned and compiled into this test assembly, unchanged.
        var policy = new Sce.RuneClr.Client.AuthorFileAccessPolicy();
        GameplayCapabilityPolicy.ValidateWithTrustedManagedDelegates(image, [], typeof(RuneCLR.IMapScript).Assembly.FullName!, policy, [evidence], true, false);
        using (var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(image)))
        {
            var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            var runtimes = reader.AssemblyReferences.Select(h => reader.GetAssemblyReference(h)).Where(r => reader.GetString(r.Name) == "System.Runtime").ToArray();
            Check.Assert(runtimes.Length == 1 && runtimes[0].Version.Major == 9, "Author must target real net9 references.");
        }
        Console.WriteLine("ADMITTED net9 author " + Convert.ToHexString(SHA256.HashData(image)));
        var weak = Execute(image, provider);
        if (Environment.GetEnvironmentVariable("DELEGATE_KEEP_PGO") == "1")
            Console.WriteLine("PGO diagnostic keeps author context until process exit; no retirement claim in this lane.");
        else
        {
            for (var i = 0; i < 20 && weak.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
            Check.Assert(!weak.IsAlive, "Required author context must retire after stack return.");
            Console.WriteLine("COLLECTED required author context");
        }
        return 0;
    }
    public static int VerifyProviders(string directory)
    {
        foreach (var (file, name) in new[] { ("GameCore.dll", "GameCore.BaseType.FuncTime"), ("Events.dll", "Events.TriggerEventHandle`1") })
        {
            var proof = TrustedDelegateProvider.Create(File.ReadAllBytes(Path.Combine(directory, file)), name);
            Console.WriteLine($"PROVIDER {name} {proof.AssemblyIdentity} {proof.ImageSha256}");
        }
        return 0;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Execute(byte[] image, byte[] provider)
    {
        var providerContext = new AssemblyLoadContext("ordinary-delegate-provider", true);
        var assembly = providerContext.LoadFromStream(new MemoryStream(provider));
        var bridge = RuneCLR.Runtime.RequiredInterpreterBridge.Bind();
        var context = bridge.Create("required-custom-delegate-author", (_, name) => name.Name == "DelegateProvider" ? assembly : null);
        bridge.Acknowledge(context);
        try
        {
            var author = context.LoadFromStream(new MemoryStream(image));
            var result = author.GetType("Entry")!.GetMethod("Run")!.Invoke(null, null);
            Check.Assert(result is 4242, "Required delegate behavior failed.");
            Console.WriteLine("EXECUTED required policy=1 result=" + result);
            return new WeakReference(context);
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("DELEGATE_KEEP_PGO") == "1") pgoRoot = context;
            else context.Unload();
            providerContext.Unload();
        }
    }
}
