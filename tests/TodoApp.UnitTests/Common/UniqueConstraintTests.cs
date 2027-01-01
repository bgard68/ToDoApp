using FluentAssertions;
using Microsoft.Data.Sqlite;
using TodoApp.Application.Common.Exceptions;
using TodoApp.Domain.Entities;
using TodoApp.UnitTests.TestSupport;
using Xunit;

namespace TodoApp.UnitTests.Common;

/// <summary>
/// Only a real duplicate may be reported as one. SQLite gives every constraint failure the same
/// base code, so reading that alone told the caller "already exists" for a broken reference.
/// </summary>
public class UniqueConstraintTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_second_category_with_the_same_name_is_a_duplicate()
    {
        using var db = new TestDatabase();
        var user = new User("a@example.com", "hash", Now);
        await db.Users.AddAsync(user, CancellationToken.None);
        await db.Categories.AddAsync(Category.DefaultsFor(user.Id, Now).First(), CancellationToken.None);

        var again = () => db.Categories.AddAsync(
            Category.DefaultsFor(user.Id, Now).First(), CancellationToken.None);

        await again.Should().ThrowAsync<DuplicateKeyException>();
    }

    [Fact]
    public async Task A_category_for_a_user_that_does_not_exist_is_not_a_duplicate()
    {
        using var db = new TestDatabase();

        var orphan = () => db.Categories.AddAsync(
            Category.DefaultsFor(userId: 12345, Now).First(), CancellationToken.None);

        // 787 is SQLITE_CONSTRAINT_FOREIGNKEY.
        (await orphan.Should().ThrowAsync<SqliteException>())
            .Which.SqliteExtendedErrorCode.Should().Be(787);
    }
}
