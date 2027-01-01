using System;
using System.Text.Json.Serialization;

namespace Eolent.Payments.Contracts;

/// <summary>The events of the Payments module (PRD section 7).</summary>
public static class PaymentEvents
{
    /// <summary>Money was received (kind <c>payment</c>).</summary>
    public const string Received = "payments.payment.received";

    /// <summary>Money was given back for an earlier payment (kind <c>refund</c>).</summary>
    public const string Refunded = "payments.payment.refunded";

    /// <summary>A record made by mistake was cancelled (kind <c>reversal</c>).</summary>
    public const string Reversed = "payments.payment.reversed";

    /// <summary>The balance of an invoice changed.</summary>
    public const string BalanceChanged = "payments.invoice.balance-changed";

    /// <summary>The balance of an invoice entered <c>paid</c> or <c>overpaid</c>.</summary>
    public const string InvoicePaid = "payments.invoice.paid";
}

/// <summary>
/// The <c>data</c> of <c>payments.payment.received</c>, <c>.refunded</c> and <c>.reversed</c> (PRD section 7, K2). Amounts are signed as in the record. It holds no person and no note; an absent optional value is left out.
/// </summary>
/// <param name="PaymentId">The record.</param>
/// <param name="SellerId">The seller.</param>
/// <param name="InvoiceId">The invoice, when the record has one.</param>
/// <param name="InvoiceNumber">The number of the invoice, when it has one.</param>
/// <param name="Kind"><c>payment</c>, <c>refund</c> or <c>reversal</c>.</param>
/// <param name="Method">How the money was paid.</param>
/// <param name="Channel">How the payer paid.</param>
/// <param name="PaidAt">When the money moved.</param>
/// <param name="Amount">The signed amount.</param>
/// <param name="Currency">The currency of the amount.</param>
/// <param name="AccountingAmount">The signed amount in the seller's accounting currency.</param>
/// <param name="AccountingCurrency">The accounting currency.</param>
/// <param name="LocationCode">The shop, when given.</param>
/// <param name="RegisterCode">The cash register, when given.</param>
/// <param name="ReceiptNumber">The receipt, when given.</param>
/// <param name="RecordedAtConfirmation">Whether the module recorded it when the invoice was confirmed (P7).</param>
/// <param name="OriginalPaymentId">The record a refund or a reversal points at; absent for a payment.</param>
public sealed record PaymentRecordEventData(
    Guid PaymentId,
    Guid SellerId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? InvoiceId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InvoiceNumber,
    string Kind,
    string Method,
    string Channel,
    DateTimeOffset PaidAt,
    decimal Amount,
    string Currency,
    decimal AccountingAmount,
    string AccountingCurrency,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LocationCode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RegisterCode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReceiptNumber,
    bool RecordedAtConfirmation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OriginalPaymentId);

/// <summary>The <c>data</c> of <c>payments.invoice.balance-changed</c> (PRD B1). The state may be <c>overpaid</c>; Invoicing has none and is told <c>paid</c> (B2).</summary>
/// <param name="InvoiceId">The invoice.</param>
/// <param name="State"><c>unpaid</c>, <c>partlyPaid</c>, <c>paid</c> or <c>overpaid</c>.</param>
/// <param name="GrandTotal">The grand total of the invoice.</param>
/// <param name="PaidAmount">The sum of the records of the invoice.</param>
/// <param name="Outstanding">What is left to pay, never below zero.</param>
/// <param name="Currency">The currency of the amounts.</param>
/// <param name="Version">The version of the balance, from 1; it grows by one with every change.</param>
/// <param name="CreditedTotal">The credited total of the invoice's credit notes, zero or negative: what is due is the grand total plus this.</param>
public sealed record BalanceChangedEventData(Guid InvoiceId, string State, decimal GrandTotal, decimal PaidAmount, decimal Outstanding, string Currency, long Version, decimal CreditedTotal = 0m);

/// <summary>The <c>data</c> of <c>payments.invoice.paid</c> (PRD B1): the balance entered <c>paid</c> or <c>overpaid</c>. A credit note can do that without a record; the three fields of the record are then left out.</summary>
/// <param name="InvoiceId">The invoice.</param>
/// <param name="InvoiceNumber">Its number.</param>
/// <param name="SellerId">The seller.</param>
/// <param name="GrandTotal">The grand total of the invoice.</param>
/// <param name="PaidAmount">The sum of the records of the invoice.</param>
/// <param name="Currency">The currency of the amounts.</param>
/// <param name="PaymentId">The record that moved the balance.</param>
/// <param name="Kind">Its kind.</param>
/// <param name="PaidAt">Its <c>paidAt</c>; for the reversal of a refund the time of that correction.</param>
public sealed record InvoicePaidEventData(Guid InvoiceId, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InvoiceNumber, Guid SellerId, decimal GrandTotal, decimal PaidAmount, string Currency,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? PaidAt);
