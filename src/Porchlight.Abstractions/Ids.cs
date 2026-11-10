using System.Text.RegularExpressions;

namespace Porchlight;

public readonly record struct PersonId(Guid Value)
{
    public override string ToString() => Value.ToString();
}

public readonly record struct CircleId(Guid Value)
{
    public override string ToString() => Value.ToString();
}

public readonly record struct RoomId(Guid Value)
{
    public override string ToString() => Value.ToString();
}

public readonly record struct ThreadId(Guid Value)
{
    public override string ToString() => Value.ToString();
}

public readonly record struct TurnId(Guid Value)
{
    public override string ToString() => Value.ToString();
}

public readonly record struct MessageId(Guid Value)
{
    public override string ToString() => Value.ToString();
}

/// <summary>An agent's id: a lowercase slug matching <c>^[a-z][a-z0-9-]{1,31}$</c>.</summary>
public readonly partial record struct AgentId
{
    public AgentId(string value)
    {
        if (!IsValid(value))
            throw new ArgumentException($"'{value}' is not a valid agent id (lowercase slug, 2-32 chars).", nameof(value));
        Value = value;
    }

    public string Value { get; }

    public static bool IsValid(string? value) => value is not null && SlugPattern().IsMatch(value);

    public static bool TryParse(string? value, out AgentId id)
    {
        if (IsValid(value)) { id = new AgentId(value!); return true; }
        id = default;
        return false;
    }

    public override string ToString() => Value;

    [GeneratedRegex("^[a-z][a-z0-9-]{1,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();
}
