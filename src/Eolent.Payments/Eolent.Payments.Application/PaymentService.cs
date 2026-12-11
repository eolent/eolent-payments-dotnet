using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Validation;
using Eolent.Payments.Domain;

namespace Eolent.Payments.Application;

/// <summary>The use cases of payments: record one (PRD R1 to R3, P1, H1), list and read them (A1).</summary>
public sealed class PaymentService
{
    /// <summary>How far in the future <c>paidAt</c> may be (PRD R2).</summary>
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    private readonly IPaymentStore _store;
    private readonly IInvoiceLookup _invoices;
    private readonly ISellerLookup _sellers;
    private readonly ISettings _settings;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly ICallerAccessor _caller;

    /// <summary>Creates the service.</summary>
    public PaymentService(IPaymentStore store, IInvoiceLookup invoices, ISellerLookup sellers, ISettings settings, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, ICallerAccessor caller)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(sellers);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(caller);
        _store = store;
        _invoices = invoices;
        _sellers = sellers;
        _settings = settings;
        _unit = unit;
        _ids = ids;
        _time = time;
        _caller = caller;
    }

    // The body path is a JSON Pointer (RFC 6901).
    private static EolentValidationException Refuse(string code, string field) => new([new ValidationItem(code, "/" + field)]);

    /// <summary>Records a payment (PRD R1): money received, with or without an invoice.</summary>
    public async Task<Payment> RecordAsync(RecordPayment request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new RecordPaymentValidator().Validate(request).ThrowIfInvalid();
        var now = Truncate(_time.GetUtcNow());
        var paidAt = Truncate(request.PaidAt!.Value.ToUniversalTime());
        if (paidAt > now + FutureTolerance)
        {
            throw Refuse(PaymentErrors.PaidAtInFuture, "paidAt");
        }

        var method = request.Method!;
        var amount = request.Amount!.Value;
        var currency = request.Currency!;
        var sellerId = request.SellerId!.Value;
        string? invoiceNumber = null;
        decimal accountingAmount;
        string accountingCurrency;

        if (request.InvoiceId is { } invoiceId)
        {
            // P1: a confirmed invoice of the same seller, in the same currency. The lookup never returns a draft.
            var invoice = await _invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false) ?? throw Refuse(PaymentErrors.InvoiceNotConfirmed, "invoiceId");
            if (invoice.SellerId != sellerId)
            {
                throw Refuse(PaymentErrors.SellerMismatch, "sellerId");
            }

            if (!string.Equals(invoice.Currency, currency, StringComparison.Ordinal))
            {
                throw Refuse(PaymentErrors.CurrencyMismatch, "currency");
            }

            invoiceNumber = invoice.DocumentNumber;
            accountingCurrency = invoice.AccountingCurrency;
            accountingAmount = Payment.AccountingAmountFor(amount, invoice.ConversionRate);
        }
        else
        {
            // R1: without an invoice the seller is an active seller of Invoicing.
            var seller = await _sellers.GetAsync(sellerId, cancellationToken).ConfigureAwait(false);
            if (seller is null || !seller.IsActive)
            {
                throw Refuse(seller is null ? PaymentErrors.SellerNotFound : PaymentErrors.SellerNotActive, "sellerId");
            }

            // R3: in the accounting currency of the seller the amounts are the same; in another one the caller states the accounting amount.
            accountingCurrency = seller.AccountingCurrency;
            accountingAmount = string.Equals(currency, accountingCurrency, StringComparison.Ordinal)
                ? amount
                : request.AccountingAmount ?? throw Refuse(PaymentErrors.AccountingAmountRequired, "accountingAmount");
        }

        var payment = new Payment
        {
            Id = _ids.NewId(),
            SellerId = sellerId,
            InvoiceId = request.InvoiceId,
            InvoiceNumber = invoiceNumber,
            Kind = PaymentKinds.Payment,
            Method = method,
            Channel = request.Channel ?? await DefaultChannelAsync(method, cancellationToken).ConfigureAwait(false) ?? throw Refuse(PaymentErrors.ChannelRequired, "channel"),
            PaidAt = paidAt,
            Amount = amount,
            Currency = currency,
            AccountingAmount = accountingAmount,
            AccountingCurrency = accountingCurrency,
            LocationCode = Blank(request.LocationCode),
            RegisterCode = Blank(request.RegisterCode),
            ReceiptNumber = Blank(request.ReceiptNumber),
            Note = Blank(request.Note),
            RecordedAtConfirmation = false,
            RecordedBy = _caller.Current?.Id,
            RecordedAt = now,
        };
        _store.Add(payment);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return payment;
    }

    /// <summary>
    /// The channel a method has when a request names none (PRD H1, H2): the tenant's setting <c>Payments.DefaultChannel.&lt;Method&gt;</c>. Any value that is not a channel, <c>none</c> included, is no default,
    /// because the settings contract checks only the type of a value and a mistyped one is never recorded as a channel.
    /// </summary>
    public async Task<string?> DefaultChannelAsync(string method, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(method);
        var value = await _settings.GetAsync<string>(PaymentsSettings.DefaultChannelPrefix + PaymentMethods.SettingSuffix(method), null, cancellationToken).ConfigureAwait(false);
        return PaymentChannels.IsValid(value) ? value : null;
    }

    /// <summary>One payment; <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<Payment> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>A page of payments (PRD A1).</summary>
    public Task<PaymentPage> ListAsync(int limit, PaymentPosition? after, bool descending, PaymentFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return _store.ListAsync(limit, after, descending, filter, cancellationToken);
    }

    /// <summary>How many payments match.</summary>
    public Task<int> CountAsync(PaymentFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return _store.CountAsync(filter, cancellationToken);
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // The databases keep a microsecond; what is returned is what is stored.
    private static DateTimeOffset Truncate(DateTimeOffset value) => value.AddTicks(-(value.Ticks % 10));
}

/// <summary>The error codes of recording a payment; each has a message in <c>i18n/en.json</c>.</summary>
public static class PaymentErrors
{
    /// <summary>The invoice does not exist, or is a draft (P1).</summary>
    public const string InvoiceNotConfirmed = "Payments.Payment.InvoiceNotConfirmed";

    /// <summary>The seller is not the seller of the invoice (P1).</summary>
    public const string SellerMismatch = "Payments.Payment.SellerMismatch";

    /// <summary>The currency is not the invoice's (P1).</summary>
    public const string CurrencyMismatch = "Payments.Payment.CurrencyMismatch";

    /// <summary>The seller does not exist (R1).</summary>
    public const string SellerNotFound = "Payments.Payment.SellerNotFound";

    /// <summary>The seller is deactivated (R1).</summary>
    public const string SellerNotActive = "Payments.Payment.SellerNotActive";

    /// <summary>A payment without an invoice in another currency than the accounting currency needs its accounting amount (R3).</summary>
    public const string AccountingAmountRequired = "Payments.Payment.AccountingAmountRequired";

    /// <summary>The request names no channel and the method has no default (H1).</summary>
    public const string ChannelRequired = "Payments.Payment.ChannelRequired";

    /// <summary><c>paidAt</c> is more than five minutes in the future (R2).</summary>
    public const string PaidAtInFuture = "Payments.Payment.PaidAtInFuture";
}
