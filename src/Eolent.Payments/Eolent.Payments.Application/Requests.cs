using System;
using System.Text.RegularExpressions;
using Eolent.Payments.Domain;
using FluentValidation;

namespace Eolent.Payments.Application;

/// <summary>What a client sends to record a payment (PRD R1).</summary>
/// <param name="SellerId">The seller the money belongs to.</param>
/// <param name="Method">How the money moved, see <see cref="PaymentMethods"/>.</param>
/// <param name="PaidAt">When the money was received, or when the payment order was given if that was earlier, with any offset (R2).</param>
/// <param name="Amount">The amount, greater than zero, with at most two decimals.</param>
/// <param name="Currency">The currency, ISO 4217 in upper case.</param>
/// <param name="InvoiceId">The confirmed invoice the payment is for, if any.</param>
/// <param name="Channel">Where the payer was; the default of the method when null (H1).</param>
/// <param name="AccountingAmount">The amount in the seller's accounting currency; only for a payment without an invoice in another currency (R3).</param>
/// <param name="LocationCode">A free code for the shop.</param>
/// <param name="RegisterCode">A free code for the cash register.</param>
/// <param name="ReceiptNumber">A free code for the receipt.</param>
/// <param name="Note">A free note.</param>
public sealed record RecordPayment(
    Guid? SellerId,
    string? Method,
    DateTimeOffset? PaidAt,
    decimal? Amount,
    string? Currency,
    Guid? InvoiceId = null,
    string? Channel = null,
    decimal? AccountingAmount = null,
    string? LocationCode = null,
    string? RegisterCode = null,
    string? ReceiptNumber = null,
    string? Note = null);

/// <summary>What a client sends to refund a payment (PRD P3, section 9). The amount is positive; the record keeps it negative.</summary>
/// <param name="Method">How the money is given back, see <see cref="PaymentMethods"/>; it may differ from the payment's.</param>
/// <param name="PaidAt">When the money was given back, with any offset (R2).</param>
/// <param name="Amount">The amount, greater than zero, with at most two decimals, and at most what the payment still holds.</param>
/// <param name="Channel">Where the payer was; the default of the method when null (H1).</param>
/// <param name="LocationCode">A free code for the shop.</param>
/// <param name="RegisterCode">A free code for the cash register.</param>
/// <param name="ReceiptNumber">A free code for the receipt.</param>
/// <param name="Note">A free note.</param>
public sealed record RefundPayment(
    string? Method,
    DateTimeOffset? PaidAt,
    decimal? Amount,
    string? Channel = null,
    string? LocationCode = null,
    string? RegisterCode = null,
    string? ReceiptNumber = null,
    string? Note = null);

/// <summary>What a client sends to reverse a payment or a refund (PRD P2).</summary>
/// <param name="PaidAt">The time of the correction, with any offset.</param>
/// <param name="Note">A free note.</param>
public sealed record ReversePayment(DateTimeOffset? PaidAt, string? Note = null);

/// <summary>Currency codes shared by the validators.</summary>
public static partial class PaymentRules
{
    /// <summary>The longest location, register and receipt code.</summary>
    public const int MaxCodeLength = 50;

    /// <summary>The longest note.</summary>
    public const int MaxNoteLength = 1000;

    [GeneratedRegex("^[A-Z]{3}$")]
    private static partial Regex CurrencyCode();

    /// <summary>Whether the text is an ISO 4217 code in upper case.</summary>
    public static bool IsCurrency(string? code) => code is not null && CurrencyCode().IsMatch(code);
}

/// <summary>The rules of a new payment that need no other data (R1).</summary>
public sealed class RecordPaymentValidator : AbstractValidator<RecordPayment>
{
    /// <summary>Creates the validator.</summary>
    public RecordPaymentValidator()
    {
        RuleFor(static p => p.SellerId).NotNull();
        RuleFor(static p => p.Method).Must(static m => PaymentMethods.IsValid(m)).WithMessage("not a payment method");
        RuleFor(static p => p.PaidAt).NotNull();
        RuleFor(static p => p.Amount).NotNull().GreaterThan(0m).LessThanOrEqualTo(MoneyRules.Max);
        RuleFor(static p => p.Amount).Must(static a => a is null || MoneyRules.HasValidDecimals(a.Value)).WithMessage("an amount has at most two decimals");
        RuleFor(static p => p.Currency).Must(static c => PaymentRules.IsCurrency(c)).WithMessage("currency is an ISO 4217 code in upper case");
        RuleFor(static p => p.Channel).Must(static c => c is null || PaymentChannels.IsValid(c)).WithMessage("not a channel");
        RuleFor(static p => p.AccountingAmount).GreaterThan(0m).LessThanOrEqualTo(MoneyRules.Max).When(static p => p.AccountingAmount is not null);
        RuleFor(static p => p.AccountingAmount).Must(static a => a is null || MoneyRules.HasValidDecimals(a.Value)).WithMessage("an amount has at most two decimals");
        RuleFor(static p => p.LocationCode).MaximumLength(PaymentRules.MaxCodeLength);
        RuleFor(static p => p.RegisterCode).MaximumLength(PaymentRules.MaxCodeLength);
        RuleFor(static p => p.ReceiptNumber).MaximumLength(PaymentRules.MaxCodeLength);
        RuleFor(static p => p.Note).MaximumLength(PaymentRules.MaxNoteLength);
    }
}

/// <summary>The rules of a refund that need no other data (P3).</summary>
public sealed class RefundPaymentValidator : AbstractValidator<RefundPayment>
{
    /// <summary>Creates the validator.</summary>
    public RefundPaymentValidator()
    {
        RuleFor(static p => p.Method).Must(static m => PaymentMethods.IsValid(m)).WithMessage("not a payment method");
        RuleFor(static p => p.PaidAt).NotNull();
        RuleFor(static p => p.Amount).NotNull().GreaterThan(0m).LessThanOrEqualTo(MoneyRules.Max);
        RuleFor(static p => p.Amount).Must(static a => a is null || MoneyRules.HasValidDecimals(a.Value)).WithMessage("an amount has at most two decimals");
        RuleFor(static p => p.Channel).Must(static c => c is null || PaymentChannels.IsValid(c)).WithMessage("not a channel");
        RuleFor(static p => p.LocationCode).MaximumLength(PaymentRules.MaxCodeLength);
        RuleFor(static p => p.RegisterCode).MaximumLength(PaymentRules.MaxCodeLength);
        RuleFor(static p => p.ReceiptNumber).MaximumLength(PaymentRules.MaxCodeLength);
        RuleFor(static p => p.Note).MaximumLength(PaymentRules.MaxNoteLength);
    }
}

/// <summary>The rules of a reversal that need no other data (P2).</summary>
public sealed class ReversePaymentValidator : AbstractValidator<ReversePayment>
{
    /// <summary>Creates the validator.</summary>
    public ReversePaymentValidator()
    {
        RuleFor(static p => p.PaidAt).NotNull();
        RuleFor(static p => p.Note).MaximumLength(PaymentRules.MaxNoteLength);
    }
}
