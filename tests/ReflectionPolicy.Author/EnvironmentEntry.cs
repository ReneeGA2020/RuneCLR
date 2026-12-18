namespace ReflectionPolicy.Author;

public static class EnvironmentEntry
{
    public static string DirectMachine() => Environment.MachineName;
    public static string? DirectVariable() => Environment.GetEnvironmentVariable(null!);
    public static Func<string, string?> Export() => Environment.GetEnvironmentVariable;
}
