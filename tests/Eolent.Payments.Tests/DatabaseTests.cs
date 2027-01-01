using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Eolent.Invoicing.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Data.SqlServer;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing.Data.PostgreSql;
using Eolent.Kernel.Testing.Data.SqlServer;
using Eolent.Parties.Infrastructure;
using Eolent.Payments.DataContract;
using Eolent.Payments.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Payments.Tests;

// The data contract of the module (tests/Shared/PaymentsContract) on each tier 1 database, through the kernel's test packages: one server in Docker per run, a database per test whose schema
// is built from the module's model. Every class here carries the trait Category=Database, so the build job leaves them out, and the trait Database=<name>, which the data jobs select by.

/// <summary>The context that builds the schema of a test database: the kernel's context with the models of Parties and Invoicing (from their packages) and Payments, the modules the contract's host installs. The application owns the migrations; the tests build the schema from the model.</summary>
public sealed class SchemaContext(DbContextOptions<SchemaContext> options, IEnumerable<IModuleModel> models)
    : EolentDbContext(options, new AmbientTenantContext(), null, models);

/// <summary>One PostgreSQL server for all tests of the collection.</summary>
public sealed class PostgreSqlFixture : IAsyncLifetime, IAsyncDisposable
{
    private readonly PostgreSqlTestServer _server = new();

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    ValueTask IAsyncDisposable.DisposeAsync() => _server.DisposeAsync();

    /// <summary>The connection string of a new database with nothing in it.</summary>
    public string EmptyConnectionString() => _server.EmptyDatabase(Guid.NewGuid().ToString("N"));

    /// <summary>The connection string of the database for <paramref name="name"/>; the database and the schema of the model are created on first use.</summary>
    public string ConnectionString(string name) => _server.Database(name, static connectionString =>
    {
        var builder = new DbContextOptionsBuilder<SchemaContext>();
        builder.UseEolentPostgreSql(connectionString);
        using var context = new SchemaContext(builder.Options, [new PartiesModel(), new InvoicingModel(), new PaymentsModel()]);
        context.Database.EnsureCreated();
    });
}

/// <summary>
/// One SQL Server for all tests of the collection. It runs the Developer edition of the Microsoft image with <c>ACCEPT_EULA=Y</c>: running these tests accepts Microsoft's licence terms for that
/// image, on the machine or CI runner that runs them.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime, IAsyncDisposable
{
    private readonly SqlServerTestServer _server = new();

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    ValueTask IAsyncDisposable.DisposeAsync() => _server.DisposeAsync();

    /// <summary>The connection string of a new database with nothing in it.</summary>
    public string EmptyConnectionString() => _server.EmptyDatabase(Guid.NewGuid().ToString("N"));

    /// <summary>The connection string of the database for <paramref name="name"/>; the database and the schema of the model are created on first use.</summary>
    public string ConnectionString(string name) => _server.Database(name, static connectionString =>
    {
        var builder = new DbContextOptionsBuilder<SchemaContext>();
        builder.UseEolentSqlServer(connectionString);
        using var context = new SchemaContext(builder.Options, [new PartiesModel(), new InvoicingModel(), new PaymentsModel()]);
        context.Database.EnsureCreated();
    });
}

[CollectionDefinition("postgresql")]
public sealed class PostgreSqlTestGroup : ICollectionFixture<PostgreSqlFixture>
{
}

[CollectionDefinition("sqlserver")]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerFixture>
{
}

/// <summary>What the database does for the Payments module on a real PostgreSQL: the shape of a record, two-decimal money, the tenant boundary and the paging of the list.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
[Trait("Database", "postgresql")]
public sealed class PostgreSqlPaymentsTests(PostgreSqlFixture fixture) : PaymentsDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>What the database does for the Payments module on a real SQL Server: the shape of a record, two-decimal money, the tenant boundary and the paging of the list.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
[Trait("Database", "sqlserver")]
public sealed class SqlServerPaymentsTests(SqlServerFixture fixture) : PaymentsDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}
