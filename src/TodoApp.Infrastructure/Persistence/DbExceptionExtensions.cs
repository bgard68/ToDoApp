using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

namespace TodoApp.Infrastructure.Persistence;

internal static class DbExceptionExtensions
{
    /// <summary>
    /// True when the exception represents a unique-constraint / duplicate-key violation on either
    /// provider. SQLite raises SQLITE_CONSTRAINT_UNIQUE (2067) or SQLITE_CONSTRAINT_PRIMARYKEY (1555);
    /// the plain code 19 also covers foreign-key and NOT NULL failures, which are not duplicates. SQL Server raises 2601 (duplicate index key)
    /// or 2627 (unique constraint).
    /// </summary>
    public static bool IsUniqueConstraintViolation(this DbException exception) => exception switch
    {
        SqliteException sqlite => sqlite.SqliteExtendedErrorCode is 2067 or 1555,
        SqlException sql => sql.Errors.Cast<SqlError>().Any(e => e.Number is 2601 or 2627),
        _ => false
    };
}
