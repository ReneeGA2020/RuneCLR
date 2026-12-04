using System;

namespace TrustedUpdate;

public static class Business
{
    private static volatile int witness;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static int Execute(IHostApi host, Func<int, int> callback)
    {
        // Keep the selected R2R body independent of the late IL-only helper
        // assemblies; the host invokes those dependencies by reflection.
        for (int i = 0; i < 300000000; i++) witness = unchecked(witness * 1664525 + 1013904223);
        Console.WriteLine("WITNESS_SPIN=" + witness);
        int privateValue = 41;
        int echoed = host.Echo(privateValue);
        int callbackValue = callback(privateValue);
        int helperValue = privateValue * 3 + 7;
        Console.WriteLine($"UPDATE_BUSINESS private={privateValue} echo={echoed} callback={callbackValue} helper={helperValue}");
        return echoed + callbackValue + helperValue;
    }
}
