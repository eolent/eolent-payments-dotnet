using System;
using Eolent.Kernel.Tenants;

namespace Eolent.Payments.Domain;

/// <summary>
/// One recorded movement of money for a seller (PRD section 3). It is immutable: nothing sets a property after the record is made, and a mistake is cancelled by a reversal, which is a new record (P2).
/// Tenant-scoped. The invoice, the seller and the original payment are held by id, with no foreign key to another module (ADR 0009).
/// </summary>
public sealed class Payment : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; init; }

    /// <summary>The tenant. The data layer sets it.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The seller of Invoicing the money belongs to.</summary>
    public Guid SellerId { get; init; }

    /// <summary>The invoice the record is for, or null.</summary>
    public Guid? InvoiceId { get; init; }

    /// <summary>The document number of the invoice when the record was made, or null.</summary>
    public string? InvoiceNumber { get; init; }

    /// <summary>See <see cref="PaymentKinds"/>.</summary>
    public string Kind { get; init; } = PaymentKinds.Payment;

    /// <summary>For a refund or a reversal, the record it points at.</summary>
    public Guid? OriginalPaymentId { get; init; }

    /// <summary>
    /// For a refund or a reversal, its place among the records that point at the same original: 1 for the first, 2 for the next. A payment has none. The database holds it unique per original, so two requests that
    /// arrive at the same time and both read the same records cannot both be saved: the second one loses (PRD X1).
    /// </summary>
    public int? Sequence { get; init; }

    /// <summary>See <see cref="PaymentMethods"/>.</summary>
    public string Method { get; init; } = string.Empty;

    /// <summary>See <see cref="PaymentChannels"/>.</summary>
    public string Channel { get; init; } = string.Empty;

    /// <summary>When the money was received, in UTC (R2).</summary>
    public DateTimeOffset PaidAt { get; init; }

    /// <summary>The amount, signed as in PRD section 3: positive when the record adds to what the seller holds.</summary>
    public decimal Amount { get; init; }

    /// <summary>The currency, ISO 4217.</summary>
    public string Currency { get; init; } = string.Empty;

    /// <summary>The amount in the accounting currency of the seller, with the same sign (R3).</summary>
    public decimal AccountingAmount { get; init; }

    /// <summary>The accounting currency of the seller.</summary>
    public string AccountingCurrency { get; init; } = string.Empty;

    /// <summary>A free code for the shop; the module does not interpret it.</summary>
    public string? LocationCode { get; init; }

    /// <summary>A free code for the cash register; the module does not interpret it.</summary>
    public string? RegisterCode { get; init; }

    /// <summary>A free code for the receipt; the module does not interpret it.</summary>
    public string? ReceiptNumber { get; init; }

    /// <summary>A free note. It is never part of an event (K2).</summary>
    public string? Note { get; init; }

    /// <summary>Whether the record was made when the invoice was confirmed (P7).</summary>
    public bool RecordedAtConfirmation { get; init; }

    /// <summary>The user who recorded it, or null when no user did.</summary>
    public Guid? RecordedBy { get; init; }

    /// <summary>When it was recorded, in UTC.</summary>
    public DateTimeOffset RecordedAt { get; init; }

    /// <summary>The accounting amount of a payment for an invoice: <c>amount × rate</c>, rounded half away from zero (R3).</summary>
    public static decimal AccountingAmountFor(decimal amount, decimal conversionRate) => MoneyRules.Round(amount * conversionRate);
}
