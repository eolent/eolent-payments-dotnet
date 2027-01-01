using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Payments.Contracts;
using Eolent.Payments.Domain;

namespace Eolent.Payments.Application;

/// <summary>What the module offers other modules about records and balances (PRD K1), over the stores of the current tenant. Records are never deleted, so what is handed out stays valid.</summary>
public sealed class PaymentLookups : IPaymentLookup, IPaymentBalanceLookup
{
    private const int PageSize = 200;

    private readonly IPaymentStore _payments;
    private readonly IPaymentBalanceStore _balances;

    /// <summary>Creates the lookups.</summary>
    public PaymentLookups(IPaymentStore payments, IPaymentBalanceStore balances)
    {
        ArgumentNullException.ThrowIfNull(payments);
        ArgumentNullException.ThrowIfNull(balances);
        _payments = payments;
        _balances = balances;
    }

    /// <inheritdoc />
    public async Task<PaymentInfo?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var payment = await _payments.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return payment is null ? null : Info(payment);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PaymentInfo>> ListByInvoiceAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        var all = new List<PaymentInfo>();
        PaymentPosition? after = null;
        var filter = new PaymentFilter(InvoiceId: invoiceId);
        while (true)
        {
            var page = await _payments.ListAsync(PageSize, after, false, filter, cancellationToken).ConfigureAwait(false);
            all.AddRange(page.Items.Select(Info));
            if (!page.HasMore)
            {
                return all;
            }

            after = new PaymentPosition(page.Items[^1].PaidAt, page.Items[^1].Id);
        }
    }

    /// <inheritdoc />
    async Task<PaymentBalanceInfo?> IPaymentBalanceLookup.GetAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        var balance = await _balances.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        return balance is null ? null : Info(balance);
    }

    /// <inheritdoc />
    async Task<IReadOnlyList<PaymentBalanceInfo>> IPaymentBalanceLookup.GetManyAsync(IReadOnlyCollection<Guid> invoiceIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoiceIds);
        return [.. (await _balances.GetManyAsync(invoiceIds, cancellationToken).ConfigureAwait(false)).Select(Info)];
    }

    private static PaymentInfo Info(Payment p) => new(
        p.Id, p.SellerId, p.InvoiceId, p.InvoiceNumber, p.Kind, p.OriginalPaymentId, p.Method, p.Channel, p.PaidAt, p.Amount, p.Currency, p.AccountingAmount, p.AccountingCurrency,
        p.LocationCode, p.RegisterCode, p.ReceiptNumber, p.RecordedAtConfirmation, p.RecordedAt);

    private static PaymentBalanceInfo Info(PaymentBalance b) => new(b.InvoiceId, b.SellerId, b.InvoiceNumber, b.Currency, b.GrandTotal, b.PaidAmount, b.Outstanding, b.State, b.Version, b.UpdatedAt) { CreditedTotal = b.CreditedTotal, AmountDue = b.AmountDue };
}
