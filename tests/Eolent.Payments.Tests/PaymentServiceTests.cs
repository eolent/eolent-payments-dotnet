using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Payments.Application;
using Eolent.Payments.Contracts;
using Eolent.Payments.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.Payments.Tests;

/// <summary>The use case of recording a payment, with the store, the lookups of Invoicing and the settings replaced by lists in memory. Each test names the PRD requirement it proves.</summary>
public sealed class PaymentServiceTests
{
    private static readonly Guid Seller = Guid.Parse("a1111111-0000-4000-8000-000000000001");
    private static readonly Guid OtherSeller = Guid.Parse("a1111111-0000-4000-8000-000000000002");
    private static readonly Guid User = Guid.Parse("a0000000-0000-4000-8000-0000000000aa");
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

    internal sealed class Payments : IPaymentStore
    {
        public List<Payment> Rows { get; } = [];

        public Task<Payment?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.Id == id));

        public Task<PaymentPage> ListAsync(int limit, PaymentPosition? after, bool descending, PaymentFilter filter, CancellationToken cancellationToken)
            => Task.FromResult(new PaymentPage([.. Rows.Take(limit)], Rows.Count > limit));

        public Task<int> CountAsync(PaymentFilter filter, CancellationToken cancellationToken) => Task.FromResult(Rows.Count);

        public void Add(Payment payment) => Rows.Add(payment);

        public Task<bool> HasConfirmationRecordAsync(Guid invoiceId, CancellationToken cancellationToken) => Task.FromResult(Rows.Any(r => r.InvoiceId == invoiceId && r.RecordedAtConfirmation));

        public Task<IReadOnlyList<Payment>> ListPointingAtAsync(IReadOnlyCollection<Guid> originalIds, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Payment>>([.. Rows.Where(r => r.OriginalPaymentId is { } o && originalIds.Contains(o)).OrderBy(static r => r.Sequence)]);
    }

    internal sealed class Balances : IPaymentBalanceStore
    {
        public List<PaymentBalance> Rows { get; } = [];

        public Task<PaymentBalance?> FindForUpdateAsync(Guid invoiceId, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(r => r.InvoiceId == invoiceId));

        public Task<PaymentBalance?> GetAsync(Guid invoiceId, CancellationToken cancellationToken) => FindForUpdateAsync(invoiceId, cancellationToken);

        public Task<IReadOnlyList<PaymentBalance>> GetManyAsync(IReadOnlyCollection<Guid> invoiceIds, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PaymentBalance>>([.. Rows.Where(r => invoiceIds.Contains(r.InvoiceId))]);

        public Task<BalancePage> ListAsync(int limit, BalancePosition? after, bool descending, BalanceFilter filter, CancellationToken cancellationToken)
            => Task.FromResult(new BalancePage([.. Rows.Take(limit)], Rows.Count > limit));

        public Task<int> CountAsync(BalanceFilter filter, CancellationToken cancellationToken) => Task.FromResult(Rows.Count);

        public void Add(PaymentBalance balance) => Rows.Add(balance);
    }

    private sealed class Invoices : IInvoiceLookup
    {
        public Dictionary<Guid, InvoiceInfo> Rows { get; } = [];

        public Task<InvoiceInfo?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.GetValueOrDefault(id));

        public Task<IReadOnlyList<InvoiceInfo>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<InvoiceInfo>>([.. ids.Where(Rows.ContainsKey).Select(id => Rows[id])]);

        public Task<IReadOnlyList<InvoiceInfo>> SearchAsync(string documentNumber, int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<InvoiceInfo>>([]);

        public Task<IReadOnlyList<InvoiceInfo>> ListByTaxPointAsync(DateOnly firstDay, DateOnly lastDay, int limit, Guid? after, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<InvoiceInfo>>([]);
    }

    private sealed class Sellers : ISellerLookup
    {
        public Dictionary<Guid, SellerInfo> Rows { get; } = [];

        public Task<SellerInfo?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.GetValueOrDefault(id));
    }

    /// <summary>The settings of the module with the declared defaults of the PRD (section 9) and the values a test sets.</summary>
    private sealed class Settings : ISettings
    {
        public Dictionary<string, string> Values { get; } = [];

        public Task<T> GetAsync<T>(string name, SettingContext? context = null, CancellationToken cancellationToken = default)
        {
            var declared = name switch
            {
                "Payments.DefaultChannel.Cash" => "inPerson",
                "Payments.DefaultChannel.BankTransfer" => "remote",
                _ when name.StartsWith(PaymentsSettings.DefaultChannelPrefix, StringComparison.Ordinal) => "none",
                _ => throw new InvalidOperationException(name + " is not declared"),
            };
            return Task.FromResult((T)(object)Values.GetValueOrDefault(name, declared));
        }

        public Task<T?> GetAtLevelAsync<T>(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default)
            where T : struct => throw new NotSupportedException();

        public Task<string?> GetStringAtLevelAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task SetAsync(string name, SettingLevel level, object value, SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RemoveAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SettingState> GetStateAsync(string name, SettingLevel level, SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>The events a unit of work publishes, kept as the type, the data and the subject; nothing is built or checked against a manifest here.</summary>
    internal sealed class Events : IOutbox
    {
        public List<(string Type, object Data, string? Subject)> Published { get; } = [];

        public IReadOnlyList<EventEnvelope> Pending => [];

        public IReadOnlyList<DeferredEvent> Deferred => [];

        public void Add(EventEnvelope envelope) => throw new NotSupportedException();

        public EventEnvelope Publish<T>(string type, T data, string? subject = null)
            where T : notnull
        {
            Published.Add((type, data, subject));
            return null!;
        }

        public Guid PublishAfterNumbering<T>(string type, Func<T> data, string? subject = null)
            where T : notnull => throw new NotSupportedException();

        public void Clear() => Published.Clear();

        public IEnumerable<T> Of<T>(string type) => Published.Where(p => p.Type == type).Select(static p => (T)p.Data);
    }

    private sealed class Unit : IUnitOfWork
    {
        public int Commits { get; private set; }

        public Exception? Fail { get; set; }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            if (Fail is not null)
            {
                return Task.FromException(Fail);
            }

            Commits++;
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Ids : IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    private sealed class Fixture
    {
        public Payments Store { get; } = new();

        public Balances Balances { get; } = new();

        public Invoices Invoices { get; } = new();

        public Sellers Sellers { get; } = new();

        public Settings Settings { get; } = new();

        public Unit Unit { get; } = new();

        public Events Outbox { get; } = new();

        public FixedTime Time { get; } = new(Now);

        public Fixture()
        {
            Sellers.Rows[Seller] = new SellerInfo(Seller, "CZK", true);
            Sellers.Rows[OtherSeller] = new SellerInfo(OtherSeller, "CZK", false);
        }

        public PaymentService Service => new(Store, Balances, Invoices, Sellers, Settings, Unit, new Ids(), Time, new AmbientCaller(), Outbox);

        public InvoiceInfo AddInvoice(Guid? id = null, Guid? seller = null, string currency = "CZK", string accounting = "CZK", decimal rate = 1m, decimal grandTotal = 121m)
        {
            var invoice = new InvoiceInfo(id ?? Guid.NewGuid(), "20260001", seller ?? Seller, Guid.NewGuid(), currency, accounting, new DateOnly(2026, 12, 1), new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 15), false, rate, 100m, grandTotal, 100m * rate, grandTotal * rate, [], "{}", "bankTransfer", false);
            Invoices.Rows[invoice.Id] = invoice;
            return invoice;
        }
    }

    private static RecordPayment Cash(DateTimeOffset? paidAt = null, decimal amount = 100m, Guid? invoice = null, string currency = "CZK", Guid? seller = null)
        => new(seller ?? Seller, PaymentMethods.Cash, paidAt ?? Now, amount, currency, invoice);

    private static async Task<EolentValidationException> RefusedAsync(Task<Payment> call)
    {
        var error = await Assert.ThrowsAsync<EolentValidationException>(() => call);
        Assert.NotEmpty(error.Items);
        return error;
    }

    [Fact]
    [Trait("requirement", "R1")]
    public async Task A_payment_without_an_invoice_is_recorded_for_an_active_seller_with_the_kind_payment_and_a_positive_amount()
    {
        var fixture = new Fixture();
        using var caller = AmbientCaller.Use(new Caller(PrincipalKind.User, User, Guid.NewGuid()));
        var payment = await fixture.Service.RecordAsync(Cash(amount: 250.50m) with { LocationCode = " shop-1 ", Note = "  " }, CancellationToken.None);

        Assert.Equal((Seller, PaymentKinds.Payment, "cash", 250.50m, "CZK", 250.50m, "CZK"), (payment.SellerId, payment.Kind, payment.Method, payment.Amount, payment.Currency, payment.AccountingAmount, payment.AccountingCurrency));
        Assert.Equal(("shop-1", null, false, User, Now), (payment.LocationCode, payment.Note, payment.RecordedAtConfirmation, payment.RecordedBy, payment.RecordedAt));
        Assert.Null(payment.InvoiceId);
        Assert.Null(payment.OriginalPaymentId);
        Assert.Same(payment, Assert.Single(fixture.Store.Rows));
        Assert.Equal(1, fixture.Unit.Commits);
    }

    [Fact]
    [Trait("requirement", "R1")]
    public async Task Without_an_invoice_the_seller_must_exist_and_be_active()
    {
        var fixture = new Fixture();
        var unknown = await RefusedAsync(fixture.Service.RecordAsync(Cash(seller: Guid.NewGuid()), CancellationToken.None));
        Assert.Equal(PaymentErrors.SellerNotFound, Assert.Single(unknown.Items).Code);
        var inactive = await RefusedAsync(fixture.Service.RecordAsync(Cash(seller: OtherSeller), CancellationToken.None));
        Assert.Equal(PaymentErrors.SellerNotActive, Assert.Single(inactive.Items).Code);
        Assert.Empty(fixture.Store.Rows);
    }

    [Theory]
    [Trait("requirement", "R1")]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10.001)]
    public async Task The_amount_is_greater_than_zero_and_has_no_more_than_two_decimals(double amount)
    {
        var fixture = new Fixture();
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash(amount: (decimal)amount), CancellationToken.None));
        Assert.Contains(error.Items, static i => i.BodyPath == "/amount");
        Assert.Empty(fixture.Store.Rows);
    }

    [Theory]
    [Trait("requirement", "R1")]
    [InlineData("czk")]
    [InlineData("CZKK")]
    [InlineData(null)]
    public async Task The_currency_is_an_upper_case_ISO_code(string? currency)
    {
        var fixture = new Fixture();
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash() with { Currency = currency }, CancellationToken.None));
        Assert.Contains(error.Items, static i => i.BodyPath == "/currency");
    }

    [Fact]
    [Trait("requirement", "R1")]
    public async Task The_method_must_be_one_of_the_list_and_the_seller_and_paidAt_are_required()
    {
        var fixture = new Fixture();
        var error = await RefusedAsync(fixture.Service.RecordAsync(new RecordPayment(null, "gold", null, 1m, "CZK"), CancellationToken.None));
        Assert.Equal(["/method", "/paidAt", "/sellerId"], error.Items.Select(static i => i.BodyPath!).Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("requirement", "R2")]
    public async Task PaidAt_may_be_in_the_past_and_up_to_five_minutes_ahead_and_is_kept_in_UTC()
    {
        var fixture = new Fixture();
        var past = await fixture.Service.RecordAsync(Cash(new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(2))), CancellationToken.None);
        Assert.Equal((new DateTimeOffset(2020, 1, 2, 1, 4, 5, TimeSpan.Zero), TimeSpan.Zero), (past.PaidAt, past.PaidAt.Offset));

        var ahead = await fixture.Service.RecordAsync(Cash(Now.AddMinutes(5).ToOffset(TimeSpan.FromHours(-3))), CancellationToken.None);
        Assert.Equal(Now.AddMinutes(5), ahead.PaidAt);
        Assert.Equal(TimeSpan.Zero, ahead.PaidAt.Offset);
    }

    [Fact]
    [Trait("requirement", "R2")]
    public async Task PaidAt_more_than_five_minutes_in_the_future_is_refused()
    {
        var fixture = new Fixture();
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash(Now.AddMinutes(5).AddSeconds(1)), CancellationToken.None));
        var item = Assert.Single(error.Items);
        Assert.Equal((PaymentErrors.PaidAtInFuture, "/paidAt"), (item.Code, item.BodyPath));
        Assert.Empty(fixture.Store.Rows);
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task A_payment_for_a_confirmed_invoice_takes_its_number_and_its_accounting_currency()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice();
        var payment = await fixture.Service.RecordAsync(Cash(amount: 60m, invoice: invoice.Id), CancellationToken.None);
        Assert.Equal((invoice.Id, "20260001", "CZK"), (payment.InvoiceId, payment.InvoiceNumber, payment.AccountingCurrency));
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task An_invoice_that_is_not_confirmed_or_not_there_cannot_be_paid()
    {
        var fixture = new Fixture();
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash(invoice: Guid.NewGuid()), CancellationToken.None));
        var item = Assert.Single(error.Items);
        Assert.Equal((PaymentErrors.InvoiceNotConfirmed, "/invoiceId"), (item.Code, item.BodyPath));
        Assert.Empty(fixture.Store.Rows);
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task The_payment_belongs_to_the_seller_of_the_invoice()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(seller: OtherSeller);
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash(invoice: invoice.Id), CancellationToken.None));
        Assert.Equal(PaymentErrors.SellerMismatch, Assert.Single(error.Items).Code);
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task The_payment_is_in_the_currency_of_the_invoice()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(currency: "EUR", accounting: "CZK", rate: 25m);
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash(invoice: invoice.Id, currency: "CZK"), CancellationToken.None));
        Assert.Equal(PaymentErrors.CurrencyMismatch, Assert.Single(error.Items).Code);
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task A_payment_is_for_one_invoice_or_for_none()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice();
        var for_one = await fixture.Service.RecordAsync(Cash(invoice: invoice.Id), CancellationToken.None);
        var for_none = await fixture.Service.RecordAsync(Cash(), CancellationToken.None);
        Assert.Equal([invoice.Id, null], new Guid?[] { for_one.InvoiceId, for_none.InvoiceId });
    }

    [Theory]
    [Trait("requirement", "R3")]
    [InlineData("0.01", "24.5", "0.25")]
    [InlineData("10", "25.455", "254.55")]
    [InlineData("10.10", "25", "252.50")]
    [InlineData("1.01", "0.5", "0.51")]
    public async Task The_accounting_amount_is_the_amount_times_the_rate_rounded_half_away_from_zero(string amount, string rate, string expected)
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(currency: "EUR", accounting: "CZK", rate: decimal.Parse(rate, System.Globalization.CultureInfo.InvariantCulture));
        var payment = await fixture.Service.RecordAsync(Cash(amount: decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), invoice: invoice.Id, currency: "EUR"), CancellationToken.None);
        Assert.Equal((decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), "CZK"), (payment.AccountingAmount, payment.AccountingCurrency));
    }

    [Fact]
    [Trait("requirement", "R3")]
    public async Task Without_an_invoice_in_another_currency_the_caller_states_the_accounting_amount()
    {
        var fixture = new Fixture();
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash(currency: "EUR"), CancellationToken.None));
        Assert.Equal((PaymentErrors.AccountingAmountRequired, "/accountingAmount"), (Assert.Single(error.Items).Code, Assert.Single(error.Items).BodyPath));

        var stated = await fixture.Service.RecordAsync(Cash(amount: 10m, currency: "EUR") with { AccountingAmount = 252.5m }, CancellationToken.None);
        Assert.Equal((252.5m, "CZK", 10m, "EUR"), (stated.AccountingAmount, stated.AccountingCurrency, stated.Amount, stated.Currency));
    }

    [Fact]
    [Trait("requirement", "R3")]
    public async Task Without_an_invoice_in_the_accounting_currency_the_accounting_amount_is_the_amount()
    {
        var fixture = new Fixture();
        var payment = await fixture.Service.RecordAsync(Cash(amount: 99.99m), CancellationToken.None);
        Assert.Equal(99.99m, payment.AccountingAmount);
    }

    [Theory]
    [Trait("requirement", "H1")]
    [InlineData("cash", "inPerson")]
    [InlineData("bankTransfer", "remote")]
    public async Task A_request_without_a_channel_gets_the_default_of_its_method(string method, string expected)
    {
        var fixture = new Fixture();
        var payment = await fixture.Service.RecordAsync(Cash() with { Method = method }, CancellationToken.None);
        Assert.Equal(expected, payment.Channel);
    }

    [Theory]
    [Trait("requirement", "H1")]
    [InlineData("qrPayment")]
    [InlineData("card")]
    [InlineData("cashOnDelivery")]
    [InlineData("voucher")]
    [InlineData("cheque")]
    [InlineData("virtualAsset")]
    [InlineData("offset")]
    [InlineData("other")]
    public async Task The_other_methods_have_no_default_and_a_request_without_a_channel_is_refused(string method)
    {
        var fixture = new Fixture();
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash() with { Method = method }, CancellationToken.None));
        var item = Assert.Single(error.Items);
        Assert.Equal((PaymentErrors.ChannelRequired, "/channel"), (item.Code, item.BodyPath));

        var stated = await fixture.Service.RecordAsync(Cash() with { Method = method, Channel = PaymentChannels.PostalCollection }, CancellationToken.None);
        Assert.Equal(PaymentChannels.PostalCollection, stated.Channel);
    }

    [Fact]
    [Trait("requirement", "H1")]
    public async Task A_stated_channel_wins_over_the_default_and_an_unknown_channel_is_refused()
    {
        var fixture = new Fixture();
        Assert.Equal("remote", (await fixture.Service.RecordAsync(Cash() with { Channel = "remote" }, CancellationToken.None)).Channel);
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash() with { Channel = "onTheMoon" }, CancellationToken.None));
        Assert.Contains(error.Items, static i => i.BodyPath == "/channel");
    }

    [Fact]
    [Trait("requirement", "H2")]
    public async Task The_tenant_changes_the_default_of_a_method_and_none_removes_it()
    {
        var fixture = new Fixture();
        fixture.Settings.Values["Payments.DefaultChannel.Card"] = "inPerson";
        fixture.Settings.Values["Payments.DefaultChannel.Cash"] = "none";
        Assert.Equal("inPerson", (await fixture.Service.RecordAsync(Cash() with { Method = "card" }, CancellationToken.None)).Channel);
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash(), CancellationToken.None));
        Assert.Equal(PaymentErrors.ChannelRequired, Assert.Single(error.Items).Code);

        // Clearing the setting brings back the declared default.
        fixture.Settings.Values.Clear();
        Assert.Equal("inPerson", (await fixture.Service.RecordAsync(Cash(), CancellationToken.None)).Channel);
    }

    [Theory]
    [Trait("requirement", "H2")]
    [InlineData("banana")]
    [InlineData("INPERSON")]
    [InlineData("")]
    [InlineData(" remote")]
    public async Task A_value_that_is_not_a_channel_is_read_as_none_and_never_recorded_as_a_channel(string value)
    {
        var fixture = new Fixture();
        fixture.Settings.Values["Payments.DefaultChannel.Cash"] = value;
        Assert.Null(await fixture.Service.DefaultChannelAsync("cash", CancellationToken.None));
        var error = await RefusedAsync(fixture.Service.RecordAsync(Cash(), CancellationToken.None));
        Assert.Equal(PaymentErrors.ChannelRequired, Assert.Single(error.Items).Code);
        Assert.Empty(fixture.Store.Rows);
    }

    [Fact]
    [Trait("requirement", "H2")]
    public async Task A_change_of_a_default_applies_to_later_records_only()
    {
        var fixture = new Fixture();
        var before = await fixture.Service.RecordAsync(Cash(), CancellationToken.None);
        fixture.Settings.Values["Payments.DefaultChannel.Cash"] = "remote";
        var after = await fixture.Service.RecordAsync(Cash(), CancellationToken.None);
        Assert.Equal(("inPerson", "remote"), (before.Channel, after.Channel));
        Assert.Equal("inPerson", fixture.Store.Rows[0].Channel);
    }

    [Fact]
    [Trait("requirement", "H1")]
    public void Every_method_has_a_setting_suffix_that_is_its_name_in_PascalCase()
    {
        Assert.Equal(["BankTransfer", "QrPayment", "Cash", "Card", "CashOnDelivery", "Voucher", "Cheque", "VirtualAsset", "Offset", "Other"], PaymentMethods.All.Select(PaymentMethods.SettingSuffix));
        Assert.Equal("Payments.DefaultChannel.", PaymentsSettings.DefaultChannelPrefix);
    }

    // The first sentence of P2: a record is never changed.
    [Fact]
    [Trait("requirement", "P2")]
    public async Task A_recorded_payment_has_no_public_setter_so_it_cannot_be_changed()
    {
        var fixture = new Fixture();
        var payment = await fixture.Service.RecordAsync(Cash(), CancellationToken.None);
        var settable = typeof(Payment).GetProperties().Where(static p => p.SetMethod is { IsPublic: true } set && !set.ReturnParameter.GetRequiredCustomModifiers().Any(static m => m.Name == "IsExternalInit")).Select(static p => p.Name);
        Assert.Equal(["TenantId"], settable);
        Assert.Equal(payment.Id, (await fixture.Service.GetRequiredAsync(payment.Id, CancellationToken.None)).Id);
        await Assert.ThrowsAsync<EolentException>(() => fixture.Service.GetRequiredAsync(Guid.NewGuid(), CancellationToken.None));
    }

    private static async Task<Payment> PaidAsync(Fixture fixture, decimal amount = 100m, Guid? invoice = null, string method = PaymentMethods.Cash)
        => await fixture.Service.RecordAsync(new RecordPayment(Seller, method, Now, amount, "CZK", invoice, LocationCode: "shop-1", RegisterCode: "reg-2", ReceiptNumber: "r-3"), CancellationToken.None);

    private static RefundPayment Refund(decimal amount, string method = PaymentMethods.BankTransfer, DateTimeOffset? paidAt = null, string? channel = null)
        => new(method, paidAt ?? Now.AddMinutes(1), amount, channel);

    private static ReversePayment Reverse(string? note = null) => new(Now.AddMinutes(2), note);

    private static async Task<EolentValidationException> RefusedAsync(Task call)
    {
        var error = await Assert.ThrowsAsync<EolentValidationException>(() => call);
        Assert.NotEmpty(error.Items);
        return error;
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_refund_has_its_own_method_channel_and_time_and_takes_the_currency_invoice_and_seller_of_the_payment()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 100m);
        var payment = await PaidAsync(fixture, 100m, invoice.Id);
        var refund = await fixture.Service.RefundAsync(payment.Id, Refund(30.50m, channel: "remote") with { Note = "  sorry " }, CancellationToken.None);

        Assert.Equal((PaymentKinds.Refund, payment.Id, 1, -30.50m, -30.50m), (refund.Kind, refund.OriginalPaymentId, refund.Sequence, refund.Amount, refund.AccountingAmount));
        Assert.Equal(("bankTransfer", "remote", Now.AddMinutes(1)), (refund.Method, refund.Channel, refund.PaidAt));
        Assert.Equal((Seller, invoice.Id, "20260001", "CZK", "CZK"), (refund.SellerId, refund.InvoiceId, refund.InvoiceNumber, refund.Currency, refund.AccountingCurrency));
        Assert.Equal(("sorry", false), (refund.Note, refund.RecordedAtConfirmation));
        Assert.Null(refund.LocationCode);
        Assert.Equal(2, fixture.Store.Rows.Count);
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_refund_without_a_channel_gets_the_default_of_its_method_and_a_method_without_one_is_refused()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture);
        Assert.Equal("remote", (await fixture.Service.RefundAsync(payment.Id, Refund(1m), CancellationToken.None)).Channel);
        var error = await RefusedAsync(fixture.Service.RefundAsync(payment.Id, Refund(1m, PaymentMethods.Card), CancellationToken.None));
        Assert.Contains(error.Items, static i => i.Code == PaymentErrors.ChannelRequired);
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_refund_gives_back_at_most_the_payment_minus_its_refunds_that_are_not_reversed()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture, 100m);
        await fixture.Service.RefundAsync(payment.Id, Refund(60m), CancellationToken.None);
        var over = await RefusedAsync(fixture.Service.RefundAsync(payment.Id, Refund(40.01m), CancellationToken.None));
        var item = Assert.Single(over.Items);
        Assert.Equal((PaymentErrors.RefundExceedsPayment, "/amount"), (item.Code, item.BodyPath));
        Assert.Equal(40m, item.Arguments!["refundable"]);

        var second = await fixture.Service.RefundAsync(payment.Id, Refund(40m), CancellationToken.None);
        Assert.Equal(2, second.Sequence);
        await RefusedAsync(fixture.Service.RefundAsync(payment.Id, Refund(0.01m), CancellationToken.None));

        // A refund that was reversed no longer counts: its amount can be given back again.
        var first = fixture.Store.Rows.Single(r => r.Kind == PaymentKinds.Refund && r.Amount == -60m);
        await fixture.Service.ReverseAsync(first.Id, Reverse(), CancellationToken.None);
        var again = await fixture.Service.RefundAsync(payment.Id, Refund(60m), CancellationToken.None);
        Assert.Equal(3, again.Sequence);
        await RefusedAsync(fixture.Service.RefundAsync(payment.Id, Refund(0.01m), CancellationToken.None));
    }

    [Theory]
    [Trait("requirement", "P3")]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(1.001)]
    public async Task The_amount_of_a_refund_is_positive_with_at_most_two_decimals(double amount)
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture);
        var error = await RefusedAsync(fixture.Service.RefundAsync(payment.Id, Refund((decimal)amount), CancellationToken.None));
        Assert.Contains(error.Items, static i => i.BodyPath == "/amount");
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_reversed_payment_cannot_be_refunded_and_a_refund_or_a_reversal_is_not_refunded()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture);
        var refund = await fixture.Service.RefundAsync(payment.Id, Refund(10m), CancellationToken.None);
        Assert.Equal(PaymentErrors.RefundOfNonPayment, Assert.Single((await RefusedAsync(fixture.Service.RefundAsync(refund.Id, Refund(1m), CancellationToken.None))).Items).Code);
        var reversalOfRefund = await fixture.Service.ReverseAsync(refund.Id, Reverse(), CancellationToken.None);
        Assert.Equal(PaymentErrors.RefundOfNonPayment, Assert.Single((await RefusedAsync(fixture.Service.RefundAsync(reversalOfRefund.Id, Refund(1m), CancellationToken.None))).Items).Code);

        await fixture.Service.ReverseAsync(payment.Id, Reverse(), CancellationToken.None);
        Assert.Equal(PaymentErrors.PaymentReversed, Assert.Single((await RefusedAsync(fixture.Service.RefundAsync(payment.Id, Refund(1m), CancellationToken.None))).Items).Code);
        await Assert.ThrowsAsync<EolentException>(() => fixture.Service.RefundAsync(Guid.NewGuid(), Refund(1m), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task The_accounting_amount_of_a_refund_follows_the_rate_of_the_invoice_or_the_part_of_the_payment_it_gives_back()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(currency: "EUR", rate: 24.5m, grandTotal: 100m);
        var onInvoice = await fixture.Service.RecordAsync(new RecordPayment(Seller, PaymentMethods.Cash, Now, 100m, "EUR", invoice.Id), CancellationToken.None);
        Assert.Equal(-0.25m, (await fixture.Service.RefundAsync(onInvoice.Id, Refund(0.01m), CancellationToken.None)).AccountingAmount);

        var free = await fixture.Service.RecordAsync(new RecordPayment(Seller, PaymentMethods.Cash, Now, 200m, "EUR", AccountingAmount: 5000m), CancellationToken.None);
        Assert.Equal(-1250m, (await fixture.Service.RefundAsync(free.Id, Refund(50m), CancellationToken.None)).AccountingAmount);
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task The_paid_at_of_a_refund_is_never_more_than_five_minutes_ahead()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture);
        var error = await RefusedAsync(fixture.Service.RefundAsync(payment.Id, Refund(1m, paidAt: Now.AddMinutes(6)), CancellationToken.None));
        Assert.Contains(error.Items, static i => i.Code == PaymentErrors.PaidAtInFuture);
        await fixture.Service.RefundAsync(payment.Id, Refund(1m, paidAt: Now.AddMinutes(4)), CancellationToken.None);
    }

    [Fact]
    [Trait("requirement", "P2")]
    public async Task A_reversal_has_the_full_amount_with_the_sign_flipped_and_takes_the_method_channel_location_and_register_of_the_original()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture, 100m);
        var reversal = await fixture.Service.ReverseAsync(payment.Id, Reverse("typo"), CancellationToken.None);

        Assert.Equal((PaymentKinds.Reversal, payment.Id, 1, -100m, -100m), (reversal.Kind, reversal.OriginalPaymentId, reversal.Sequence, reversal.Amount, reversal.AccountingAmount));
        Assert.Equal(("cash", "inPerson", "shop-1", "reg-2", Now.AddMinutes(2)), (reversal.Method, reversal.Channel, reversal.LocationCode, reversal.RegisterCode, reversal.PaidAt));
        Assert.Equal((Seller, "CZK", "typo", false), (reversal.SellerId, reversal.Currency, reversal.Note, reversal.RecordedAtConfirmation));
        Assert.Null(reversal.ReceiptNumber);
    }

    [Fact]
    [Trait("requirement", "P2")]
    public async Task The_reversal_of_a_refund_adds_what_the_refund_took()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture, 100m);
        var refund = await fixture.Service.RefundAsync(payment.Id, Refund(30m, PaymentMethods.Card, channel: "remote"), CancellationToken.None);
        var reversal = await fixture.Service.ReverseAsync(refund.Id, Reverse(), CancellationToken.None);
        Assert.Equal((30m, 30m, refund.Id, "card", "remote"), (reversal.Amount, reversal.AccountingAmount, reversal.OriginalPaymentId, reversal.Method, reversal.Channel));
    }

    [Fact]
    [Trait("requirement", "P2")]
    public async Task A_reversal_is_not_reversed_and_a_record_is_reversed_at_most_once()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture);
        var reversal = await fixture.Service.ReverseAsync(payment.Id, Reverse(), CancellationToken.None);
        Assert.Equal(PaymentErrors.ReversalOfReversal, Assert.Single((await RefusedAsync(fixture.Service.ReverseAsync(reversal.Id, Reverse(), CancellationToken.None))).Items).Code);
        Assert.Equal(PaymentErrors.AlreadyReversed, Assert.Single((await RefusedAsync(fixture.Service.ReverseAsync(payment.Id, Reverse(), CancellationToken.None))).Items).Code);
        await Assert.ThrowsAsync<EolentException>(() => fixture.Service.ReverseAsync(Guid.NewGuid(), Reverse(), CancellationToken.None));
        Assert.Equal(2, fixture.Store.Rows.Count);
    }

    [Fact]
    [Trait("requirement", "P2")]
    public async Task A_payment_with_refunds_that_are_not_reversed_cannot_be_reversed_until_they_are()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture);
        var first = await fixture.Service.RefundAsync(payment.Id, Refund(10m), CancellationToken.None);
        var second = await fixture.Service.RefundAsync(payment.Id, Refund(20m), CancellationToken.None);
        Assert.Equal(PaymentErrors.HasRefunds, Assert.Single((await RefusedAsync(fixture.Service.ReverseAsync(payment.Id, Reverse(), CancellationToken.None))).Items).Code);
        await fixture.Service.ReverseAsync(first.Id, Reverse(), CancellationToken.None);
        await RefusedAsync(fixture.Service.ReverseAsync(payment.Id, Reverse(), CancellationToken.None));
        await fixture.Service.ReverseAsync(second.Id, Reverse(), CancellationToken.None);
        Assert.Equal(-100m, (await fixture.Service.ReverseAsync(payment.Id, Reverse(), CancellationToken.None)).Amount);
    }

    [Fact]
    [Trait("requirement", "P2")]
    public async Task A_reversal_needs_its_paid_at_and_it_is_never_more_than_five_minutes_ahead()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture);
        Assert.Contains((await RefusedAsync(fixture.Service.ReverseAsync(payment.Id, new ReversePayment(null), CancellationToken.None))).Items, static i => i.BodyPath == "/paidAt");
        Assert.Contains((await RefusedAsync(fixture.Service.ReverseAsync(payment.Id, new ReversePayment(Now.AddMinutes(6)), CancellationToken.None))).Items, static i => i.Code == PaymentErrors.PaidAtInFuture);
    }

    [Fact]
    [Trait("requirement", "P2")]
    [Trait("requirement", "X1")]
    public async Task A_record_that_lost_the_race_for_its_place_is_a_concurrency_conflict_so_that_the_caller_repeats_it()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture);
        fixture.Unit.Fail = new UniqueViolationException();
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => fixture.Service.RefundAsync(payment.Id, Refund(1m), CancellationToken.None));

        // The fake store keeps what was added before the failed commit, so the reversal runs on a fixture of its own.
        var other = new Fixture();
        var second = await PaidAsync(other);
        other.Unit.Fail = new UniqueViolationException();
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => other.Service.ReverseAsync(second.Id, Reverse(), CancellationToken.None));
    }

    [Theory]
    [Trait("requirement", "P5")]
    [InlineData("0", "0", "paid")]
    [InlineData("100", "0", "unpaid")]
    [InlineData("100", "0.01", "partlyPaid")]
    [InlineData("100", "99.99", "partlyPaid")]
    [InlineData("100", "100", "paid")]
    [InlineData("100", "100.01", "overpaid")]
    [InlineData("0", "5", "overpaid")]
    public void The_state_is_unpaid_partly_paid_paid_or_overpaid_by_the_sum_against_the_grand_total_and_a_total_of_zero_is_paid(string total, string sum, string expected)
        => Assert.Equal(expected, BalanceStates.For(decimal.Parse(total, System.Globalization.CultureInfo.InvariantCulture), decimal.Parse(sum, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    [Trait("requirement", "P4")]
    [Trait("requirement", "P6")]
    [Trait("requirement", "B1")]
    public async Task The_first_record_of_an_invoice_opens_its_balance_at_version_one_and_every_record_adds_one_also_when_the_state_stays()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 100m);
        Assert.Empty(fixture.Balances.Rows);
        await Assert.ThrowsAsync<EolentException>(() => fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None));

        await PaidAsync(fixture, 30m, invoice.Id);
        var balance = await fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None);
        Assert.Equal((100m, 30m, 70m, "partlyPaid", 1L), (balance.GrandTotal, balance.PaidAmount, balance.Outstanding, balance.State, balance.Version));

        await PaidAsync(fixture, 10m, invoice.Id);
        balance = await fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None);
        Assert.Equal((40m, "partlyPaid", 2L), (balance.PaidAmount, balance.State, balance.Version));

        await PaidAsync(fixture, 60m, invoice.Id);
        Assert.Equal((100m, "paid", 3L, 0m), ((await fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None)).PaidAmount, (await fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None)).State, (await fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None)).Version, (await fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None)).Outstanding));

        // P4: an invoice may be overpaid.
        await PaidAsync(fixture, 5m, invoice.Id);
        balance = await fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None);
        Assert.Equal((105m, "overpaid", 4L, 0m), (balance.PaidAmount, balance.State, balance.Version, balance.Outstanding));
        Assert.Single(fixture.Balances.Rows);
    }

    [Fact]
    [Trait("requirement", "P5")]
    [Trait("requirement", "B1")]
    public async Task Refunds_and_reversals_move_the_balance_in_any_direction_and_the_version_only_up()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 100m);
        var payment = await PaidAsync(fixture, 100m, invoice.Id);
        var refund = await fixture.Service.RefundAsync(payment.Id, Refund(40m), CancellationToken.None);
        var balance = await fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None);
        Assert.Equal((60m, 40m, "partlyPaid", 2L), (balance.PaidAmount, balance.Outstanding, balance.State, balance.Version));

        await fixture.Service.ReverseAsync(refund.Id, Reverse(), CancellationToken.None);
        balance = await fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None);
        Assert.Equal((100m, "paid", 3L), (balance.PaidAmount, balance.State, balance.Version));

        await fixture.Service.ReverseAsync(payment.Id, Reverse(), CancellationToken.None);
        balance = await fixture.Service.GetBalanceRequiredAsync(invoice.Id, CancellationToken.None);
        Assert.Equal((0m, 100m, "unpaid", 4L), (balance.PaidAmount, balance.Outstanding, balance.State, balance.Version));
    }

    [Fact]
    [Trait("requirement", "P6")]
    public async Task A_payment_without_an_invoice_has_no_balance()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture);
        await fixture.Service.RefundAsync(payment.Id, Refund(1m), CancellationToken.None);
        Assert.Empty(fixture.Balances.Rows);
    }

    [Fact]
    [Trait("requirement", "A1")]
    public async Task A_record_is_read_with_the_refunds_and_the_reversal_that_point_at_it()
    {
        var fixture = new Fixture();
        var payment = await PaidAsync(fixture);
        var first = await fixture.Service.RefundAsync(payment.Id, Refund(10m), CancellationToken.None);
        var second = await fixture.Service.RefundAsync(payment.Id, Refund(20m), CancellationToken.None);
        var reversal = await fixture.Service.ReverseAsync(first.Id, Reverse(), CancellationToken.None);

        var detail = await fixture.Service.GetDetailAsync(payment.Id, CancellationToken.None);
        Assert.Equal([first.Id, second.Id], detail.Refunds.Select(static r => r.Id));
        Assert.Null(detail.Reversal);
        var refundDetail = await fixture.Service.GetDetailAsync(first.Id, CancellationToken.None);
        Assert.Equal(reversal.Id, refundDetail.Reversal?.Id);
        Assert.Empty(refundDetail.Refunds);
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task The_contracts_hand_out_a_record_the_records_of_an_invoice_and_the_balance_of_one_or_many_invoices()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 100m);
        var other = fixture.AddInvoice(grandTotal: 50m);
        var payment = await PaidAsync(fixture, 100m, invoice.Id);
        var refund = await fixture.Service.RefundAsync(payment.Id, Refund(10m), CancellationToken.None);
        var lookups = new PaymentLookups(fixture.Store, fixture.Balances);

        var info = await lookups.GetAsync(refund.Id, CancellationToken.None);
        Assert.Equal((refund.Id, "refund", payment.Id, -10m, invoice.Id), (info!.Id, info.Kind, info.OriginalPaymentId, info.Amount, info.InvoiceId));
        Assert.Null(await lookups.GetAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal([payment.Id, refund.Id], (await lookups.ListByInvoiceAsync(invoice.Id, CancellationToken.None)).Select(static p => p.Id));

        IPaymentBalanceLookup balances = lookups;
        var one = await balances.GetAsync(invoice.Id, CancellationToken.None);
        Assert.Equal((90m, 10m, "partlyPaid", 2L), (one!.PaidAmount, one.Outstanding, one.State, one.Version));
        Assert.Null(await balances.GetAsync(other.Id, CancellationToken.None));
        Assert.Equal([invoice.Id], (await balances.GetManyAsync([invoice.Id, other.Id], CancellationToken.None)).Select(static b => b.InvoiceId));
    }

    private static Task<Payment> PaidNowAsync(Fixture fixture, decimal amount, Guid? invoice = null) => fixture.Service.RecordAsync(Cash(amount: amount, invoice: invoice), CancellationToken.None);

    [Fact]
    [Trait("requirement", "P8")]
    public async Task Every_record_publishes_exactly_one_event_by_kind_with_signed_amounts_and_neither_a_person_nor_the_note()
    {
        var fixture = new Fixture();
        using var caller = AmbientCaller.Use(new Caller(PrincipalKind.User, User, Guid.NewGuid()));
        var invoice = fixture.AddInvoice(grandTotal: 100m);
        var payment = await fixture.Service.RecordAsync(Cash(amount: 100m, invoice: invoice.Id) with { Note = "secret note", LocationCode = "shop-1" }, CancellationToken.None);
        var refund = await fixture.Service.RefundAsync(payment.Id, Refund(10m), CancellationToken.None);
        var reversal = await fixture.Service.ReverseAsync(refund.Id, new ReversePayment(Now, "again"), CancellationToken.None);

        var received = Assert.Single(fixture.Outbox.Of<PaymentRecordEventData>(PaymentEvents.Received));
        var refunded = Assert.Single(fixture.Outbox.Of<PaymentRecordEventData>(PaymentEvents.Refunded));
        var reversed = Assert.Single(fixture.Outbox.Of<PaymentRecordEventData>(PaymentEvents.Reversed));
        Assert.Equal((payment.Id, "payment", 100m, "shop-1", false, null), (received.PaymentId, received.Kind, received.Amount, received.LocationCode, received.RecordedAtConfirmation, received.OriginalPaymentId));
        Assert.Equal((refund.Id, "refund", -10m, payment.Id), (refunded.PaymentId, refunded.Kind, refunded.Amount, refunded.OriginalPaymentId));
        Assert.Equal((reversal.Id, "reversal", 10m, refund.Id), (reversed.PaymentId, reversed.Kind, reversed.Amount, reversed.OriginalPaymentId));
        Assert.All(fixture.Outbox.Published.Where(static p => p.Data is PaymentRecordEventData), p => Assert.Equal(((PaymentRecordEventData)p.Data).PaymentId.ToString(), p.Subject));

        // K2: no person and no note in an event; the data types have neither.
        var names = typeof(PaymentRecordEventData).GetProperties().Select(static p => p.Name).ToList();
        Assert.DoesNotContain(names, static n => n.Contains("Note", StringComparison.Ordinal) || n.Contains("RecordedBy", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("requirement", "K2")]
    public async Task The_data_of_the_events_leave_out_an_absent_value_and_hold_neither_a_person_nor_the_note()
    {
        var fixture = new Fixture();
        using var caller = AmbientCaller.Use(new Caller(PrincipalKind.User, User, Guid.NewGuid()));
        var payment = await fixture.Service.RecordAsync(Cash(amount: 10m) with { Note = "secret note" }, CancellationToken.None);

        var json = System.Text.Json.JsonSerializer.SerializeToElement(fixture.Outbox.Of<PaymentRecordEventData>(PaymentEvents.Received).Single(), WebJson);
        var names = json.EnumerateObject().Select(static p => p.Name).ToList();
        Assert.Equal(["paymentId", "sellerId", "kind", "method", "channel", "paidAt", "amount", "currency", "accountingAmount", "accountingCurrency", "recordedAtConfirmation"], names);
        Assert.DoesNotContain("secret", json.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(User.ToString(), json.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(payment.Id, json.GetProperty("paymentId").GetGuid());
        Assert.Equal(10m, json.GetProperty("amount").GetDecimal());
    }

    [Fact]
    [Trait("requirement", "P8")]
    public async Task A_payment_without_an_invoice_publishes_its_event_and_no_balance_event()
    {
        var fixture = new Fixture();
        await PaidNowAsync(fixture, 10m);

        Assert.Single(fixture.Outbox.Published);
        Assert.Equal(PaymentEvents.Received, fixture.Outbox.Published[0].Type);
    }

    [Fact]
    [Trait("requirement", "B1")]
    public async Task Every_change_publishes_balance_changed_with_the_version_also_when_the_state_stays_and_paid_only_when_the_state_enters_paid_or_overpaid()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 100m);
        var first = await PaidNowAsync(fixture, 30m, invoice.Id);
        await PaidNowAsync(fixture, 20m, invoice.Id);
        Assert.Empty(fixture.Outbox.Of<InvoicePaidEventData>(PaymentEvents.InvoicePaid));
        var third = await PaidNowAsync(fixture, 50m, invoice.Id);
        var paid = Assert.Single(fixture.Outbox.Of<InvoicePaidEventData>(PaymentEvents.InvoicePaid));
        Assert.Equal((invoice.Id, "20260001", Seller, 100m, 100m, "CZK", third.Id, "payment"), (paid.InvoiceId, paid.InvoiceNumber, paid.SellerId, paid.GrandTotal, paid.PaidAmount, paid.Currency, paid.PaymentId, paid.Kind));
        await PaidNowAsync(fixture, 5m, invoice.Id);
        Assert.Single(fixture.Outbox.Of<InvoicePaidEventData>(PaymentEvents.InvoicePaid));

        var changes = fixture.Outbox.Of<BalanceChangedEventData>(PaymentEvents.BalanceChanged).ToList();
        Assert.Equal([1L, 2L, 3L, 4L], changes.Select(static c => c.Version));
        Assert.Equal(["partlyPaid", "partlyPaid", "paid", "overpaid"], changes.Select(static c => c.State));
        Assert.Equal((105m, 0m, 100m, "CZK"), (changes[3].PaidAmount, changes[3].Outstanding, changes[3].GrandTotal, changes[3].Currency));
        Assert.Equal(invoice.Id.ToString(), fixture.Outbox.Published.First(static p => p.Data is BalanceChangedEventData).Subject);
        Assert.Equal(first.InvoiceId, invoice.Id);
    }

    [Fact]
    [Trait("requirement", "B1")]
    public async Task The_reversal_of_a_refund_that_brings_the_balance_back_to_paid_publishes_paid_with_the_reversal()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 100m);
        var payment = await PaidNowAsync(fixture, 100m, invoice.Id);
        var refund = await fixture.Service.RefundAsync(payment.Id, Refund(40m), CancellationToken.None);
        var reversal = await fixture.Service.ReverseAsync(refund.Id, new ReversePayment(Now.AddMinutes(2), null), CancellationToken.None);

        var paid = fixture.Outbox.Of<InvoicePaidEventData>(PaymentEvents.InvoicePaid).ToList();
        Assert.Equal(2, paid.Count);
        Assert.Equal((reversal.Id, "reversal", Now.AddMinutes(2)), (paid[1].PaymentId, paid[1].Kind, paid[1].PaidAt));
    }

    [Theory]
    [Trait("requirement", "B4")]
    [Trait("requirement", "P5")]
    [InlineData(0, -121, "paid", 0)]
    [InlineData(0, -21, "unpaid", 100)]
    [InlineData(50, -21, "partlyPaid", 50)]
    [InlineData(100, -21, "paid", 0)]
    [InlineData(121, -21, "overpaid", 0)]
    [InlineData(0, -130, "paid", 0)]
    public async Task A_credit_note_changes_what_is_due_once_however_often_it_is_delivered(int paid, int credited, string state, int outstanding)
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 121m);
        await fixture.Service.HandleInvoiceConfirmedAsync(invoice.Id, Now, CancellationToken.None);
        if (paid != 0)
        {
            await PaidNowAsync(fixture, paid, invoice.Id);
        }

        var version = fixture.Balances.Rows.Single().Version;
        var events = fixture.Outbox.Of<BalanceChangedEventData>(PaymentEvents.BalanceChanged).Count();
        fixture.Invoices.Rows[invoice.Id] = invoice with { CreditedTotal = credited };

        await fixture.Service.HandleCreditNoteConfirmedAsync(invoice.Id, CancellationToken.None);
        await fixture.Service.HandleCreditNoteConfirmedAsync(invoice.Id, CancellationToken.None);

        var balance = fixture.Balances.Rows.Single();
        Assert.Equal((state, (decimal)outstanding, version + 1), (balance.State, balance.Outstanding, balance.Version));
        var told = fixture.Outbox.Of<BalanceChangedEventData>(PaymentEvents.BalanceChanged).ToList();
        Assert.Equal((events + 1, (decimal)credited), (told.Count, told[^1].CreditedTotal));
    }

    [Fact]
    [Trait("requirement", "B4")]
    public async Task A_credit_note_creates_no_balance_and_one_opened_later_reads_the_credited_total()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 121m);
        fixture.Invoices.Rows[invoice.Id] = invoice with { CreditedTotal = -21m };

        await fixture.Service.HandleCreditNoteConfirmedAsync(invoice.Id, CancellationToken.None);

        Assert.Empty(fixture.Balances.Rows);

        await PaidNowAsync(fixture, 100m, invoice.Id);

        var balance = fixture.Balances.Rows.Single();
        Assert.Equal(("paid", 100m, -21m), (balance.State, balance.AmountDue, balance.CreditedTotal));
    }

    [Fact]
    [Trait("requirement", "B4")]
    public async Task An_invoice_credited_in_full_is_paid_and_the_event_names_no_record()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 121m);
        await fixture.Service.HandleInvoiceConfirmedAsync(invoice.Id, Now, CancellationToken.None);
        fixture.Invoices.Rows[invoice.Id] = invoice with { CreditedTotal = -121m };

        await fixture.Service.HandleCreditNoteConfirmedAsync(invoice.Id, CancellationToken.None);

        var paid = Assert.Single(fixture.Outbox.Of<InvoicePaidEventData>(PaymentEvents.InvoicePaid));
        Assert.Equal(((Guid?)null, (string?)null, (DateTimeOffset?)null), (paid.PaymentId, paid.Kind, paid.PaidAt));
        Assert.Empty(fixture.Store.Rows);
    }

    private static InvoiceInfo PaidAtConfirmation(InvoiceInfo invoice, string method = "cash", bool paid = true)
        => invoice with { PaidAtConfirmation = paid, PaymentMethod = method };

    [Fact]
    [Trait("requirement", "P7")]
    public async Task An_invoice_confirmed_paid_records_one_payment_of_the_grand_total_in_person_at_the_confirmation_time_and_opens_a_paid_balance()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 121m, rate: 25m, currency: "EUR", accounting: "CZK");
        fixture.Invoices.Rows[invoice.Id] = PaidAtConfirmation(invoice, "card");
        var confirmed = Now.AddMinutes(-3);

        await fixture.Service.HandleInvoiceConfirmedAsync(invoice.Id, confirmed, CancellationToken.None);

        var payment = Assert.Single(fixture.Store.Rows);
        Assert.Equal((invoice.Id, "payment", "card", "inPerson", confirmed, 121m, "EUR", 3025m, "CZK", true, null), (payment.InvoiceId, payment.Kind, payment.Method, payment.Channel, payment.PaidAt, payment.Amount, payment.Currency, payment.AccountingAmount, payment.AccountingCurrency, payment.RecordedAtConfirmation, payment.RecordedBy));
        var balance = Assert.Single(fixture.Balances.Rows);
        Assert.Equal((1L, "paid", 121m), (balance.Version, balance.State, balance.PaidAmount));
        Assert.True(Assert.Single(fixture.Outbox.Of<PaymentRecordEventData>(PaymentEvents.Received)).RecordedAtConfirmation);
        Assert.Single(fixture.Outbox.Of<InvoicePaidEventData>(PaymentEvents.InvoicePaid));
        Assert.Equal(1, fixture.Unit.Commits);
    }

    [Fact]
    [Trait("requirement", "P7")]
    public async Task A_redelivered_confirmation_records_nothing_more_also_after_the_record_was_reversed()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 121m);
        fixture.Invoices.Rows[invoice.Id] = PaidAtConfirmation(invoice);
        await fixture.Service.HandleInvoiceConfirmedAsync(invoice.Id, Now, CancellationToken.None);
        await fixture.Service.HandleInvoiceConfirmedAsync(invoice.Id, Now, CancellationToken.None);
        Assert.Single(fixture.Store.Rows);

        await fixture.Service.ReverseAsync(fixture.Store.Rows[0].Id, new ReversePayment(Now, null), CancellationToken.None);
        await fixture.Service.HandleInvoiceConfirmedAsync(invoice.Id, Now, CancellationToken.None);

        Assert.Equal(2, fixture.Store.Rows.Count);
        Assert.Equal(2L, Assert.Single(fixture.Balances.Rows).Version);
    }

    [Fact]
    [Trait("requirement", "P7")]
    public async Task An_invoice_not_paid_at_confirmation_or_with_a_grand_total_of_zero_records_no_payment()
    {
        var fixture = new Fixture();
        var unpaid = fixture.AddInvoice(grandTotal: 121m);
        var free = fixture.AddInvoice(grandTotal: 0m);
        fixture.Invoices.Rows[free.Id] = PaidAtConfirmation(free);

        await fixture.Service.HandleInvoiceConfirmedAsync(unpaid.Id, Now, CancellationToken.None);
        await fixture.Service.HandleInvoiceConfirmedAsync(free.Id, Now, CancellationToken.None);

        Assert.Empty(fixture.Store.Rows);
        Assert.Equal(["unpaid", "paid"], fixture.Balances.Rows.OrderBy(static b => b.GrandTotal == 0m).Select(static b => b.State));
    }

    [Fact]
    [Trait("requirement", "P6")]
    public async Task The_confirmation_of_an_invoice_opens_its_balance_at_version_one_unpaid_and_publishes_it_once()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 121m);

        await fixture.Service.HandleInvoiceConfirmedAsync(invoice.Id, Now, CancellationToken.None);
        await fixture.Service.HandleInvoiceConfirmedAsync(invoice.Id, Now, CancellationToken.None);

        var balance = Assert.Single(fixture.Balances.Rows);
        Assert.Equal((1L, "unpaid", 0m, 121m), (balance.Version, balance.State, balance.PaidAmount, balance.GrandTotal));
        var change = Assert.Single(fixture.Outbox.Of<BalanceChangedEventData>(PaymentEvents.BalanceChanged));
        Assert.Equal((invoice.Id, "unpaid", 121m, 1L), (change.InvoiceId, change.State, change.Outstanding, change.Version));
        Assert.Empty(fixture.Outbox.Of<InvoicePaidEventData>(PaymentEvents.InvoicePaid));
        Assert.Equal(1, fixture.Unit.Commits);
    }

    [Fact]
    [Trait("requirement", "P7")]
    public async Task The_confirmation_of_an_invoice_the_lookup_does_not_show_is_delivered_again_later()
    {
        var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.HandleInvoiceConfirmedAsync(Guid.NewGuid(), Now, CancellationToken.None));
        Assert.Empty(fixture.Store.Rows);
    }

    private sealed class Sink : IInvoicePaymentState
    {
        public List<(Guid Invoice, string State, decimal Paid, long Version)> Calls { get; } = [];

        public Task<bool> UpdateAsync(Guid invoiceId, string paymentState, decimal paidAmount, long version, CancellationToken cancellationToken)
        {
            Calls.Add((invoiceId, paymentState, paidAmount, version));
            return Task.FromResult(true);
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    private static EventEnvelope Envelope(string type, object data)
        => new()
        {
            Id = Guid.NewGuid(),
            Source = "urn:eolent:module:payments",
            Type = type,
            Time = Now,
            ActorType = ActorType.System,
            TraceParent = "00-00000000000000000000000000000001-0000000000000001-01",
            Data = System.Text.Json.JsonSerializer.SerializeToElement(data, WebJson),
        };

    [Theory]
    [Trait("requirement", "B2")]
    [InlineData("unpaid", "unpaid")]
    [InlineData("partlyPaid", "partlyPaid")]
    [InlineData("paid", "paid")]
    [InlineData("overpaid", "paid")]
    public async Task The_paid_state_is_sent_to_invoicing_with_the_paid_amount_and_the_version_and_overpaid_is_sent_as_paid(string state, string sent)
    {
        var sink = new Sink();
        var services = new ServiceCollection().AddSingleton<IInvoicePaymentState>(sink).BuildServiceProvider();
        var subscriber = new InvoicePaymentStateSubscriber(services, NullLogger<InvoicePaymentStateSubscriber>.Instance);
        var invoice = Guid.NewGuid();

        await subscriber.HandleAsync(Envelope(PaymentEvents.BalanceChanged, new BalanceChangedEventData(invoice, state, 100m, 130m, 0m, "CZK", 7)), CancellationToken.None);

        Assert.Equal((invoice, sent, 130m, 7L), Assert.Single(sink.Calls));
        Assert.Equal([PaymentEvents.BalanceChanged], subscriber.EventTypes);
    }

    [Fact]
    [Trait("requirement", "B2")]
    public async Task When_the_host_has_not_granted_the_write_the_delivery_fails_so_that_it_is_repeated_and_nothing_is_lost()
    {
        var subscriber = new InvoicePaymentStateSubscriber(new ServiceCollection().BuildServiceProvider(), NullLogger<InvoicePaymentStateSubscriber>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => subscriber.HandleAsync(Envelope(PaymentEvents.BalanceChanged, new BalanceChangedEventData(Guid.NewGuid(), "paid", 1m, 1m, 0m, "CZK", 1)), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "P7")]
    public async Task The_confirmation_subscriber_reads_the_invoice_and_the_time_from_the_event()
    {
        var fixture = new Fixture();
        var invoice = fixture.AddInvoice(grandTotal: 121m);
        fixture.Invoices.Rows[invoice.Id] = PaidAtConfirmation(invoice);
        var subscriber = new InvoiceConfirmedSubscriber(fixture.Service);

        await subscriber.HandleAsync(Envelope(InvoicingEvents.InvoiceConfirmed, new { invoiceId = invoice.Id, confirmedAt = "2026-12-11T09:30:00Z" }), CancellationToken.None);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 9, 30, 0, TimeSpan.Zero), Assert.Single(fixture.Store.Rows).PaidAt);

        var second = fixture.AddInvoice(grandTotal: 50m);
        fixture.Invoices.Rows[second.Id] = PaidAtConfirmation(second);
        await subscriber.HandleAsync(Envelope(InvoicingEvents.InvoiceConfirmed, new { invoiceId = second.Id }), CancellationToken.None);
        Assert.Equal(Now, fixture.Store.Rows.Single(r => r.InvoiceId == second.Id).PaidAt);
        await Assert.ThrowsAsync<InvalidOperationException>(() => subscriber.HandleAsync(Envelope(InvoicingEvents.InvoiceConfirmed, new { other = 1 }), CancellationToken.None));
    }

    [Fact]
    public void The_states_of_the_contracts_are_those_of_the_domain()
    {
        Assert.Equal(
            [BalanceStates.Unpaid, BalanceStates.PartlyPaid, BalanceStates.Paid, BalanceStates.Overpaid],
            [PaymentBalanceStates.Unpaid, PaymentBalanceStates.PartlyPaid, PaymentBalanceStates.Paid, PaymentBalanceStates.Overpaid]);
    }
}
