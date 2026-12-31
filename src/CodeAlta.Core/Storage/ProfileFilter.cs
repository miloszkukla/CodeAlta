using System.Globalization;
using System.Text.Json;

namespace CodeAlta.Core.Storage;

/// <summary>Operations supported by structured profile queries.</summary>
public enum ProfileComparison
{
    /// <summary>Ordinal string or scalar equality.</summary>
    Equal,
    /// <summary>Ordinal prefix.</summary>
    StartsWith,
    /// <summary>Greater than.</summary>
    Greater,
    /// <summary>Less than.</summary>
    Less,
    /// <summary>Greater than or equal to.</summary>
    AtLeast,
    /// <summary>Less than or equal to.</summary>
    AtMost,
    /// <summary>Full-text match of all terms.</summary>
    Search,
    /// <summary>Full-text match of at least one term.</summary>
    SearchAny,
}

/// <summary>One predicate on a JSON field. Field names are dot-separated identifiers. Values are scalar parameters.</summary>
public sealed record ProfileFilter(string Field, object? Value, ProfileComparison Comparison = ProfileComparison.Equal)
{
    /// <summary>Checks an expression before passing it to a query backend.</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Field);
        if (Field.Split('.').Any(part => part.Length == 0 || char.IsDigit(part[0])
            || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
            throw new ArgumentException("Expected a JSON property path.", nameof(Field));
        if (!Enum.IsDefined(Comparison) || Value is not (null or string or bool or int or long or double or decimal)
            || Value is double number && !double.IsFinite(number)
            || Comparison is ProfileComparison.StartsWith or ProfileComparison.Search or ProfileComparison.SearchAny && Value is not string)
            throw new ArgumentException("Unsupported document filter.", nameof(Value));
    }

    // Private CLI collections and test stores have no remote query engine.
    /// <summary>Evaluates a pending JSON document before its transaction has committed.</summary>
    public bool Matches(JsonElement element)
    {
        foreach (var part in Field.Split('.'))
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(part, out element))
                return false;
        if (element.ValueKind == JsonValueKind.Array) return element.EnumerateArray().Any(MatchesValue);
        return MatchesValue(element);
    }

    private bool MatchesValue(JsonElement element)
    {
        if (Value is null || element.ValueKind == JsonValueKind.Null)
            return Comparison == ProfileComparison.Equal && Value is null && element.ValueKind == JsonValueKind.Null;
        int order;
        if (element.ValueKind == JsonValueKind.String && Value is string value)
        {
            var text = element.GetString()!;
            if (Comparison == ProfileComparison.StartsWith) return text.StartsWith(value, StringComparison.Ordinal);
            if (Comparison is ProfileComparison.Search or ProfileComparison.SearchAny)
            {
                var terms = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                bool Match(string word) => text.Contains(word.Trim('*'), StringComparison.OrdinalIgnoreCase);
                return Comparison == ProfileComparison.Search ? terms.All(Match) : terms.Any(Match);
            }
            order = string.CompareOrdinal(text, value);
        }
        else if (element.ValueKind is JsonValueKind.True or JsonValueKind.False && Value is bool flag)
            order = element.GetBoolean().CompareTo(flag);
        else if (element.ValueKind == JsonValueKind.Number && Value is int or long or decimal or double)
            order = element.TryGetDecimal(out var number) && Value is not double
                ? number.CompareTo(Convert.ToDecimal(Value, CultureInfo.InvariantCulture))
                : element.GetDouble().CompareTo(Convert.ToDouble(Value, CultureInfo.InvariantCulture));
        else return false;
        return Comparison switch
        {
            ProfileComparison.Equal => order == 0,
            ProfileComparison.Greater => order > 0,
            ProfileComparison.Less => order < 0,
            ProfileComparison.AtLeast => order >= 0,
            ProfileComparison.AtMost => order <= 0,
            _ => false,
        };
    }
}
