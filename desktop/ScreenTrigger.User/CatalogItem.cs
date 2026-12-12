using System.Text.Json;

namespace ScreenTrigger.User;

internal sealed record CatalogItem(string? Id, string Label, JsonElement Document = default)
{
    public override string ToString() => Label;
    public long Revision => Document.GetProperty("revision").GetInt64();
}
