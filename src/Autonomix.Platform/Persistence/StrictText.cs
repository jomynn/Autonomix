using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Autonomix.Platform.Persistence;

/// <summary>
/// Marks a stored enum that decides something (an approval, a blocker, a risk). It is read strictly: only the exact stored name of a
/// member is that member. Anything else (a number, other casing, padding, an empty string, an unknown word) reads as
/// <see cref="Fallback"/>, which must be the value that grants nothing. Reading never rewrites what is stored: the column only
/// changes when something assigns the property a new value.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class StrictTextAttribute(object fallback) : Attribute
{
    public object Fallback { get; } = fallback;
}

/// <summary>Stores an enum as its name and reads it back as <see cref="StrictTextAttribute"/> describes.</summary>
public sealed class StrictTextConverter<T>(T fallback) : ValueConverter<T, string>(v => v.ToString(), s => Parse(s, fallback))
    where T : struct, Enum
{
    private static readonly Dictionary<string, T> Names = Enum.GetValues<T>().ToDictionary(v => v.ToString(), StringComparer.Ordinal);

    public static T Parse(string? stored, T otherwise) => stored != null && Names.TryGetValue(stored, out var value) ? value : otherwise;
}
