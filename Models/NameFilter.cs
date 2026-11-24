using System.IO.Enumeration;

namespace Bilbo.Models;

/// <summary>Quick-filter matching: plain text matches substrings; wildcards (* ?) match whole names; ';' separates alternatives.</summary>
public sealed class NameFilter
{
    readonly string[] parts;

    public NameFilter(string? text)
    {
        Text = text ?? "";
        parts = Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public string Text { get; }
    public bool IsEmpty => parts.Length == 0;

    public bool Matches(string name)
    {
        if (parts.Length == 0) return true;
        foreach (var part in parts)
        {
            bool wildcard = part.Contains('*') || part.Contains('?');
            if (wildcard ? FileSystemName.MatchesWin32Expression(part, name, ignoreCase: true)
                         : name.Contains(part, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
