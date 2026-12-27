using Microsoft.Extensions.Configuration;
using Npgsql;
using PaymentHub.Infrastructure;

namespace PaymentHub.Tests;

public class SetupTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void A_database_url_is_converted_to_an_npgsql_connection_string()
    {
        var result = new NpgsqlConnectionStringBuilder(Setup.ResolveConnectionString(Config(
            ("DATABASE_URL", "postgresql://app_user:p%40ss%3Aword@db.internal/paymenthub"),
            ("ConnectionStrings:Default", "Host=localhost"))));

        Assert.Equal("db.internal", result.Host);
        Assert.Equal(5432, result.Port);
        Assert.Equal("paymenthub", result.Database);
        Assert.Equal("app_user", result.Username);
        Assert.Equal("p@ss:word", result.Password);
    }

    [Fact]
    public void An_explicit_port_in_the_database_url_is_kept()
    {
        var result = new NpgsqlConnectionStringBuilder(Setup.ResolveConnectionString(Config(
            ("DATABASE_URL", "postgres://u:p@host:6543/db"))));

        Assert.Equal(6543, result.Port);
    }

    [Fact]
    public void Without_a_database_url_the_configured_connection_string_is_used()
    {
        Assert.Equal("Host=localhost", Setup.ResolveConnectionString(Config(("ConnectionStrings:Default", "Host=localhost"))));
    }
}
