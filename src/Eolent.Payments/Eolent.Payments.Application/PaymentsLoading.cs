using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Loading;
using Eolent.Kernel.Persistence;
using Eolent.Payments.Domain;

namespace Eolent.Payments.Application;

/// <summary>
/// A payment of an old system, against a loaded invoice. A row of its payments carries <see cref="Amount"/> and its date: <see cref="PaidOn"/> (a date) or <see cref="PaidAt"/> (a moment). An old system that holds only that an invoice was paid is loaded with
/// <see cref="PaidOnly"/>: one payment of what is open on the invoice, with the paid date, or the due date when it holds none.
/// </summary>
public sealed record LoadPayment(
    Guid? InvoiceId, decimal? Amount = null, DateOnly? PaidOn = null, DateTimeOffset? PaidAt = null, bool PaidOnly = false, string? Method = null, string? Channel = null, decimal? AccountingAmount = null, string? ReceiptNumber = null, string? Note = null);

/// <summary>
/// The loading operation of the module (hub spec/load.md section 5): an old payment becomes a payment, the balance of its invoice and the payment state in Invoicing in one unit of work, because a load publishes no events. A
/// paid state never comes without a payment. It runs only inside a load.
/// </summary>
public sealed class PaymentsLoading
{
    /// <summary>The rules a payment may be loaded against.</summary>
    public static IReadOnlyList<string> Marks { get; } = ["Payments.Legacy.PaidWithoutPayment", "Payments.Legacy.PaidDateUnknown"];

    private readonly IPaymentStore _store;
    private readonly IPaymentBalanceStore _balances;
    private readonly IInvoiceLookup _invoices;
    private readonly IInvoicePaymentState _state;
    private readonly IIdGenerator _ids;
    private readonly IUnitOfWork _unit;
    private readonly TimeProvider _time;

    /// <summary>Creates the loading operation.</summary>
    public PaymentsLoading(IPaymentStore store, IPaymentBalanceStore balances, IInvoiceLookup invoices, IInvoicePaymentState state, IIdGenerator ids, IUnitOfWork unit, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(balances);
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(time);
        _store = store;
        _balances = balances;
        _invoices = invoices;
        _state = state;
        _ids = ids;
        _unit = unit;
        _time = time;
    }

    /// <summary>Loads a payment.</summary>
    public async Task<Guid> CreateAsync(LoadPayment request, Action<string, string?> mark, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(mark);
        if (!LoadScope.IsActive)
        {
            throw new InvalidOperationException("A loading operation runs only inside a load (hub spec/load.md section 2).");
        }

        var id = _ids.NewId();
        var invoiceId = request.InvoiceId ?? throw Refused("Eolent.Validation.Required", "invoiceId");
        var invoice = await _invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false) ?? throw Refused(PaymentErrors.InvoiceNotConfirmed, "invoiceId");
        var balance = await _balances.FindForUpdateAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        var paidOnly = request.PaidOnly;
        var amount = request.Amount ?? (paidOnly ? invoice.GrandTotal + invoice.CreditedTotal - (balance?.PaidAmount ?? 0m) : throw Refused("Eolent.Validation.Required", "amount"));
        if (paidOnly && request.Amount is null && amount <= 0m)
        {
            throw Refused("Payments.Legacy.NothingOpen", "amount");
        }

        // The database holds the sign of a payment and the two decimals of money; a refund or a correction of the old system is not a payment.
        if (amount <= 0m || amount > MoneyRules.Max || !MoneyRules.HasValidDecimals(amount))
        {
            throw Refused("Eolent.Validation.Invalid", "amount");
        }

        var method = string.IsNullOrWhiteSpace(request.Method) ? invoice.PaymentMethod : request.Method;
        if (!PaymentMethods.IsValid(method))
        {
            throw Refused("Eolent.Validation.Invalid", "method");
        }

        var channel = request.Channel ?? (method is PaymentMethods.Cash or PaymentMethods.Card ? PaymentChannels.InPerson : PaymentChannels.Remote);
        if (!PaymentChannels.IsValid(channel))
        {
            throw Refused("Eolent.Validation.Invalid", "channel");
        }

        if (request.Note?.Length > 500 || request.ReceiptNumber?.Length > 100)
        {
            throw Refused("Eolent.Validation.TooLong", request.Note?.Length > 500 ? "note" : "receiptNumber");
        }

        // Noon keeps the day what it is in every time zone of Europe and America.
        var paidAt = request.PaidAt?.ToUniversalTime() ?? new DateTimeOffset((request.PaidOn ?? invoice.DueDate).ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var now = _time.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % 10));
        var payment = new Payment
        {
            Id = id,
            SellerId = invoice.SellerId,
            InvoiceId = invoiceId,
            InvoiceNumber = invoice.DocumentNumber,
            Kind = PaymentKinds.Payment,
            Method = method!,
            Channel = channel,
            PaidAt = paidAt.AddTicks(-(paidAt.Ticks % 10)),
            Amount = amount,
            Currency = invoice.Currency,
            AccountingAmount = request.AccountingAmount ?? Payment.AccountingAmountFor(amount, invoice.ConversionRate),
            AccountingCurrency = invoice.AccountingCurrency,
            ReceiptNumber = string.IsNullOrWhiteSpace(request.ReceiptNumber) ? null : request.ReceiptNumber.Trim(),
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            RecordedAt = now,
        };
        _store.Add(payment);
        if (balance is null)
        {
            balance = PaymentBalance.Open(invoiceId, invoice.SellerId, invoice.DocumentNumber, invoice.Currency, invoice.GrandTotal, amount, now);
            _balances.Add(balance);
        }
        else
        {
            balance.Apply(amount, now);
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        var state = balance.State == BalanceStates.Overpaid ? InvoicePaymentStates.Paid : balance.State;
        await _state.UpdateAsync(invoiceId, state, balance.PaidAmount, balance.Version, cancellationToken).ConfigureAwait(false);

        if (paidOnly)
        {
            mark("Payments.Legacy.PaidWithoutPayment", "amount");
        }

        if (request.PaidAt is null && request.PaidOn is null)
        {
            mark("Payments.Legacy.PaidDateUnknown", "paidAt");
        }

        return id;
    }

    private static EolentValidationException Refused(string code, string field) => new([new ValidationItem(code, "/" + field)]);
}
