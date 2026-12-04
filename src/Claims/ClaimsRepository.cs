using System.Text;
using Microsoft.Data.Sqlite;

namespace Claims;

public class ClaimsRepository
{
    private const int PageSize = 20;
    private const char LikeEscape = '\\';

    // Characters that LIKE treats as wildcards: % and _ (SQLite and SQL Server), [ (SQL Server), plus the escape itself.
    private const string LikeMetacharacters = "%_[\\";

    private const string SelectSql =
        "SELECT id, provider, description, amount, status, submitted_at FROM claims " +
        "WHERE member_id = @member AND (description LIKE @pattern ESCAPE '\\' OR provider LIKE @pattern ESCAPE '\\') ";

    private const string PagingSql = ", id ASC LIMIT @limit OFFSET @offset";

    // MYT-3108: ORDER BY cannot be parameterized. Every query that can run is a compile-time constant;
    // user input only selects one of them and never becomes SQL text.
    private const string ByDateAsc = SelectSql + "ORDER BY submitted_at ASC" + PagingSql;
    private const string ByDateDesc = SelectSql + "ORDER BY submitted_at DESC" + PagingSql;
    private const string ByAmountAsc = SelectSql + "ORDER BY amount ASC" + PagingSql;
    private const string ByAmountDesc = SelectSql + "ORDER BY amount DESC" + PagingSql;
    private const string ByStatusAsc = SelectSql + "ORDER BY status ASC" + PagingSql;
    private const string ByStatusDesc = SelectSql + "ORDER BY status DESC" + PagingSql;

    private enum SortColumn { Date, Amount, Status }

    private enum SortDirection { Asc, Desc }

    private readonly SqliteConnection _db;

    public ClaimsRepository(SqliteConnection db) => _db = db;

    // Search the claims of one member. Called by the claims page of the member website and by the support tool.
    // The caller is responsible for authorizing memberId (it must come from the authenticated session, not the request).
    public IReadOnlyList<Claim> Search(int memberId, string? text, string? sortBy = "date", string? sortDir = "desc", int page = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(page);
        var column = ParseSortColumn(sortBy);
        var ascending = ParseSortDirection(sortDir) == SortDirection.Asc;

        using var cmd = _db.CreateCommand();
        if (ascending)
            cmd.CommandText = column switch
            {
                SortColumn.Date => ByDateAsc,
                SortColumn.Amount => ByAmountAsc,
                _ => ByStatusAsc,
            };
        else
            cmd.CommandText = column switch
            {
                SortColumn.Date => ByDateDesc,
                SortColumn.Amount => ByAmountDesc,
                _ => ByStatusDesc,
            };
        cmd.Parameters.AddWithValue("@member", memberId);
        cmd.Parameters.AddWithValue("@pattern", ContainsPattern(text));
        cmd.Parameters.AddWithValue("@limit", PageSize);
        cmd.Parameters.AddWithValue("@offset", (long)page * PageSize);

        var results = new List<Claim>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(new Claim(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                                  reader.GetDouble(3), reader.GetString(4), reader.GetString(5)));
        return results;
    }

    // Allowlist (fail closed). Case-insensitive because callers already send e.g. "ASC"; null means the documented default.
    private static SortColumn ParseSortColumn(string? sortBy) => (sortBy ?? "date").ToUpperInvariant() switch
    {
        "DATE" => SortColumn.Date,
        "AMOUNT" => SortColumn.Amount,
        "STATUS" => SortColumn.Status,
        _ => throw new ArgumentException("Must be one of: date, amount, status.", nameof(sortBy)),
    };

    private static SortDirection ParseSortDirection(string? sortDir) => (sortDir ?? "desc").ToUpperInvariant() switch
    {
        "ASC" => SortDirection.Asc,
        "DESC" => SortDirection.Desc,
        _ => throw new ArgumentException("Must be one of: asc, desc.", nameof(sortDir)),
    };

    // "Contains" semantics with LIKE metacharacters treated literally, so "100%", "_" or "[x]" match themselves.
    private static string ContainsPattern(string? text)
    {
        var pattern = new StringBuilder("%");
        foreach (var c in text ?? string.Empty)
        {
            if (LikeMetacharacters.Contains(c, StringComparison.Ordinal))
                pattern.Append(LikeEscape);
            pattern.Append(c);
        }
        return pattern.Append('%').ToString();
    }
}
