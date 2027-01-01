using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Validation;
using Eolent.Payments.Contracts;
using Eolent.Payments.Domain;

namespace Eolent.Payments.Application;

/// <summary>A record with the refunds and the reversal that point at it (PRD A1).</summary>
/// <param name="Payment">The record.</param>
/// <param name="Refunds">The refunds of it, in the order they were made; empty for a record that cannot be refunded.</param>
/// <param name="Reversal">The reversal of it, or null.</param>
public sealed record PaymentDetail(Payment Payment, IReadOnlyList<Payment> Refunds, Payment? Reversal);

/// <summary>What changed in a balance with one record (the seam of <see cref="PaymentService"/>).</summary>
/// <param name="Balance">The balance after the change.</param>
/// <param name="PreviousState">The state before, or null when the record opened the balance.</param>
/// <param name="Record">The record that moved the balance, or null when the balance came into being with the confirmation of its invoice (P6).</param>
public sealed record BalanceChange(PaymentBalance Balance, string? PreviousState, Payment? Record);

/// <summary>The use cases of payments: record one (PRD R1 to R3, P1, H1), refund (P3) and reverse (P2) one, keep the balance of an invoice (P4 to P6), list and read them (A1, B3).</summary>
public sealed class PaymentService
{
    /// <summary>How far in the future <c>paidAt</c> may be (PRD R2).</summary>
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    private readonly IPaymentStore _store;
    private readonly IPaymentBalanceStore _balances;
    private readonly IInvoiceLookup _invoices;
    private readonly ISellerLookup _sellers;
    private readonly ISettings _settings;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly ICallerAccessor _caller;
    private readonly IOutbox _outbox;

    /// <summary>Creates the service.</summary>
    public PaymentService(IPaymentStore store, IPaymentBalanceStore balances, IInvoiceLookup invoices, ISellerLookup sellers, ISettings settings, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, ICallerAccessor caller, IOutbox outbox)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(balances);
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(sellers);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(outbox);
        _store = store;
        _balances = balances;
        _invoices = invoices;
        _sellers = sellers;
        _settings = settings;
        _unit = unit;
        _ids = ids;
        _time = time;
        _caller = caller;
        _outbox = outbox;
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
        InvoiceInfo? invoiceInfo = null;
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

