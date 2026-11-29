using Microsoft.Data.Sqlite;

namespace Worklapse.Core.Storage;

/// <summary>
/// Queries whose rows are read by column position into value tuples, as Dapper fills a tuple. Dapper.AOT, which
/// generates Worklapse's other database calls at build time, can't fill tuples, and Dapper's own way of filling them
/// generates code at run time, which compiled ahead of time can't do.
/// </summary>
public static class PositionalQuery
{
    /// <summary>
    /// Every row of <paramref name="sql"/>, each read by <paramref name="read"/>. A parameter is named as in the SQL
    /// without its <c>$</c>; null is SQL's NULL.
    /// </summary>
    public static List<T> QueryByPosition<T>(this SqliteConnection connection, string sql, Func<SqliteDataReader, T> read,
        params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
            rows.Add(read(reader));
        return rows;
    }

    public static long? GetInt64OrNull(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    public static string? GetStringOrNull(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>A day as the database keeps it, yyyy-MM-dd text (see <see cref="DayHandler"/>).</summary>
    public static DateOnly GetDay(this SqliteDataReader reader, int ordinal) => DayHandler.ParseText(reader.GetString(ordinal));
}
