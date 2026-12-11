using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Api;
using Eolent.Parties.Contracts;
using Eolent.Payments.Api;
using Eolent.Payments.Application;
using Eolent.Payments.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Payments.DataContract;

/// <summary>
/// What the database does for Payments, run on each real provider: money round-trips with two decimals and a UTC instant, the shape of a record (the sign follows the kind, an original only for a refund or a
/// reversal, a known channel, an original in the same tenant), the tenant boundary, and the paging of the list by <c>paidAt</c> and id. The module is hosted with Invoicing and Parties, which it reads through their Contracts.
/// </summary>
public abstract class PaymentsDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid SellerCompany = Guid.Parse("a1111111-0000-4000-8000-000000000001");
    private static readonly Guid CustomerCompany = Guid.Parse("a2222222-0000-4000-8000-000000000002");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Companies : ICompanyLookup
    {
        public Task<CompanyInfo?> GetAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult<CompanyInfo?>(new CompanyInfo(id, id == SellerCompany ? "Seller Ltd" : "Customer Ltd", "legalEntity", "12345678", "CZ12345678", "CZ", "info@example.test", "cs", "active", false, null, []));

        public Task<IReadOnlyList<CompanyInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CompanyInfo>>([]);

        public Task<IReadOnlyList<CompanyInfo>> SearchAsync(string text, int limit, bool includeDeactivated, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CompanyInfo>>([]);
    }

    private sealed class OpenGuard : IInvoicingMigrationGuard
    {
        public Task RequireAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ActiveTenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new(id, "t", TenantStatus.Active));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private ServiceProvider Host(string database)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IInvoicingMigrationGuard, OpenGuard>();
        services.AddSingleton<ICompanyLookup, Companies>();
        services.AddSingleton<ITenantDirectory, ActiveTenants>();
        services.AddEolent(modules => modules.AddModule(new PartiesModule()).AddModule(new InvoicingModule()).AddModule(new PaymentsModule()));
        services.AddEolentTenancy();
        services.AddSingleton<ICallerAccessor, AmbientCaller>();
        services.AddSingleton<ISettingStore, InMemorySettingStore>();
        services.AddEolentSettings();
        services.AddEolentData<Context>((_, options) => UseProvider(options, database));
        return services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>A seller of Invoicing with a series, and one confirmed invoice of it for <paramref name="total"/> in <paramref name="currency"/>.</summary>
    private static async Task<(Guid Seller, Guid Invoice)> SellerWithInvoiceAsync(ServiceProvider host, decimal total = 100m, string currency = "CZK", decimal? rate = null)
    {
        await using var scope = host.CreateAsyncScope();
        var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
        var seller = await sellers.CreateAsync(new CreateSeller(SellerCompany, "CZK", null, 14), CancellationToken.None);
        await sellers.AddSeriesAsync(seller, new CreateSeries("{yyyy}{counter:0000}", 1), CancellationToken.None);
        var taxRate = await scope.ServiceProvider.GetRequiredService<TaxRateService>().CreateAsync(new CreateTaxRate("Standard", 21m), CancellationToken.None);
        var invoices = scope.ServiceProvider.GetRequiredService<InvoiceService>();
        var draft = await invoices.CreateAsync(new CreateInvoice(seller.Id, CustomerCompany, new DateOnly(2026, 11, 24), currency, ConversionRate: rate), CancellationToken.None);
        await invoices.AddLineAsync(draft, new CreateLine(taxRate.Id, "Work", LineTotal: total), CancellationToken.None);
        await invoices.ConfirmAsync(draft, CancellationToken.None);
        return (seller.Id, draft.Id);
    }

    private static async Task<Payment> RecordAsync(ServiceProvider host, RecordPayment request)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentService>().RecordAsync(request, CancellationToken.None);
    }

    private static RecordPayment Cash(Guid seller, DateTimeOffset paidAt, decimal amount = 10m, Guid? invoice = null, string currency = "CZK")
        => new(seller, PaymentMethods.Cash, paidAt, amount, currency, invoice);

    [Fact]
    [Trait("requirement", "R1")]
    public async Task A_payment_is_stored_and_read_back_with_two_decimals_and_the_instant_it_was_paid()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, invoice) = await SellerWithInvoiceAsync(host, 1234.56m);
        var recorded = await RecordAsync(host, new RecordPayment(seller, PaymentMethods.BankTransfer, new DateTimeOffset(2026, 3, 1, 10, 30, 15, 123, TimeSpan.FromHours(2)), 1493.82m, "CZK", invoice, LocationCode: "L-1", RegisterCode: "K-2", ReceiptNumber: "R-3", Note: "a note"));

        await using var scope = host.CreateAsyncScope();
        var read = await scope.ServiceProvider.GetRequiredService<PaymentService>().GetRequiredAsync(recorded.Id, CancellationToken.None);
        Assert.Equal((seller, invoice, "20260001", PaymentKinds.Payment, "bankTransfer", "remote"), (read.SellerId, read.InvoiceId, read.InvoiceNumber, read.Kind, read.Method, read.Channel));
        Assert.Equal((1493.82m, "CZK", 1493.82m, "CZK"), (read.Amount, read.Currency, read.AccountingAmount, read.AccountingCurrency));
        Assert.Equal(("L-1", "K-2", "R-3", "a note", false), (read.LocationCode, read.RegisterCode, read.ReceiptNumber, read.Note, read.RecordedAtConfirmation));
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 8, 30, 15, 123, TimeSpan.Zero), read.PaidAt);
        Assert.Equal(recorded.RecordedAt, read.RecordedAt);
        Assert.Null(read.OriginalPaymentId);
    }

    [Fact]
    [Trait("requirement", "R3")]
    public async Task The_accounting_amount_of_a_foreign_currency_payment_is_stored_rounded_to_two_decimals()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, invoice) = await SellerWithInvoiceAsync(host, 100m, "EUR", 24.5m);
        var recorded = await RecordAsync(host, Cash(seller, new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero), 0.01m, invoice, "EUR"));
        await using var scope = host.CreateAsyncScope();
        var read = await scope.ServiceProvider.GetRequiredService<PaymentService>().GetRequiredAsync(recorded.Id, CancellationToken.None);
        Assert.Equal((0.01m, "EUR", 0.25m, "CZK"), (read.Amount, read.Currency, read.AccountingAmount, read.AccountingCurrency));
    }

    [Fact]
    [Trait("requirement", "H2")]
    public async Task A_channel_default_changed_through_the_settings_is_what_the_next_record_gets()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, _) = await SellerWithInvoiceAsync(host);
        await using (var scope = host.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettings>().SetAsync("Payments.DefaultChannel.Card", SettingLevel.Tenant, "inPerson", new SettingContext(TenantA), CancellationToken.None);
        }

        var card = await RecordAsync(host, new RecordPayment(seller, PaymentMethods.Card, DateTimeOffset.UtcNow, 5m, "CZK"));
        var cash = await RecordAsync(host, new RecordPayment(seller, PaymentMethods.Cash, DateTimeOffset.UtcNow, 5m, "CZK"));
        Assert.Equal(("inPerson", "inPerson"), (card.Channel, cash.Channel));
    }

    private static Payment Entity(Guid seller, string kind, decimal amount, Guid? original = null, string channel = PaymentChannels.InPerson, decimal? accounting = null, DateTimeOffset? paidAt = null) => new()
    {
        Id = Guid.CreateVersion7(),
        SellerId = seller,
        Kind = kind,
        OriginalPaymentId = original,
        Method = PaymentMethods.Cash,
        Channel = channel,
        PaidAt = paidAt ?? new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero),
        Amount = amount,
        Currency = "CZK",
        AccountingAmount = accounting ?? amount,
        AccountingCurrency = "CZK",
        RecordedAt = new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero),
    };

    private static async Task SaveAsync(ServiceProvider host, Payment payment)
    {
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<Context>();
        context.Set<Payment>().Add(payment);
        await context.SaveChangesAsync();
    }

    private static async Task<Exception> RejectedAsync(ServiceProvider host, Payment payment)
    {
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<Context>();
        context.Set<Payment>().Add(payment);
        return await Rejects.SaveAsync(() => context.SaveChangesAsync());
    }

    // The shape of a record is the foundation of the refunds and reversals of later pull requests (P2, P3), so the database checks it already.
    [Fact]
    public async Task The_sign_follows_the_kind_an_original_belongs_to_a_refund_or_a_reversal_and_the_channel_is_known()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var seller = Guid.NewGuid();
        var original = Entity(seller, PaymentKinds.Payment, 100m);
        await SaveAsync(host, original);

        // Allowed: a refund takes away, a reversal of a payment takes away, a reversal of a refund adds.
        var refund = Entity(seller, PaymentKinds.Refund, -30m, original.Id);
        await SaveAsync(host, refund);
        await SaveAsync(host, Entity(seller, PaymentKinds.Reversal, -100m, original.Id));
        await SaveAsync(host, Entity(seller, PaymentKinds.Reversal, 30m, refund.Id));

        await RejectedAsync(host, Entity(seller, PaymentKinds.Payment, -5m));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Payment, 0m));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Payment, 5m, original.Id));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Refund, 5m, original.Id));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Refund, -5m));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Reversal, -5m));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Reversal, 0m, original.Id));
        await RejectedAsync(host, Entity(seller, "gift", 5m));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Payment, 5m, channel: "onTheMoon"));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Payment, 5m, accounting: -5m));

        // The original must exist.
        await RejectedAsync(host, Entity(seller, PaymentKinds.Refund, -5m, Guid.NewGuid()));
    }

    [Fact]
    [Trait("requirement", "X2")]
    public async Task A_tenant_sees_only_its_own_payments_and_an_original_of_another_tenant_is_refused()
    {
        using var host = Host(Guid.NewGuid().ToString());
        Payment paymentA;
        using (AmbientTenantContext.Use(TenantA))
        {
            paymentA = Entity(Guid.NewGuid(), PaymentKinds.Payment, 10m);
            await SaveAsync(host, paymentA);
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var scope = host.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<PaymentService>();
            Assert.Empty((await service.ListAsync(10, null, true, new PaymentFilter(), CancellationToken.None)).Items);
            Assert.Equal(0, await service.CountAsync(new PaymentFilter(), CancellationToken.None));
            await Assert.ThrowsAnyAsync<Exception>(() => service.GetRequiredAsync(paymentA.Id, CancellationToken.None));

            // Its key includes the tenant, so a record of tenant B cannot point at a record of tenant A.
            await RejectedAsync(host, Entity(Guid.NewGuid(), PaymentKinds.Refund, -5m, paymentA.Id));
        }

        using (AmbientTenantContext.Use(TenantA))
        {
            await using var scope = host.CreateAsyncScope();
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<PaymentService>().CountAsync(new PaymentFilter(), CancellationToken.None));
        }
    }

    [Fact]
    [Trait("requirement", "A1")]
    public async Task The_list_pages_by_paid_at_and_id_in_both_directions_without_a_gap_or_a_repeat_and_filters_by_every_column()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, invoice) = await SellerWithInvoiceAsync(host);
        var other = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

        // Seven records, three of them at the same instant, so that the id has to break the tie. Six are recorded through the use case, in different offsets; the seventh belongs to a seller of its own.
        var times = new[] { 0, 0, 0, 1, 2, 3 };
        var recorded = new List<Payment>();
        foreach (var (hours, i) in times.Select((h, i) => (h, i)))
        {
            recorded.Add(await RecordAsync(host, new RecordPayment(seller, i % 2 == 0 ? PaymentMethods.Cash : PaymentMethods.Card, at.AddHours(hours).ToOffset(TimeSpan.FromHours(i)), 10 + i, "CZK", i == 0 ? invoice : null, i % 2 == 0 ? null : PaymentChannels.Remote)));
        }

        var last = Entity(other, PaymentKinds.Payment, 7m, paidAt: at.AddHours(4));
        await SaveAsync(host, last);
        recorded.Add(last);

        await using var scope = host.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<PaymentService>();

        async Task<List<Guid>> PagesAsync(bool descending, PaymentFilter filter)
        {
            var ids = new List<Guid>();
            PaymentPosition? after = null;
            while (true)
            {
                var page = await service.ListAsync(2, after, descending, filter, CancellationToken.None);
                ids.AddRange(page.Items.Select(static p => p.Id));
                if (!page.HasMore)
                {
                    return ids;
                }

                after = new PaymentPosition(page.Items[^1].PaidAt, page.Items[^1].Id);
            }
        }

        // The database orders the ids of one instant its own way (SQL Server compares a uniqueidentifier differently from .NET), so the order inside a tie is not asserted, only that it is the same in both directions
        // and that paging by it loses and repeats nothing.
        var ascending = await PagesAsync(false, new PaymentFilter());
        var descending = await PagesAsync(true, new PaymentFilter());
        Assert.Equal(recorded.Select(static p => p.Id).Order(), ascending.Order());
        Assert.Equal(ascending.AsEnumerable().Reverse(), descending);
        var paidAt = recorded.ToDictionary(static p => p.Id, static p => p.PaidAt);
        Assert.Equal(ascending.Select(id => paidAt[id]).Order(), ascending.Select(id => paidAt[id]));

        Assert.Equal(recorded.Where(static p => p.Method == "card").Select(static p => p.Id).Order(), (await PagesAsync(false, new PaymentFilter(Method: "card"))).Order());
        Assert.Equal([recorded[0].Id], await PagesAsync(false, new PaymentFilter(InvoiceId: invoice)));
        Assert.Equal(recorded.Where(p => p.SellerId == other).Select(static p => p.Id), await PagesAsync(false, new PaymentFilter(SellerId: other)));
        Assert.Equal(recorded.Where(static p => p.Channel == "remote").Select(static p => p.Id).Order(), (await PagesAsync(false, new PaymentFilter(Channel: "remote", Kind: "payment"))).Order());
        Assert.Equal(4, (await PagesAsync(true, new PaymentFilter(PaidAtGte: at.AddHours(1)))).Count);
        Assert.Equal(3, (await PagesAsync(true, new PaymentFilter(PaidAtGt: at.AddHours(1)))).Count);
        Assert.Equal(4, (await PagesAsync(true, new PaymentFilter(PaidAtLte: at.AddHours(1)))).Count);
        Assert.Equal(3, (await PagesAsync(true, new PaymentFilter(PaidAtLt: at.AddHours(1)))).Count);
        Assert.Equal(2, (await PagesAsync(true, new PaymentFilter(PaidAtGt: at, PaidAtLt: at.AddHours(3)))).Count);
        Assert.Equal(7, await service.CountAsync(new PaymentFilter(), CancellationToken.None));
    }
}
