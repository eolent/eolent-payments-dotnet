using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Eolent.Parties.Api;
using Eolent.Payments.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Payments.Tests;

/// <summary>
/// The Payments module in a real pipeline (tenancy, authentication, permissions, errors, idempotency, the data layer on the in-memory provider) with the Invoicing and Parties modules it needs behind it: what the
/// endpoints do over HTTP. The in-memory provider enforces no constraint, so what the database enforces is tested on PostgreSQL and SQL Server in the data contract.
/// </summary>
public sealed class PaymentsHost : IAsyncDisposable
{
    public static readonly Guid Admin = Guid.Parse("a0000000-0000-4000-8000-0000000000aa");

    /// <summary>May read payments and nothing else.</summary>
    public static readonly Guid Reader = Guid.Parse("a0000000-0000-4000-8000-0000000000bb");

    /// <summary>May record and read payments.</summary>
    public static readonly Guid Recorder = Guid.Parse("a0000000-0000-4000-8000-0000000000cc");

    /// <summary>May refund and read payments.</summary>
    public static readonly Guid Refunder = Guid.Parse("a0000000-0000-4000-8000-0000000000ee");

    /// <summary>May reverse and read payments.</summary>
    public static readonly Guid Reverser = Guid.Parse("a0000000-0000-4000-8000-0000000000ff");

    /// <summary>Holds a permission of Invoicing only.</summary>
    public static readonly Guid Outsider = Guid.Parse("a0000000-0000-4000-8000-0000000000dd");

    private readonly WebApplication _app;
    private readonly TestTokenIssuer _issuer = new();

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Tenants : ITenantDirectory
    {
        private readonly Dictionary<Guid, TenantInfo> _all = new()
        {
            [ConformanceFixture.TenantA] = new(ConformanceFixture.TenantA, "alpha", TenantStatus.Active),
            [ConformanceFixture.TenantB] = new(ConformanceFixture.TenantB, "beta", TenantStatus.Active),
        };

        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(_all.TryGetValue(id, out var tenant) ? tenant : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult(_all.Values.FirstOrDefault(t => t.Slug == slug));
    }

    public PaymentsHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new Capture(Errors));
        builder.Configuration["Parties:TombstoneSecret"] = "test-secret-of-the-installation";
        builder.Services.AddEolent(modules => modules.AddModule(new PartiesModule()).AddModule(new InvoicingModule { AcceptsPaymentState = true }).AddModule(new PaymentsModule()));
        builder.Services.AddEolentTenancy();
        builder.Services.AddSingleton<ITenantDirectory>(new Tenants());
        builder.Services.AddEolentAuthorization(options => options.HostPrincipalsMayHoldTenantPermissions = true);
        var grants = new InMemoryGrantStore();
        grants.Set(Admin, ConformanceFixture.TenantA, true);
        grants.Set(Reader, ConformanceFixture.TenantA, false, "Payments.Payments", "Payments.Payments.Read");
        grants.Set(Recorder, ConformanceFixture.TenantA, false, "Payments.Payments", "Payments.Payments.Read", "Payments.Payments.Record");
        grants.Set(Refunder, ConformanceFixture.TenantA, false, "Payments.Payments", "Payments.Payments.Read", "Payments.Payments.Refund");
        grants.Set(Reverser, ConformanceFixture.TenantA, false, "Payments.Payments", "Payments.Payments.Read", "Payments.Payments.Reverse");
        grants.Set(Outsider, ConformanceFixture.TenantA, false, "Invoicing.Invoices", "Invoicing.Invoices.Read");
        grants.Set(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB, true);
        builder.Services.AddSingleton<IGrantStore>(grants);
        builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
        builder.Services.AddSingleton<ISettingStore, InMemorySettingStore>();
        builder.Services.AddEolentSettings();
        builder.Services.AddEolentListQueries();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddEolentData<Context>((_, options) => options.UseInMemoryDatabase(database));
        builder.Services.AddEolentOutbox();
        builder.Services.AddEolentTestAuthentication(_issuer);
        _app = builder.Build();
        _app.UseEolentProblemDetails();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseEolentAuthenticationCheck();
        _app.UseEolentTenancy();
        _app.UseEolentAuthorization();
        _app.MapEolentParties();
        _app.MapEolentInvoicing();
        _app.MapEolentPayments();
        // The OpenAPI description of a host with Payments and the two modules it needs; OpenApiTests keeps it as the golden file openapi/payments.v1.json.
        _app.MapEolentOpenApi(options => options.Title = "Eolent Payments");
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public List<string> Errors { get; } = [];

    public IServiceProvider Services => _app.Services;

    private sealed class Capture(List<string> errors) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Sink(errors);

        public void Dispose()
        {
        }

        private sealed class Sink(List<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => errors.Add(exception?.ToString() ?? formatter(state, exception));
        }
    }

    public HttpClient Client(Guid subject, Guid? tenant = null)
    {
        var client = _app.GetTestClient();
        var principal = new TestPrincipal("test", subject, tenant ?? ConformanceFixture.TenantA);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Issue(principal));
        return client;
    }

    /// <summary>Sets a channel default of the tenant, as the tenant administrator does through the settings.</summary>
    public async Task SetDefaultChannelAsync(string method, string value)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync("Payments.DefaultChannel." + method, SettingLevel.Tenant, value, new SettingContext(ConformanceFixture.TenantA), CancellationToken.None);
    }

    public static StringContent Json(object body, string contentType = "application/json") => new(JsonSerializer.Serialize(body), Encoding.UTF8, contentType);

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _issuer.Dispose();
    }
}
