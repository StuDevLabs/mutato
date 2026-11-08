using Microsoft.Data.Sqlite;
using NativeAssets;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace NativeAssets.Tests;

// Opening a connection loads e_sqlite3 by DllImport. The library is not beside the test
// assembly but under runtimes/<rid>/native, so it resolves only through the test project's
// deps.json, as `dotnet test` resolves it. Distilled from thomhurst/Kevlar's EF Core tests.
public class SqliteTests
{
    [Test]
    public async Task Sqlite_adds_like_Ops()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 2 + 3";
        var sum = (long)command.ExecuteScalar()!;

        await Assert.That(Ops.Add(2, 3)).IsEqualTo(sum);
    }
}
