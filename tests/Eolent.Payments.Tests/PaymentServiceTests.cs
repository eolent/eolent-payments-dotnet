using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Payments.Application;
using Eolent.Payments.Domain;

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

    private sealed class Unit : IUnitOfWork
    {
        public int Commits { get; private set; }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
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

        public Invoices Invoices { get; } = new();

        public Sellers Sellers { get; } = new();

        public Settings Settings { get; } = new();

        public Unit Unit { get; } = new();

        public FixedTime Time { get; } = new(Now);

        public Fixture()
        {
            Sellers.Rows[Seller] = new SellerInfo(Seller, "CZK", true);
            Sellers.Rows[OtherSeller] = new SellerInfo(OtherSeller, "CZK", false);
        }

        public PaymentService Service => new(Store, Invoices, Sellers, Settings, Unit, new Ids(), Time, new AmbientCaller());

        public InvoiceInfo AddInvoice(Guid? id = null, Guid? seller = null, string currency = "CZK", string accounting = "CZK", decimal rate = 1m)
        {
            var invoice = new InvoiceInfo(id ?? Guid.NewGuid(), "20260001", seller ?? Seller, Guid.NewGuid(), currency, accounting, new DateOnly(2026, 12, 1), new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 15), false, rate, 100m, 121m, 100m * rate, 121m * rate, [], "{}", "bankTransfer", false);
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

    // Only the first sentence of P2 (a record is never changed) is in this slice; the reversal is not, so the test carries no tag.
    [Fact]
    public async Task A_recorded_payment_has_no_public_setter_so_it_cannot_be_changed()
    {
        var fixture = new Fixture();
        var payment = await fixture.Service.RecordAsync(Cash(), CancellationToken.None);
        var settable = typeof(Payment).GetProperties().Where(static p => p.SetMethod is { IsPublic: true } set && !set.ReturnParameter.GetRequiredCustomModifiers().Any(static m => m.Name == "IsExternalInit")).Select(static p => p.Name);
        Assert.Equal(["TenantId"], settable);
        Assert.Equal(payment.Id, (await fixture.Service.GetRequiredAsync(payment.Id, CancellationToken.None)).Id);
        await Assert.ThrowsAsync<EolentException>(() => fixture.Service.GetRequiredAsync(Guid.NewGuid(), CancellationToken.None));
    }

}
