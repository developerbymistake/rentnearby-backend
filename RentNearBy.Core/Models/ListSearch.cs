namespace RentNearBy.Core.Models;

public static class ListSearch
{
    public const int MaxLength = 100;

    // ILIKE "contains" pattern with the typed wildcards escaped by \ ; null = no search.
    public static string? Pattern(string? q)
    {
        var text = q?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > MaxLength) text = text[..MaxLength];
        return "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
    }
}
