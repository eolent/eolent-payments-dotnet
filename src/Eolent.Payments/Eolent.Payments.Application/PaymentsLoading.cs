using System;
using System.Collections.Generic;
using System.Linq;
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
/// <see cref="PaidOnly"/>: one payment of what is open on the invoice, with the paid date, or the due date when it holds none. A negative amount is money given back: it is loaded as a refund of a payment of the invoice,
/// the one <see cref="OriginalPaymentId"/> names, or else the latest one before it that has that much left.
/// </summary>
public sealed record LoadPayment(
    Guid? InvoiceId, decimal? Amount = null, DateOnly? PaidOn = null, DateTimeOffset? PaidAt = null, bool PaidOnly = false, string? Method = null, string? Channel = null, decimal? AccountingAmount = null, string? ReceiptNumber = null, string? Note = null, Guid? OriginalPaymentId = null);

/// <summary>
/// The loading operation of the module (hub spec/load.md section 5): an old payment becomes a payment, the balance of its invoice and the payment state in Invoicing in one unit of work, because a load publishes no events. A
/// paid state never comes without a payment. It runs only inside a load.
/// </summary>
public sealed class PaymentsLoading
{
    /// <summary>The rules a payment may be loaded against.</summary>
    public static IReadOnlyList<string> Marks { get; } = ["Payments.Legacy.PaidWithoutPayment", "Payments.Legacy.PaidDateUnknown", "Payments.Legacy.RefundOfPayment", "Payments.Legacy.PaidOnlyReplaced"];

    /// <summary>The code by which a row is left out: an invoice known only as paid that asks for nothing more, credited in full or covered by its payments.</summary>
    public const string NothingOpen = "Payments.Legacy.NothingOpen";

    // The note of the payment written for an invoice that was only known as paid, and how the load knows it again when the old system has the payment itself later.
    private const string PaidOnlyNote = "Loaded from an old system that holds only that the invoice was paid.";

    private const int Page = 200;

    private readonly IPaymentStore _store;
    private readonly IPaymentBalanceStore _balances;
    private readonly IInvoiceLookup _invoices;
    private readonly IInvoicePaymentState _state;
    private readonly IInvoicingMigration _migration;
    private readonly IIdGenerator _ids;
    private readonly IUnitOfWork _unit;
    private readonly TimeProvider _time;

    /// <summary>Creates the loading operation.</summary>
    public PaymentsLoading(IPaymentStore store, IPaymentBalanceStore balances, IInvoiceLookup invoices, IInvoicePaymentState state, IInvoicingMigration migration, IIdGenerator ids, IUnitOfWork unit, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(balances);
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(migration);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(time);
        _store = store;
        _balances = balances;
        _invoices = invoices;
        _state = state;
        _migration = migration;
        _ids = ids;
        _unit = unit;
        _time = time;
    }

    /// <summary>Loads a payment.</summary>
    public async Task<Guid> CreateAsync(LoadPayment request, Action<string, string?> mark, Action<string> leaveOut, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(mark);
        ArgumentNullException.ThrowIfNull(leaveOut);
        if (!LoadScope.IsActive)
        {
            throw new InvalidOperationException("A loading operation runs only inside a load (hub spec/load.md section 2).");
        }

        var id = _ids.NewId();
        var invoiceId = request.InvoiceId ?? throw Refused("Eolent.Validation.Required", "invoiceId");
        var invoice = await _invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false) ?? throw Refused(PaymentErrors.InvoiceNotConfirmed, "invoiceId");
        var balance = await _balances.FindForUpdateAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        var paidOnly = request.PaidOnly;
        var refund = !paidOnly && request.Amount < 0m;
        var amount = refund ? -request.Amount!.Value : request.Amount ?? (paidOnly ? invoice.GrandTotal + invoice.CreditedTotal - (balance?.PaidAmount ?? 0m) : throw Refused("Eolent.Validation.Required", "amount"));
        if (paidOnly && request.Amount is null && amount <= 0m)
        {
            // Nothing to write: the call does not return.
            leaveOut(NothingOpen);
        }

        // The database holds the sign of a record and the two decimals of money.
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

