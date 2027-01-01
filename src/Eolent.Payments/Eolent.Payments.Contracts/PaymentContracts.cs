using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Payments.Contracts;

/// <summary>The states of a balance, as other modules see them (PRD P5). Invoicing has no <c>overpaid</c> (PRD B2).</summary>
public static class PaymentBalanceStates
{
    /// <summary>Nothing is paid and something is owed.</summary>
    public const string Unpaid = "unpaid";

    /// <summary>Something is paid, and less than the grand total.</summary>
    public const string PartlyPaid = "partlyPaid";

    /// <summary>Exactly the grand total is paid.</summary>
    public const string Paid = "paid";

    /// <summary>More than the grand total is paid.</summary>
    public const string Overpaid = "overpaid";
}

/// <summary>
/// A payment record as another module sees it (PRD K1). The amounts are signed: positive when the record adds to what the seller holds, so that the sum over the records of an invoice is the sum paid.
/// The free note and the user who recorded it are not part of it (K2). A record is never changed or deleted, so what this holds stays true.
/// </summary>
/// <param name="Id">The identifier.</param>
/// <param name="SellerId">The seller.</param>
/// <param name="InvoiceId">The invoice, or null.</param>
/// <param name="InvoiceNumber">The document number of the invoice when the record was made, or null.</param>
/// <param name="Kind"><c>payment</c>, <c>refund</c> or <c>reversal</c>.</param>
/// <param name="OriginalPaymentId">For a refund or a reversal, the record it points at.</param>
/// <param name="Method">How the money moved.</param>
/// <param name="Channel">Where the payer was.</param>
/// <param name="PaidAt">When the money was received, in UTC.</param>
/// <param name="Amount">The signed amount.</param>
/// <param name="Currency">The currency.</param>
/// <param name="AccountingAmount">The signed amount in the accounting currency of the seller.</param>
/// <param name="AccountingCurrency">The accounting currency of the seller.</param>
/// <param name="LocationCode">A free code for the shop.</param>
/// <param name="RegisterCode">A free code for the cash register.</param>
/// <param name="ReceiptNumber">A free code for the receipt.</param>
/// <param name="RecordedAtConfirmation">Whether the record was made when the invoice was confirmed.</param>
/// <param name="RecordedAt">When it was recorded, in UTC.</param>
public sealed record PaymentInfo(
    Guid Id,
    Guid SellerId,
    Guid? InvoiceId,
    string? InvoiceNumber,
    string Kind,
    Guid? OriginalPaymentId,
    string Method,
    string Channel,
    DateTimeOffset PaidAt,
    decimal Amount,
    string Currency,
    decimal AccountingAmount,
    string AccountingCurrency,
    string? LocationCode,
    string? RegisterCode,
    string? ReceiptNumber,
    bool RecordedAtConfirmation,
    DateTimeOffset RecordedAt);

/// <summary>The balance of an invoice as another module sees it (PRD K1, B3).</summary>
/// <param name="InvoiceId">The invoice.</param>
/// <param name="SellerId">Its seller.</param>
/// <param name="InvoiceNumber">Its document number.</param>
/// <param name="Currency">Its currency.</param>
/// <param name="GrandTotal">Its grand total.</param>
/// <param name="PaidAmount">The sum of the signed amounts of its records.</param>
/// <param name="Outstanding">What is still to be paid; zero when it is paid or overpaid.</param>
/// <param name="State">See <see cref="PaymentBalanceStates"/>.</param>
/// <param name="Version">1 when the balance comes into being, and one more with every change of the records.</param>
/// <param name="UpdatedAt">When it last changed, in UTC.</param>
public sealed record PaymentBalanceInfo(
    Guid InvoiceId,
    Guid SellerId,
    string? InvoiceNumber,
    string Currency,
    decimal GrandTotal,
    decimal PaidAmount,
    decimal Outstanding,
    string State,
    long Version,
    DateTimeOffset UpdatedAt)
{
    /// <summary>The credited total of the confirmed credit notes of the invoice, zero or negative (B4).</summary>
    public decimal CreditedTotal { get; init; }

    /// <summary>What the invoice asks for after its credit notes: the grand total plus the credited total.</summary>
    public decimal AmountDue { get; init; }
}

/// <summary>Reads the payment records of the current tenant (PRD K1). Records are never deleted, so an id that was handed out stays valid.</summary>
public interface IPaymentLookup
{
    /// <summary>A record by its id, or null.</summary>
    Task<PaymentInfo?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Every record of an invoice (payments, refunds and reversals), oldest <c>paidAt</c> first.</summary>
    Task<IReadOnlyList<PaymentInfo>> ListByInvoiceAsync(Guid invoiceId, CancellationToken cancellationToken);
}

/// <summary>Reads the balances of invoices in the current tenant (PRD K1, B3). An invoice that has no balance yet (PRD P6) has none to return.</summary>
public interface IPaymentBalanceLookup
{
    /// <summary>The balance of one invoice, or null.</summary>
    Task<PaymentBalanceInfo?> GetAsync(Guid invoiceId, CancellationToken cancellationToken);

    /// <summary>The balances of many invoices at once; an invoice without a balance is left out.</summary>
    Task<IReadOnlyList<PaymentBalanceInfo>> GetManyAsync(IReadOnlyCollection<Guid> invoiceIds, CancellationToken cancellationToken);
}
