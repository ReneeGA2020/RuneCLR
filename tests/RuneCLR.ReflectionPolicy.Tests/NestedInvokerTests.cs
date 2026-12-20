using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using RuneCLR.Packages;
using RuneCLR.Runtime;

internal static partial class ReflectionPolicyTests
{
    private class InvokerReceiver
    {
        internal int Effects;
        public virtual void Accept(object value) => Effects++;
    }

    private sealed class InvokerOverride : InvokerReceiver
    {
        public override void Accept(object value) => Effects++;
    }

    private sealed class InvokerPolicy : IApiAccessPolicy
    {
        internal string? Block;
        internal bool Throw;
        internal bool CompactOnInvoke;
        internal int Invocations;

        public ApiDecision Evaluate(ApiTarget target, ApiOperation operation)
        {
            if (Throw) throw new InvalidOperationException("invoker callback failed");
            if (operation == ApiOperation.Invoke)
            {
                Invocations++;
                if (CompactOnInvoke)
                {
                    // The remaining actual owners must survive relocation before
                    // the outer callback, independently of the ambient scope.
                    CompactOnInvoke = false;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                }
            }
            if (Block is not null && target.TypeName == Block &&
                (Block != typeof(InvokerOverride).FullName || operation == ApiOperation.Invoke))
                return ApiDecision.Deny("blocked " + Block);
            return ApiDecision.Allow;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ExerciseNestedInvokers(bool outerJit)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "author", "ReflectionPolicy.Author.dll"));
        var create = typeof(AssemblyLoadContext).GetMethod("RuneCLR_CreateInterpreterRequired",
            BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, Func<AssemblyLoadContext, AssemblyName, Assembly?>, AssemblyLoadContext>>();

        (AssemblyLoadContext, RequiredAuthorReflection, Action<Action>) Attach(bool jit, InvokerPolicy policy)
        {
            var context = jit ? RequiredAuthorReflection.TryCreateProtectedJit("nested-jit", (_, _) => null)
                ?? throw new InvalidOperationException("Missing protected JIT.") : create("nested-required", (_, _) => null);
            try
            {
                var owner = RequiredAuthorReflection.TryAttach(context, policy)
                    ?? throw new InvalidOperationException("Missing attachment.");
                try
                {
                    Assert(owner.IsProtectedJit == jit && owner.TryEnableEnvironmentGuard(), "Unexpected nested mode.");
                    var assembly = owner.LoadOwnedImage(bytes);
                    var call = assembly.GetType("ReflectionPolicy.Author.FactoryEntry", true)!
                        .GetMethod("CallThrough")!.CreateDelegate<Action<Action>>();
                    return (context, owner, call);
                }
                catch { owner.Dispose(); throw; }
            }
            catch { context.Unload(); throw; }
        }

        var outer = new InvokerPolicy();
        var inner = new InvokerPolicy { CompactOnInvoke = true };
        var ambient = new InvokerPolicy();
        var (first, firstOwner, enterFirst) = Attach(outerJit, outer);
        try
        {
            var (second, secondOwner, enterSecond) = Attach(!outerJit, inner);
            try
            {
                var invoker = MethodInvoker.Create(typeof(InvokerReceiver).GetMethod(nameof(InvokerReceiver.Accept))!);
                var receiver = new InvokerReceiver();
                void Call(InvokerReceiver instance, object value) =>
                    enterFirst(() => enterSecond(() => invoker.Invoke(instance, value)));
                void Refused(InvokerReceiver instance, object value, string reason)
                {
                    int before = instance.Effects;
                    var error = Expect<InvalidOperationException>(() => Call(instance, value));
                    Assert(error.Message.Contains(reason, StringComparison.Ordinal) && instance.Effects == before,
                        "An invoker refusal was missing, late or from a different owner.");
                }

                Call(receiver, "first");
                Assert(outer.Invocations > 0 && inner.Invocations > 0 && receiver.Effects == 1, "Missing actual owner.");
                outer.Block = typeof(int).FullName;
                inner.Block = typeof(InvokerOverride).FullName;
                Refused(receiver, 1, "blocked " + outer.Block);
                Refused(new InvokerOverride(), "ok", "blocked " + inner.Block);
                using (PrototypeReflectionPolicy.Enter(ambient))
                {
                    Refused(receiver, 1, "blocked " + outer.Block);
                    Refused(new InvokerOverride(), "ok", "blocked " + inner.Block);
                    ambient.Block = typeof(string).FullName;
                    Refused(receiver, "changed", "blocked " + ambient.Block);
                }
                outer.Throw = true;
                Refused(receiver, "ok", "invoker callback failed");
                outer.Throw = false;
                Call(receiver, "again");
                Assert(receiver.Effects == 2, "Failed callback poisoned a later invocation.");
                firstOwner.Dispose();
                Refused(receiver, "late", "retired");
                return [new WeakReference(first), new WeakReference(second)];
            }
            finally { secondOwner.Dispose(); second.Unload(); }
        }
        finally { firstOwner.Dispose(); first.Unload(); }
    }
}