        var note = paidOnly ? $"{PaidOnlyNote} {request.Note}".Trim() : request.Note;
        var noteTooLong = note?.Length > PaymentRules.MaxNoteLength;
        if (noteTooLong || request.ReceiptNumber?.Length > PaymentRules.MaxCodeLength)
        {
            throw Refused("Eolent.Validation.TooLong", noteTooLong ? "note" : "receiptNumber");
        }

        // Noon keeps the day what it is in every time zone of Europe and America.
        var paidAt = request.PaidAt?.ToUniversalTime() ?? new DateTimeOffset((request.PaidOn ?? invoice.DueDate).ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        paidAt = paidAt.AddTicks(-(paidAt.Ticks % 10));
        var now = _time.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % 10));
        Payment? original = null;
        int? sequence = null;
        if (refund)
        {
            (original, sequence) = await OriginalOfAsync(invoiceId, request.OriginalPaymentId, amount, paidAt, cancellationToken).ConfigureAwait(false);
        }

        var accounting = request.AccountingAmount is { } given ? (refund ? Math.Abs(given) : given) : Payment.AccountingAmountFor(amount, invoice.ConversionRate);
        var signed = refund ? -amount : amount;
        var payment = new Payment
        {
            Id = id,
            SellerId = invoice.SellerId,
            InvoiceId = invoiceId,
            InvoiceNumber = invoice.DocumentNumber,
            Kind = refund ? PaymentKinds.Refund : PaymentKinds.Payment,
            OriginalPaymentId = original?.Id,
            Sequence = sequence,
            Method = method!,
            Channel = channel,
            PaidAt = paidAt,
            Amount = signed,
            Currency = invoice.Currency,
            AccountingAmount = refund ? -accounting : accounting,
            AccountingCurrency = invoice.AccountingCurrency,
            ReceiptNumber = string.IsNullOrWhiteSpace(request.ReceiptNumber) ? null : request.ReceiptNumber.Trim(),
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            RecordedAt = now,
        };
        _store.Add(payment);
        var replaced = !paidOnly && !refund && balance is not null && await ReversePaidOnlyAsync(invoiceId, balance, now, cancellationToken).ConfigureAwait(false);
        if (balance is null)
        {
            balance = PaymentBalance.Open(invoiceId, invoice.SellerId, invoice.DocumentNumber, invoice.Currency, invoice.GrandTotal, signed, now, invoice.CreditedTotal);
            _balances.Add(balance);
        }
        else
        {
            // A load publishes no events: a credit note loaded since the balance came into being is taken here.
            balance.Credit(invoice.CreditedTotal, now);
            balance.Apply(signed, now);
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        await TellAsync(balance, cancellationToken).ConfigureAwait(false);
        if (refund && request.OriginalPaymentId is null)
        {
            mark("Payments.Legacy.RefundOfPayment", "amount");
        }

        if (replaced)
        {
            mark("Payments.Legacy.PaidOnlyReplaced", "amount");
        }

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

    /// <summary>
    /// After the payments: every loaded invoice that none of them is for gets the balance an invoice confirmed in the application has from its confirmation, and is unpaid from then on. Invoices of an old system that says
    /// nothing about payments are not asked about. It does nothing a second time.
    /// </summary>
    public async Task OpenBalancesAsync(CancellationToken cancellationToken)
    {
        if (!LoadScope.IsActive)
        {
            throw new InvalidOperationException("A loading operation runs only inside a load (hub spec/load.md section 2).");
        }

        Guid? after = null;
        IReadOnlyList<Guid> page;
        do
        {
            page = await _migration.ListAwaitingPaymentStateAsync(Page, after, cancellationToken).ConfigureAwait(false);
            foreach (var invoiceId in page)
            {
                after = invoiceId;
                var invoice = await _invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("A loaded invoice is not found.");

                // An invoice below zero asks for no money; its state stays unknown, because "paid" would claim a payment.
                if (invoice.GrandTotal < 0m)
                {
                    continue;
                }

                var balance = await _balances.FindForUpdateAsync(invoiceId, cancellationToken).ConfigureAwait(false);
                if (balance is null)
                {
                    var now = _time.GetUtcNow();
                    balance = PaymentBalance.Open(invoiceId, invoice.SellerId, invoice.DocumentNumber, invoice.Currency, invoice.GrandTotal, 0m, now.AddTicks(-(now.Ticks % 10)), invoice.CreditedTotal);
                    _balances.Add(balance);
                    await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                await TellAsync(balance, cancellationToken).ConfigureAwait(false);
            }
        }
        while (page.Count == Page);
    }

    // An invoice known only as paid was given one payment for that. When the old system has a payment of it after all, that one tells what was paid: the made one is reversed, or the money would be there twice.
    private async Task<bool> ReversePaidOnlyAsync(Guid invoiceId, PaymentBalance balance, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var payments = (await _store.ListAsync(Page, null, true, new PaymentFilter(InvoiceId: invoiceId, Kind: PaymentKinds.Payment), cancellationToken).ConfigureAwait(false)).Items;
        foreach (var made in payments.Where(static p => p.Note?.StartsWith(PaidOnlyNote, StringComparison.Ordinal) == true))
        {
            // A reversed one is done with; one that money was given back of is left as it is.
            var followUps = await _store.ListPointingAtAsync([made.Id], cancellationToken).ConfigureAwait(false);
            if (followUps.Count > 0)
            {
                continue;
            }

            _store.Add(new Payment
            {
                Id = _ids.NewId(),
                SellerId = made.SellerId,
                InvoiceId = made.InvoiceId,
                InvoiceNumber = made.InvoiceNumber,
                Kind = PaymentKinds.Reversal,
                OriginalPaymentId = made.Id,
                Sequence = 1,
                Method = made.Method,
                Channel = made.Channel,
                PaidAt = made.PaidAt,
                Amount = -made.Amount,
                Currency = made.Currency,
                AccountingAmount = -made.AccountingAmount,
                AccountingCurrency = made.AccountingCurrency,
                RecordedAt = now,
            });
            balance.Apply(-made.Amount, now);
            return true;
        }

        return false;
    }

    private Task<bool> TellAsync(PaymentBalance balance, CancellationToken cancellationToken)
        => _state.UpdateAsync(balance.InvoiceId, balance.State == BalanceStates.Overpaid ? InvoicePaymentStates.Paid : balance.State, Math.Max(0m, balance.PaidAmount), balance.Version, cancellationToken);

    // The payment a refund of the old system gives back, and the number of the refund among what points at it (PRD P3): the one the mapping names, or else the latest payment of the invoice not after the refund, then
    // any, that has that much left.
    private async Task<(Payment Original, int Sequence)> OriginalOfAsync(Guid invoiceId, Guid? named, decimal amount, DateTimeOffset paidAt, CancellationToken cancellationToken)
    {
        IReadOnlyList<Payment> candidates = named is { } id
            ? await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) is { Kind: PaymentKinds.Payment } one && one.InvoiceId == invoiceId ? [one] : []
            : (await _store.ListAsync(Page, null, true, new PaymentFilter(InvoiceId: invoiceId, Kind: PaymentKinds.Payment), cancellationToken).ConfigureAwait(false)).Items;
        var followUps = await _store.ListPointingAtAsync([.. candidates.Select(static c => c.Id)], cancellationToken).ConfigureAwait(false);
        var undone = await _store.ListPointingAtAsync([.. followUps.Select(static f => f.Id)], cancellationToken).ConfigureAwait(false);
        var reversed = followUps.Concat(undone).Where(static f => f.Kind == PaymentKinds.Reversal).Select(static f => f.OriginalPaymentId).ToHashSet();
        foreach (var candidate in candidates.OrderByDescending(c => c.PaidAt <= paidAt).ThenByDescending(static c => c.PaidAt))
        {
            var own = followUps.Where(f => f.OriginalPaymentId == candidate.Id).ToList();
            var left = candidate.Amount + own.Where(f => f.Kind == PaymentKinds.Refund && !reversed.Contains(f.Id)).Sum(static f => f.Amount);
            if (!reversed.Contains(candidate.Id) && amount <= left)
            {
                return (candidate, own.Count + 1);
            }
        }

        throw Refused("Payments.Legacy.RefundWithoutPayment", "amount");
    }

    private static EolentValidationException Refused(string code, string field) => new([new ValidationItem(code, "/" + field)]);
}
