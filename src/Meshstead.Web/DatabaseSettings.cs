using System.Text.RegularExpressions;

namespace Meshstead.Web;

/// <summary>
/// Names that live in the database and so outlast a rename of the product. An install created under an older
/// name keeps its data by setting these back to the old values (README, "Upgrading an install that was called
/// Porchlight"). New installs use the defaults.
/// </summary>
public static partial class DatabaseSettings
{
    public const string SchemaKey = "Meshstead:Database:Schema";
    public const string DefaultSchema = "meshstead";

    /// <summary>
    /// The Postgres schema Marten keeps its documents and events in (<c>Meshstead:Database:Schema</c>). Wolverine's
    /// message tables (inbox, outbox, nodes) live in the same schema. The Identity tables use <c>identity</c>.
    /// </summary>
    public static string Schema(IConfiguration config)
    {
        var raw = config[SchemaKey];
        if (string.IsNullOrWhiteSpace(raw)) return DefaultSchema;

        var schema = raw.Trim();
        if (!ValidName().IsMatch(schema))
            throw new InvalidOperationException(
                $"{SchemaKey} must be a lower-case Postgres identifier (letters, digits and underscores, not starting with a digit), got '{schema}'.");
        return schema;
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex ValidName();
}
