using Microsoft.Data.Sqlite;
using NativeAssets;
using Xunit;

namespace NativeAssets.XunitTests;

// The TUnit suite's test on xUnit: see NativeAssets.Tests/SqliteTests.cs.
public class SqliteTests
{
    [Fact]
    public void Sqlite_adds_like_Ops()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 2 + 3";

        Assert.Equal((long)command.ExecuteScalar()!, Ops.Add(2, 3));
    }
}
