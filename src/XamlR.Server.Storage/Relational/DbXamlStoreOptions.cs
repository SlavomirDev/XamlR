using System.Text.RegularExpressions;

namespace XamlR.Server.Storage.Relational;

/// <summary>Options shared by the relational <see cref="IXamlStore"/> providers (PostgreSQL, SQL Server, MySQL).</summary>
public class DbXamlStoreOptions
{
    /// <summary>The default table name: <c>xamlr_xaml</c>.</summary>
    public const string DefaultTableName = "xamlr_xaml";

    /// <summary>ADO.NET connection string. Required unless the store is created over an existing data source.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>Table name (validated with <see cref="DbIdentifier.Validate"/>). Default <see cref="DefaultTableName"/>.</summary>
    public string TableName { get; set; } = DefaultTableName;

    /// <summary>
    /// When <see langword="true"/> (the default), the table (and the schema, where supported) is created on first use if it
    /// does not exist. Turn off when the schema is managed by migrations and the application user may not run DDL.
    /// </summary>
    public bool AutoCreate { get; set; } = true;
}

/// <summary>
/// Validation of SQL identifiers (table and schema names) used by the relational stores. Identifiers are always quoted in
/// SQL, and only <c>[A-Za-z_][A-Za-z0-9_]*</c> up to <see cref="MaxLength"/> characters is accepted, so no value can
/// inject SQL.
/// </summary>
public static partial class DbIdentifier
{
    /// <summary>Maximum identifier length (PostgreSQL's limit, the smallest of the supported databases).</summary>
    public const int MaxLength = 63;

    /// <summary>Returns <see langword="true"/> when <paramref name="identifier"/> is an acceptable table or schema name.</summary>
    /// <param name="identifier">Candidate name.</param>
    public static bool IsValid(string? identifier) =>
        identifier is { Length: > 0 and <= MaxLength } && Pattern().IsMatch(identifier);

    /// <summary>Throws <see cref="ArgumentException"/> when <paramref name="identifier"/> is not acceptable.</summary>
    /// <param name="identifier">Candidate name.</param>
    /// <param name="parameterName">Name reported in the exception.</param>
    /// <returns><paramref name="identifier"/>.</returns>
    public static string Validate(string? identifier, string parameterName)
    {
        if (!IsValid(identifier))
        {
            throw new ArgumentException(
                $"'{identifier}' is not a valid SQL identifier: use 1-{MaxLength} characters from [A-Za-z0-9_], not starting with a digit.",
                parameterName);
        }

        return identifier!;
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
