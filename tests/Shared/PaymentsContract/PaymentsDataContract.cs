using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Api;
using Eolent.Parties.Contracts;
using Eolent.Payments.Api;
using Eolent.Payments.Application;
using Eolent.Payments.Contracts;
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
    private static async Task<(Guid Seller, Guid Invoice)> SellerWithInvoiceAsync(ServiceProvider host, decimal total = 100m, string currency = "CZK", decimal? rate = null, bool paidAtConfirmation = false)
    {
        await using var scope = host.CreateAsyncScope();
        var sellers = scope.ServiceProvider.GetRequiredService<SellerService>();
        var seller = await sellers.CreateAsync(new CreateSeller(SellerCompany, "CZK", null, 14), CancellationToken.None);
        await sellers.AddSeriesAsync(seller, new CreateSeries("{yyyy}{counter:0000}", 1), CancellationToken.None);
        var taxRate = await scope.ServiceProvider.GetRequiredService<TaxRateService>().CreateAsync(new CreateTaxRate("Standard", 21m), CancellationToken.None);
        var invoices = scope.ServiceProvider.GetRequiredService<InvoiceService>();
        var draft = await invoices.CreateAsync(new CreateInvoice(seller.Id, CustomerCompany, new DateOnly(2026, 11, 24), currency, ConversionRate: rate, PaymentMethod: paidAtConfirmation ? "cash" : null, PaidAtConfirmation: paidAtConfirmation), CancellationToken.None);
        await invoices.AddLineAsync(draft, new CreateLine(taxRate.Id, "Work", LineTotal: total), CancellationToken.None);
        await invoices.ConfirmAsync(draft, CancellationToken.None);
        return (seller.Id, draft.Id);
    }

    /// <summary>One more confirmed invoice of a seller that exists, for <paramref name="total"/> before the VAT.</summary>
    private static async Task<Guid> InvoiceOfAsync(ServiceProvider host, Guid seller, decimal total)
    {
        await using var scope = host.CreateAsyncScope();
        var taxRate = await scope.ServiceProvider.GetRequiredService<TaxRateService>().CreateAsync(new CreateTaxRate("Another " + Guid.NewGuid().ToString("N")[..6], 21m), CancellationToken.None);
        var invoices = scope.ServiceProvider.GetRequiredService<InvoiceService>();
        var draft = await invoices.CreateAsync(new CreateInvoice(seller, CustomerCompany, new DateOnly(2026, 11, 24), "CZK"), CancellationToken.None);
        await invoices.AddLineAsync(draft, new CreateLine(taxRate.Id, "Work", LineTotal: total), CancellationToken.None);
        await invoices.ConfirmAsync(draft, CancellationToken.None);
        return draft.Id;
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

    private static Payment Entity(Guid seller, string kind, decimal amount, Guid? original = null, string channel = PaymentChannels.InPerson, decimal? accounting = null, DateTimeOffset? paidAt = null, int? sequence = null) => new()
    {
        Id = Guid.CreateVersion7(),
        SellerId = seller,
        Kind = kind,
        OriginalPaymentId = original,
        Sequence = sequence ?? (original is null ? null : 1),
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
        await SaveAsync(host, Entity(seller, PaymentKinds.Reversal, -100m, original.Id, sequence: 2));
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

    // X1 and P2 in the database: the place of a refund or a reversal among the records of its original is unique, and a record is reversed at most once.
    [Fact]
    [Trait("requirement", "X1")]
    [Trait("requirement", "P2")]
    public async Task A_place_among_the_records_of_an_original_is_taken_once_and_a_record_is_reversed_once_and_a_payment_has_no_sequence()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var seller = Guid.NewGuid();
        var original = Entity(seller, PaymentKinds.Payment, 100m);
        var other = Entity(seller, PaymentKinds.Payment, 100m);
        await SaveAsync(host, original);
        await SaveAsync(host, other);
        await SaveAsync(host, Entity(seller, PaymentKinds.Refund, -10m, original.Id, sequence: 1));

        // Two refunds that both took place 1 of the same payment: the second is refused (two requests that read the same records).
        await RejectedAsync(host, Entity(seller, PaymentKinds.Refund, -10m, original.Id, sequence: 1));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Reversal, -100m, original.Id, sequence: 1));

        // Another original has its own places.
        await SaveAsync(host, Entity(seller, PaymentKinds.Refund, -10m, other.Id, sequence: 1));

        // One reversal of a record; a second one is refused whatever place it takes.
        await SaveAsync(host, Entity(seller, PaymentKinds.Reversal, -100m, original.Id, sequence: 2));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Reversal, -100m, original.Id, sequence: 3));

        // A payment has no sequence, a refund and a reversal have one of 1 or more.
        await RejectedAsync(host, Entity(seller, PaymentKinds.Payment, 5m, sequence: 1));
        await RejectedAsync(host, Entity(seller, PaymentKinds.Refund, -5m, other.Id, sequence: 0));
        var noSequence = Entity(seller, PaymentKinds.Refund, -5m, other.Id);
        await using var scope = host.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<Context>();
        context.Set<Payment>().Add(new Payment { Id = Guid.CreateVersion7(), SellerId = seller, Kind = PaymentKinds.Refund, OriginalPaymentId = other.Id, Sequence = null, Method = "cash", Channel = "inPerson", PaidAt = noSequence.PaidAt, Amount = -5m, Currency = "CZK", AccountingAmount = -5m, AccountingCurrency = "CZK", RecordedAt = noSequence.RecordedAt });
        await Rejects.SaveAsync(() => context.SaveChangesAsync());
    }

    private static async Task<Payment> RefundAsync(ServiceProvider host, Guid payment, decimal amount)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentService>().RefundAsync(payment, new RefundPayment(PaymentMethods.BankTransfer, DateTimeOffset.UtcNow, amount), CancellationToken.None);
    }

    private static async Task<Payment> ReverseAsync(ServiceProvider host, Guid payment)
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentService>().ReverseAsync(payment, new ReversePayment(DateTimeOffset.UtcNow), CancellationToken.None);
    }

    private static Task<T> RetriedAsync<T>(ServiceProvider host, Func<ServiceProvider, Task<T>> work)
        => ConflictRetry.RunAsync(host.GetRequiredService<IServiceScopeFactory>(), (_, _) => work(host), new ConflictRetryOptions { MaxAttempts = 30 }, CancellationToken.None);

    private static async Task<List<Payment>> AllAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        return [.. (await scope.ServiceProvider.GetRequiredService<PaymentService>().ListAsync(500, null, false, new PaymentFilter(), CancellationToken.None)).Items];
    }

    // P7 in the database: at most one record made at confirmation per invoice, also after it was reversed, so that a redelivered event records nothing more.
    [Fact]
    [Trait("requirement", "P7")]
    public async Task The_record_made_at_confirmation_is_unique_per_invoice_also_when_reversed_and_other_payments_of_the_invoice_are_not_limited()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var seller = Guid.NewGuid();
        var invoice = Guid.NewGuid();
        var otherInvoice = Guid.NewGuid();
        static Payment Confirmation(Guid seller, Guid invoice, bool atConfirmation = true) => new()
        {
            Id = Guid.CreateVersion7(),
            SellerId = seller,
            InvoiceId = invoice,
            InvoiceNumber = "1",
            Kind = PaymentKinds.Payment,
            Method = PaymentMethods.Cash,
            Channel = PaymentChannels.InPerson,
            PaidAt = new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero),
            Amount = 10m,
            Currency = "CZK",
            AccountingAmount = 10m,
            AccountingCurrency = "CZK",
            RecordedAtConfirmation = atConfirmation,
            RecordedAt = new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero),
        };

        var first = Confirmation(seller, invoice);
        await SaveAsync(host, first);
        await RejectedAsync(host, Confirmation(seller, invoice));
        await SaveAsync(host, Confirmation(seller, otherInvoice));

        // Reversed, it still counts: a second one is refused.
        await SaveAsync(host, new Payment
        {
            Id = Guid.CreateVersion7(),
            SellerId = seller,
            InvoiceId = invoice,
            InvoiceNumber = "1",
            Kind = PaymentKinds.Reversal,
            OriginalPaymentId = first.Id,
            Sequence = 1,
            Method = PaymentMethods.Cash,
            Channel = PaymentChannels.InPerson,
            PaidAt = first.PaidAt,
            Amount = -10m,
            Currency = "CZK",
            AccountingAmount = -10m,
            AccountingCurrency = "CZK",
            RecordedAt = first.RecordedAt,
        });
        await RejectedAsync(host, Confirmation(seller, invoice));

        // Payments made by hand are not limited: many per invoice.
        await SaveAsync(host, Confirmation(seller, invoice, atConfirmation: false));
        await SaveAsync(host, Confirmation(seller, invoice, atConfirmation: false));
    }

    [Fact]
    [Trait("requirement", "P7")]
    [Trait("requirement", "X1")]
    public async Task A_confirmation_delivered_many_times_at_once_records_one_payment_and_opens_one_balance_at_version_one()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, invoice) = await SellerWithInvoiceAsync(host, 100m, paidAtConfirmation: true);
        var unpaid = await InvoiceOfAsync(host, seller, 50m);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => RetriedAsync(host, async h =>
        {
            await using var scope = h.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<PaymentService>();
            await service.HandleInvoiceConfirmedAsync(invoice, new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero), CancellationToken.None);
            await service.HandleInvoiceConfirmedAsync(unpaid, new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero), CancellationToken.None);
            return 0;
        }))));

        var record = Assert.Single(await AllAsync(host));
        Assert.Equal((invoice, true, 121m), (record.InvoiceId, record.RecordedAtConfirmation, record.Amount));
        await using var read = host.CreateAsyncScope();
        var service = read.ServiceProvider.GetRequiredService<PaymentService>();
        var paid = await service.GetBalanceRequiredAsync(invoice, CancellationToken.None);
        Assert.Equal(("paid", 1L), (paid.State, paid.Version));
        var open = await service.GetBalanceRequiredAsync(unpaid, CancellationToken.None);
        Assert.Equal(("unpaid", 1L, 0m), (open.State, open.Version, open.PaidAmount));
    }

    // Two requests that both read the payment as it was before either was saved: one of them loses. The service turns the loss into the conflict a caller repeats.
    private static bool IsLostRace(Exception e) => e is ConcurrencyConflictException or EolentValidationException;

    [Fact]
    [Trait("requirement", "X1")]
    public async Task Refunds_made_at_the_same_time_never_give_back_more_than_was_paid_and_the_losers_that_repeat_are_refused_by_the_amount_left()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, invoice) = await SellerWithInvoiceAsync(host, 100m);
        var withInvoice = await RecordAsync(host, Cash(seller, DateTimeOffset.UtcNow, 100m, invoice));
        var without = await RecordAsync(host, Cash(seller, DateTimeOffset.UtcNow, 100m));

        foreach (var payment in new[] { withInvoice, without })
        {
            // Eight refunds of 30 at once, each repeated in a new scope when it loses the race: three fit into 100, the other five are refused for the amount that is left.
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                try
                {
                    return (Payment?)await RetriedAsync(host, h => RefundAsync(h, payment.Id, 30m));
                }
                catch (EolentValidationException)
                {
                    return null;
                }
            })));

            Assert.Equal(3, results.Count(static r => r is not null));
            var refunds = (await AllAsync(host)).Where(r => r.OriginalPaymentId == payment.Id).ToList();
            Assert.Equal(-90m, refunds.Sum(static r => r.Amount));
            Assert.Equal([1, 2, 3], refunds.Select(static r => r.Sequence!.Value).Order());
        }

        // The balance of the invoice moved once for every record that was saved: the payment and three refunds.
        await using var scope = host.CreateAsyncScope();
        var balance = await scope.ServiceProvider.GetRequiredService<PaymentService>().GetBalanceRequiredAsync(invoice, CancellationToken.None);
        Assert.Equal((10m, 4L), (balance.PaidAmount, balance.Version));
    }

    [Fact]
    [Trait("requirement", "X1")]
    public async Task Two_refunds_made_at_the_same_time_that_together_exceed_the_payment_are_not_both_saved_and_the_loser_is_refused_or_gets_a_conflict()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, _) = await SellerWithInvoiceAsync(host);
        var payment = await RecordAsync(host, Cash(seller, DateTimeOffset.UtcNow, 100m));

        // Two units of work of their own, started together: they may read the payment before either saves (then the database refuses the second one) or one after the other (then the second is refused by the amount left).
        await using var first = host.CreateAsyncScope();
        await using var second = host.CreateAsyncScope();
        var winner = first.ServiceProvider.GetRequiredService<PaymentService>();
        var loser = second.ServiceProvider.GetRequiredService<PaymentService>();
        var both = Task.WhenAll(
            winner.RefundAsync(payment.Id, new RefundPayment(PaymentMethods.BankTransfer, DateTimeOffset.UtcNow, 70m), CancellationToken.None),
            loser.RefundAsync(payment.Id, new RefundPayment(PaymentMethods.BankTransfer, DateTimeOffset.UtcNow, 70m), CancellationToken.None));
        var error = await Record.ExceptionAsync(() => both);

        // Whichever way the two interleaved (the second read the first's refund and was refused, or both read none and the database refused the second), 140 was not given back.
        Assert.NotNull(error);
        Assert.True(IsLostRace(error!), error!.ToString());
        var refunds = (await AllAsync(host)).Where(r => r.Kind == PaymentKinds.Refund).ToList();
        Assert.Equal(-70m, refunds.Sum(static r => r.Amount));
    }

    [Fact]
    [Trait("requirement", "X1")]
    [Trait("requirement", "P2")]
    public async Task Two_reversals_of_one_record_made_at_the_same_time_do_not_both_succeed()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, invoice) = await SellerWithInvoiceAsync(host, 100m);
        var payment = await RecordAsync(host, Cash(seller, DateTimeOffset.UtcNow, 100m, invoice));

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            try
            {
                await ReverseAsync(host, payment.Id);
                return true;
            }
            catch (Exception e) when (IsLostRace(e))
            {
                return false;
            }
        })));

        Assert.Equal(1, outcomes.Count(static ok => ok));
        var reversals = (await AllAsync(host)).Where(r => r.Kind == PaymentKinds.Reversal).ToList();
        Assert.Equal(-100m, Assert.Single(reversals).Amount);
        await using var scope = host.CreateAsyncScope();
        var balance = await scope.ServiceProvider.GetRequiredService<PaymentService>().GetBalanceRequiredAsync(invoice, CancellationToken.None);
        Assert.Equal((0m, "unpaid", 2L), (balance.PaidAmount, balance.State, balance.Version));
    }

    [Fact]
    [Trait("requirement", "X1")]
    [Trait("requirement", "P2")]
    [Trait("requirement", "P3")]
    public async Task A_refund_and_a_reversal_of_the_same_payment_made_at_the_same_time_do_not_both_stand()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, _) = await SellerWithInvoiceAsync(host);
        for (var round = 0; round < 5; round++)
        {
            var payment = await RecordAsync(host, Cash(seller, DateTimeOffset.UtcNow, 100m));
            var attempts = await Task.WhenAll(
                Task.Run(async () => await TryAsync(() => RefundAsync(host, payment.Id, 40m))),
                Task.Run(async () => await TryAsync(() => ReverseAsync(host, payment.Id))));
            Assert.Contains(true, attempts);

            // Never a reversal of a payment with a refund that is not reversed, and never a refund of a payment that was reversed.
            var records = (await AllAsync(host)).Where(r => r.OriginalPaymentId == payment.Id).ToList();
            Assert.False(records.Any(static r => r.Kind == PaymentKinds.Refund) && records.Any(static r => r.Kind == PaymentKinds.Reversal), "a refund and a reversal of the same payment both stand");
        }

        static async Task<bool> TryAsync(Func<Task<Payment>> work)
        {
            try
            {
                await work();
                return true;
            }
            catch (Exception e) when (IsLostRace(e))
            {
                return false;
            }
        }
    }

    [Fact]
    [Trait("requirement", "X1")]
    [Trait("requirement", "B1")]
    public async Task Records_of_one_invoice_made_at_the_same_time_each_move_the_balance_by_one_version_also_the_first_one_that_opens_it()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, invoice) = await SellerWithInvoiceAsync(host, 1000m);

        // Ten payments at once, with no balance yet: one opens it at version 1, the others lose and repeat.
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => RetriedAsync(host, h => RecordAsync(h, Cash(seller, DateTimeOffset.UtcNow, 10m, invoice))))));

        await using var scope = host.CreateAsyncScope();
        var balance = await scope.ServiceProvider.GetRequiredService<PaymentService>().GetBalanceRequiredAsync(invoice, CancellationToken.None);
        Assert.Equal((100m, 10L, "partlyPaid", 1110m), (balance.PaidAmount, balance.Version, balance.State, balance.Outstanding));
        Assert.Equal(10, (await AllAsync(host)).Count);
    }

    [Fact]
    [Trait("requirement", "X1")]
    [Trait("requirement", "B1")]
    public async Task A_balance_changed_by_another_unit_of_work_since_it_was_read_is_a_concurrency_conflict()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, invoice) = await SellerWithInvoiceAsync(host, 100m);
        await RecordAsync(host, Cash(seller, DateTimeOffset.UtcNow, 10m, invoice));

        await using var first = host.CreateAsyncScope();
        await using var second = host.CreateAsyncScope();
        var a = await first.ServiceProvider.GetRequiredService<IPaymentBalanceStore>().FindForUpdateAsync(invoice, CancellationToken.None);
        var b = await second.ServiceProvider.GetRequiredService<IPaymentBalanceStore>().FindForUpdateAsync(invoice, CancellationToken.None);
        a!.Apply(5m, DateTimeOffset.UtcNow);
        b!.Apply(7m, DateTimeOffset.UtcNow);
        await first.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None));

        await using var scope = host.CreateAsyncScope();
        var balance = await scope.ServiceProvider.GetRequiredService<PaymentService>().GetBalanceRequiredAsync(invoice, CancellationToken.None);
        Assert.Equal((15m, 2L), (balance.PaidAmount, balance.Version));
    }

    [Fact]
    [Trait("requirement", "P5")]
    [Trait("requirement", "B3")]
    public async Task Balances_are_stored_with_two_decimals_listed_by_invoice_in_both_directions_and_filtered_by_state_and_invoice()
    {
        using var host = Host(Guid.NewGuid().ToString());
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, partly) = await SellerWithInvoiceAsync(host, 100m);
        var paid = await InvoiceOfAsync(host, seller, 10m);
        var over = await InvoiceOfAsync(host, seller, 10m);
        await RecordAsync(host, Cash(seller, DateTimeOffset.UtcNow, 33.33m, partly));
        await RecordAsync(host, Cash(seller, DateTimeOffset.UtcNow, 12.10m, paid));
        await RecordAsync(host, Cash(seller, DateTimeOffset.UtcNow, 12.11m, over));

        await using var scope = host.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<PaymentService>();
        var read = await service.GetBalanceRequiredAsync(partly, CancellationToken.None);
        Assert.Equal((121m, 33.33m, 87.67m, "partlyPaid", 1L, "CZK"), (read.GrandTotal, read.PaidAmount, read.Outstanding, read.State, read.Version, read.Currency));
        Assert.Equal("paid", (await service.GetBalanceRequiredAsync(paid, CancellationToken.None)).State);
        Assert.Equal("overpaid", (await service.GetBalanceRequiredAsync(over, CancellationToken.None)).State);
        await Assert.ThrowsAsync<EolentException>(() => service.GetBalanceRequiredAsync(Guid.NewGuid(), CancellationToken.None));

        async Task<List<Guid>> PagesAsync(bool descending, BalanceFilter filter)
        {
            var ids = new List<Guid>();
            BalancePosition? after = null;
            while (true)
            {
                var page = await service.ListBalancesAsync(2, after, descending, filter, CancellationToken.None);
                ids.AddRange(page.Items.Select(static b => b.InvoiceId));
                if (!page.HasMore)
                {
                    return ids;
                }

                after = new BalancePosition(page.Items[^1].InvoiceId);
            }
        }

        var ascending = await PagesAsync(false, new BalanceFilter());
        Assert.Equal(new[] { partly, paid, over }.Order(), ascending.Order());
        Assert.Equal(ascending.AsEnumerable().Reverse(), await PagesAsync(true, new BalanceFilter()));
        Assert.Equal([paid], await PagesAsync(false, new BalanceFilter(State: "paid")));
        Assert.Equal([over], await PagesAsync(false, new BalanceFilter(State: "overpaid")));
        Assert.Equal([partly], await PagesAsync(false, new BalanceFilter(InvoiceId: partly)));
        Assert.Empty(await PagesAsync(false, new BalanceFilter(State: "unpaid")));
        Assert.Equal(3, await service.CountBalancesAsync(new BalanceFilter(), CancellationToken.None));
        Assert.Equal(1, await service.CountBalancesAsync(new BalanceFilter(State: "partlyPaid"), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "K1")]
    [Trait("requirement", "X2")]
    public async Task The_contracts_read_records_and_balances_of_the_tenant_only()
    {
        using var host = Host(Guid.NewGuid().ToString());
        Guid seller, invoice;
        Payment payment;
        using (AmbientTenantContext.Use(TenantA))
        {
            (seller, invoice) = await SellerWithInvoiceAsync(host, 100m);
            payment = await RecordAsync(host, Cash(seller, DateTimeOffset.UtcNow, 50m, invoice));
            await RefundAsync(host, payment.Id, 20m);
            await using var scope = host.CreateAsyncScope();
            var lookup = scope.ServiceProvider.GetRequiredService<IPaymentLookup>();
            Assert.Equal(payment.Id, (await lookup.GetAsync(payment.Id, CancellationToken.None))!.Id);
            Assert.Equal(2, (await lookup.ListByInvoiceAsync(invoice, CancellationToken.None)).Count);
            var balances = scope.ServiceProvider.GetRequiredService<IPaymentBalanceLookup>();
            Assert.Equal((30m, 2L), ((await balances.GetAsync(invoice, CancellationToken.None))!.PaidAmount, (await balances.GetAsync(invoice, CancellationToken.None))!.Version));
            Assert.Single(await balances.GetManyAsync([invoice, Guid.NewGuid()], CancellationToken.None));
        }

        using (AmbientTenantContext.Use(TenantB))
        {
            await using var scope = host.CreateAsyncScope();
            var lookup = scope.ServiceProvider.GetRequiredService<IPaymentLookup>();
            Assert.Null(await lookup.GetAsync(payment.Id, CancellationToken.None));
            Assert.Empty(await lookup.ListByInvoiceAsync(invoice, CancellationToken.None));
            var balances = scope.ServiceProvider.GetRequiredService<IPaymentBalanceLookup>();
            Assert.Null(await balances.GetAsync(invoice, CancellationToken.None));
            Assert.Empty(await balances.GetManyAsync([invoice], CancellationToken.None));
        }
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
