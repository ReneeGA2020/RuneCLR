using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReflectionWorkload;

public sealed class Page
{
    public int Id { get; set; }
    public Widget[] Items { get; set; } = [];
}

public sealed class Widget
{
    public string Text { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public bool Show { get; set; }
}

public static class Entry
{
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(string[] lines, int depth, bool clone)
    {
        if (lines.Length != 48 || depth is < 0 or > 48) throw new ArgumentOutOfRangeException();
        if (depth > 0) return checked(Run(lines, depth - 1, clone) + 1);

        int sum = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            Page page = JsonSerializer.Deserialize<Page>(lines[i], Options)!;
            if (clone)
            {
                Page copy = JsonSerializer.Deserialize<Page>(JsonSerializer.Serialize(page, Options), Options)!;
                if (ReferenceEquals(copy, page) || ReferenceEquals(copy.Items, page.Items) ||
                    ReferenceEquals(copy.Items[0], page.Items[0]))
                    throw new InvalidOperationException("Expected an independent object graph.");
                page = copy;
            }
            if (page.Id != i || page.Items.Length != 8) throw new InvalidOperationException("Page mismatch.");
            for (int k = 0; k < page.Items.Length; k++)
            {
                var item = page.Items[k];
                if (item.Text != "item" || item.X != k || item.Y != i || item.Width != 32 || !item.Show)
                    throw new InvalidOperationException("Widget mismatch.");
                sum += item.X + item.Y + item.Width + item.Text.Length;
            }
        }
        return sum;
    }
}
