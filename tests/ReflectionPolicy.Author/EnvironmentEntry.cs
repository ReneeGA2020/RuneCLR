namespace ReflectionPolicy.Author;

public static class EnvironmentEntry
{
    public static Func<string, string?> Export() => Environment.GetEnvironmentVariable;
}