            invoiceInfo = invoice;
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
        PublishRecord(payment);
        await ApplyToBalanceAsync(payment, invoiceInfo, now, cancellationToken).ConfigureAwait(false);
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return payment;
    }

    /// <summary>
    /// Gives back part or all of a payment (PRD P3): at most the payment's amount minus its refunds that are not reversed. The refund has its own method, channel and <c>paidAt</c>, and the payment's currency, invoice and seller.
    /// The record is saved with the next sequence of the payment, which the database holds unique, so that two refunds made at the same time cannot together give back more than was paid (X1).
    /// </summary>
    public async Task<Payment> RefundAsync(Guid paymentId, RefundPayment request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new RefundPaymentValidator().Validate(request).ThrowIfInvalid();
        var now = Truncate(_time.GetUtcNow());
        var paidAt = Truncate(request.PaidAt!.Value.ToUniversalTime());
        if (paidAt > now + FutureTolerance)
        {
            throw Refuse(PaymentErrors.PaidAtInFuture, "paidAt");
        }

        var original = await GetRequiredAsync(paymentId, cancellationToken).ConfigureAwait(false);
        if (original.Kind != PaymentKinds.Payment)
        {
            throw new EolentValidationException([new ValidationItem(PaymentErrors.RefundOfNonPayment, null, "paymentId")]);
        }

        var followUps = await _store.ListPointingAtAsync([original.Id], cancellationToken).ConfigureAwait(false);
        if (followUps.Any(static r => r.Kind == PaymentKinds.Reversal))
        {
            throw new EolentValidationException([new ValidationItem(PaymentErrors.PaymentReversed, null, "paymentId")]);
        }

        var live = await LiveRefundsAsync(followUps, cancellationToken).ConfigureAwait(false);
        var refundable = original.Amount + live.Sum(static r => r.Amount);
        var amount = request.Amount!.Value;
        if (amount > refundable)
        {
            throw new EolentValidationException([new ValidationItem(PaymentErrors.RefundExceedsPayment, "/amount", null, new Dictionary<string, object?> { ["refundable"] = refundable })]);
        }

        InvoiceInfo? invoice = null;
        decimal accountingAmount;
        if (original.InvoiceId is { } invoiceId)
        {
            invoice = await _invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        }

        if (invoice is not null)
        {
            accountingAmount = -Payment.AccountingAmountFor(amount, invoice.ConversionRate);
        }
        else if (string.Equals(original.Currency, original.AccountingCurrency, StringComparison.Ordinal))
        {
            accountingAmount = -amount;
        }
        else
        {
            // No invoice and a foreign currency: the part of the payment's accounting amount that this refund is a part of the payment.
            accountingAmount = -MoneyRules.Round(original.AccountingAmount * amount / original.Amount);
        }

        var method = request.Method!;
        var refund = new Payment
        {
            Id = _ids.NewId(),
            SellerId = original.SellerId,
            InvoiceId = original.InvoiceId,
            InvoiceNumber = original.InvoiceNumber,
            Kind = PaymentKinds.Refund,
            OriginalPaymentId = original.Id,
            Sequence = followUps.Count + 1,
            Method = method,
            Channel = request.Channel ?? await DefaultChannelAsync(method, cancellationToken).ConfigureAwait(false) ?? throw Refuse(PaymentErrors.ChannelRequired, "channel"),
            PaidAt = paidAt,
            Amount = -amount,
            Currency = original.Currency,
            AccountingAmount = accountingAmount,
            AccountingCurrency = original.AccountingCurrency,
            LocationCode = Blank(request.LocationCode),
            RegisterCode = Blank(request.RegisterCode),
            ReceiptNumber = Blank(request.ReceiptNumber),
            Note = Blank(request.Note),
            RecordedAtConfirmation = false,
            RecordedBy = _caller.Current?.Id,
            RecordedAt = now,
        };
        _store.Add(refund);
        PublishRecord(refund);
        await ApplyToBalanceAsync(refund, invoice, now, cancellationToken).ConfigureAwait(false);
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return refund;
    }

    /// <summary>
    /// Cancels a record made by mistake with a reversal of its full amount (PRD P2). The reversal takes the original's method, channel, location and register and has its own <c>paidAt</c>. It targets a payment or a refund, never a
    /// reversal; a record is reversed at most once (the database holds it unique); a payment whose refunds are not all reversed cannot be reversed.
    /// </summary>
    public async Task<Payment> ReverseAsync(Guid paymentId, ReversePayment request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        new ReversePaymentValidator().Validate(request).ThrowIfInvalid();
        var now = Truncate(_time.GetUtcNow());
        var paidAt = Truncate(request.PaidAt!.Value.ToUniversalTime());
        if (paidAt > now + FutureTolerance)
        {
            throw Refuse(PaymentErrors.PaidAtInFuture, "paidAt");
        }

        var original = await GetRequiredAsync(paymentId, cancellationToken).ConfigureAwait(false);
        if (original.Kind == PaymentKinds.Reversal)
        {
            throw new EolentValidationException([new ValidationItem(PaymentErrors.ReversalOfReversal, null, "paymentId")]);
        }

        var followUps = await _store.ListPointingAtAsync([original.Id], cancellationToken).ConfigureAwait(false);
        if (followUps.Any(static r => r.Kind == PaymentKinds.Reversal))
        {
            throw new EolentValidationException([new ValidationItem(PaymentErrors.AlreadyReversed, null, "paymentId")]);
        }

        if ((await LiveRefundsAsync(followUps, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            throw new EolentValidationException([new ValidationItem(PaymentErrors.HasRefunds, null, "paymentId")]);
        }

        var reversal = new Payment
        {
            Id = _ids.NewId(),
            SellerId = original.SellerId,
            InvoiceId = original.InvoiceId,
            InvoiceNumber = original.InvoiceNumber,
            Kind = PaymentKinds.Reversal,
            OriginalPaymentId = original.Id,
            Sequence = followUps.Count + 1,
            Method = original.Method,
            Channel = original.Channel,
            PaidAt = paidAt,
            Amount = -original.Amount,
            Currency = original.Currency,
            AccountingAmount = -original.AccountingAmount,
            AccountingCurrency = original.AccountingCurrency,
            LocationCode = original.LocationCode,
            RegisterCode = original.RegisterCode,
            Note = Blank(request.Note),
            RecordedAtConfirmation = false,
            RecordedBy = _caller.Current?.Id,
            RecordedAt = now,
        };
        _store.Add(reversal);
        PublishRecord(reversal);
        await ApplyToBalanceAsync(reversal, null, now, cancellationToken).ConfigureAwait(false);
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return reversal;
    }

    /// <summary>
    /// Handles the confirmation of an invoice (PRD P6, P7, B2): the balance comes into being at version 1, and an invoice confirmed <c>paidAtConfirmation</c> with a grand total above zero gets its one record of the grand total,
    /// with the method of the invoice, channel <c>inPerson</c> and <c>paidAt</c> the confirmation time. Delivery is at least once: a repeat records nothing more, also after the record was reversed (the database holds it unique).
    /// </summary>
    public async Task HandleInvoiceConfirmedAsync(Guid invoiceId, DateTimeOffset confirmedAt, CancellationToken cancellationToken)
    {
        var invoice = await _invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The confirmed invoice {invoiceId} is not visible yet; the event is delivered again.");
        var now = Truncate(_time.GetUtcNow());
        var hasRecord = await _store.HasConfirmationRecordAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        if (invoice.PaidAtConfirmation && invoice.GrandTotal > 0m && !hasRecord)
        {
            if (!PaymentMethods.IsValid(invoice.PaymentMethod))
            {
                throw new InvalidOperationException($"The invoice {invoiceId} is paid at confirmation with the method '{invoice.PaymentMethod}', which Payments does not know.");
            }

            var payment = new Payment
            {
                Id = _ids.NewId(),
                SellerId = invoice.SellerId,
                InvoiceId = invoiceId,
                InvoiceNumber = invoice.DocumentNumber,
                Kind = PaymentKinds.Payment,
                Method = invoice.PaymentMethod!,
                Channel = PaymentChannels.InPerson,
                PaidAt = Truncate(confirmedAt.ToUniversalTime()),
                Amount = invoice.GrandTotal,
                Currency = invoice.Currency,
                AccountingAmount = invoice.GrandTotalAccounting,
                AccountingCurrency = invoice.AccountingCurrency,
                RecordedAtConfirmation = true,
                RecordedBy = null,
                RecordedAt = now,
            };
            _store.Add(payment);
            PublishRecord(payment);
            await ApplyToBalanceAsync(payment, invoice, now, cancellationToken).ConfigureAwait(false);
        }
        else if (await _balances.FindForUpdateAsync(invoiceId, cancellationToken).ConfigureAwait(false) is null)
        {
            var balance = PaymentBalance.Open(invoiceId, invoice.SellerId, invoice.DocumentNumber, invoice.Currency, invoice.GrandTotal, 0m, now, invoice.CreditedTotal);
            _balances.Add(balance);
            AfterBalanceChanged(new BalanceChange(balance, null, null));
        }
        else
        {
            return;
        }

        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles the confirmation of a credit note (PRD B4): the balance of the corrected invoice, if it has one, takes the invoice's credited total. It is read while the balance is held for the change, so that repeats and any order
    /// of delivery give the same result. A credit note creates no balance and is not a payment.
    /// </summary>
    public async Task HandleCreditNoteConfirmedAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        var balance = await _balances.FindForUpdateAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        if (balance is null)
        {
            return;
        }

        var invoice = await _invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The credited invoice {invoiceId} is not visible yet; the event is delivered again.");
        var previous = balance.State;
        if (!balance.Credit(invoice.CreditedTotal, Truncate(_time.GetUtcNow())))
        {
            return;
        }

        AfterBalanceChanged(new BalanceChange(balance, previous, null));
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // The refunds among the records that point at a payment, less those that a reversal cancelled.
    private async Task<IReadOnlyList<Payment>> LiveRefundsAsync(IReadOnlyList<Payment> followUps, CancellationToken cancellationToken)
    {
        var refunds = followUps.Where(static r => r.Kind == PaymentKinds.Refund).ToList();
        if (refunds.Count == 0)
        {
            return refunds;
        }

        var reversals = await _store.ListPointingAtAsync([.. refunds.Select(static r => r.Id)], cancellationToken).ConfigureAwait(false);
        var reversed = reversals.Where(static r => r.Kind == PaymentKinds.Reversal).Select(static r => r.OriginalPaymentId).ToHashSet();
        return [.. refunds.Where(r => !reversed.Contains(r.Id))];
    }

    /// <summary>
    /// Moves the balance of the record's invoice by its signed amount (PRD P4 to P6, B1), in the unit of work of the record. The first record of an invoice opens the balance at version 1; every later one adds one to the version.
    /// The balance is saved against the version it was read at, so records of one invoice that arrive together cannot both apply to the same version (X1).
    /// </summary>
    private async Task ApplyToBalanceAsync(Payment record, InvoiceInfo? invoice, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (record.InvoiceId is not { } invoiceId)
        {
            return;
        }

        var balance = await _balances.FindForUpdateAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        string? previous = null;
        if (balance is null)
        {
            invoice ??= await _invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false) ?? throw Refuse(PaymentErrors.InvoiceNotConfirmed, "invoiceId");
            balance = PaymentBalance.Open(invoiceId, record.SellerId, invoice.DocumentNumber, invoice.Currency, invoice.GrandTotal, record.Amount, now, invoice.CreditedTotal);
            _balances.Add(balance);
        }
        else
        {
            previous = balance.State;
            balance.Apply(record.Amount, now);
        }

        AfterBalanceChanged(new BalanceChange(balance, previous, record));
    }

    // P8: every record publishes exactly one event, saved with it in the same unit of work.
    private void PublishRecord(Payment record)
    {
        var type = record.Kind switch
        {
            PaymentKinds.Refund => PaymentEvents.Refunded,
            PaymentKinds.Reversal => PaymentEvents.Reversed,
            _ => PaymentEvents.Received,
        };
        _outbox.Publish(
            type,
            new PaymentRecordEventData(record.Id, record.SellerId, record.InvoiceId, record.InvoiceNumber, record.Kind, record.Method, record.Channel, record.PaidAt, record.Amount, record.Currency, record.AccountingAmount, record.AccountingCurrency, record.LocationCode, record.RegisterCode, record.ReceiptNumber, record.RecordedAtConfirmation, record.OriginalPaymentId),
            record.Id.ToString());
    }

    /// <summary>
    /// A balance has changed and nothing is saved yet: publishes <c>payments.invoice.balance-changed</c> for every change, also when the state stays the same, and <c>payments.invoice.paid</c> when the state enters <c>paid</c> or <c>overpaid</c>
    /// from another one (PRD B1). The events are saved with the record and the balance. Telling Invoicing the paid state (B2) follows the balance event, after the commit, so that it can be retried without touching the record.
    /// </summary>
    private void AfterBalanceChanged(BalanceChange change)
    {
        var balance = change.Balance;
        var subject = balance.InvoiceId.ToString();
        _outbox.Publish(PaymentEvents.BalanceChanged, new BalanceChangedEventData(balance.InvoiceId, balance.State, balance.GrandTotal, balance.PaidAmount, balance.Outstanding, balance.Currency, balance.Version, balance.CreditedTotal), subject);
        // A credit note can settle an invoice: no record moved the balance then, and the event names none.
        if (IsPaid(balance.State) && !IsPaid(change.PreviousState))
        {
            var record = change.Record;
            _outbox.Publish(PaymentEvents.InvoicePaid, new InvoicePaidEventData(balance.InvoiceId, balance.InvoiceNumber, balance.SellerId, balance.GrandTotal, balance.PaidAmount, balance.Currency, record?.Id, record?.Kind, record?.PaidAt), subject);
        }
    }

    private static bool IsPaid(string? state) => state is BalanceStates.Paid or BalanceStates.Overpaid;

    // A record whose position among the records of its original, or whose balance, was taken by a request that committed first is a lost race, like a stale version (X1): the caller repeats it from a fresh read.
    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException e)
        {
            throw new ConcurrencyConflictException("The record or its balance was taken by a concurrent request.", e);
        }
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

    /// <summary>One record with the refunds and the reversal that point at it (PRD A1); <see cref="EolentException.NotFound"/> when there is none.</summary>
    public async Task<PaymentDetail> GetDetailAsync(Guid id, CancellationToken cancellationToken)
    {
        var payment = await GetRequiredAsync(id, cancellationToken).ConfigureAwait(false);
        var followUps = await _store.ListPointingAtAsync([id], cancellationToken).ConfigureAwait(false);
        return new PaymentDetail(payment, [.. followUps.Where(static r => r.Kind == PaymentKinds.Refund)], followUps.FirstOrDefault(static r => r.Kind == PaymentKinds.Reversal));
    }

    /// <summary>The balance of an invoice (PRD B3); <see cref="EolentException.NotFound"/> when it has none, which is an invoice that has no record yet (P6).</summary>
    public async Task<PaymentBalance> GetBalanceRequiredAsync(Guid invoiceId, CancellationToken cancellationToken)
        => await _balances.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>A page of balances (PRD section 9).</summary>
    public Task<BalancePage> ListBalancesAsync(int limit, BalancePosition? after, bool descending, BalanceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return _balances.ListAsync(limit, after, descending, filter, cancellationToken);
    }

    /// <summary>How many balances match.</summary>
    public Task<int> CountBalancesAsync(BalanceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return _balances.CountAsync(filter, cancellationToken);
    }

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

    /// <summary>Only a payment is refunded; a refund or a reversal is not (P3).</summary>
    public const string RefundOfNonPayment = "Payments.Payment.RefundOfNonPayment";

    /// <summary>A reversed payment cannot be refunded (P3).</summary>
    public const string PaymentReversed = "Payments.Payment.PaymentReversed";

    /// <summary>The amount is more than the payment minus its refunds that are not reversed (P3). The argument <c>refundable</c> is what is left.</summary>
    public const string RefundExceedsPayment = "Payments.Payment.RefundExceedsPayment";

    /// <summary>A reversal is not reversed (P2).</summary>
    public const string ReversalOfReversal = "Payments.Payment.ReversalOfReversal";

    /// <summary>A record is reversed at most once (P2).</summary>
    public const string AlreadyReversed = "Payments.Payment.AlreadyReversed";

    /// <summary>A payment that has refunds which are not reversed cannot be reversed (P2).</summary>
    public const string HasRefunds = "Payments.Payment.HasRefunds";
}

