namespace ReflectionPolicy.Author;

public static class PropertyOwnershipEntry
{
    public static object Create() => new OwnedPropertyDto();

    public static int Read(object target) =>
        (int)target.GetType().GetProperty(nameof(OwnedPropertyDto.Number))!.GetValue(target)!;

    public static void Write(object target, int number) =>
        target.GetType().GetProperty(nameof(OwnedPropertyDto.Number))!.SetValue(target, number);

    public static void WritePrivate(object target) =>
        target.GetType().GetProperty(nameof(OwnedPropertyDto.PrivateSet))!.SetValue(target, 7);

    public static int CallOrdinary(object target) =>
        (int)target.GetType().GetMethod(nameof(OwnedPropertyDto.Ordinary))!.Invoke(target, null)!;
}

internal sealed class OwnedPropertyDto
{
    public int Number { get; set; }
    public int PrivateSet { get; private set; }
    public int Ordinary() => Number;
}
