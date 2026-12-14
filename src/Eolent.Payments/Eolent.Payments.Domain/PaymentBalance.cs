using System;
using Eolent.Kernel.Tenants;

namespace Eolent.Payments.Domain;

/// <summary>The states of a balance (PRD P5).</summary>
public static class BalanceStates
{
    /// <summary>Nothing is paid and something is owed.</summary>
    public const string Unpaid = "unpaid";

    /// <summary>Something is paid, and less than the grand total.</summary>
    public const string PartlyPaid = "partlyPaid";

    /// <summary>Exactly the grand total is paid; an invoice with a grand total of zero is paid.</summary>
    public const string Paid = "paid";

    /// <summary>More than the grand total is paid.</summary>
    public const string Overpaid = "overpaid";

    /// <summary>The state for a grand total and the sum of the signed amounts of the records (PRD P5).</summary>
    public static string For(decimal grandTotal, decimal paidAmount)
    {
        if (paidAmount == grandTotal)
        {
            return Paid;
        }

        if (paidAmount > grandTotal)
        {
            return Overpaid;
        }

        return paidAmount > 0m ? PartlyPaid : Unpaid;
    }
}

/// <summary>
/// What one invoice still owes (PRD section 3): its grand total, the sum of the signed amounts of its records, the state and a version that starts at 1 when the balance comes into being and grows by one with every change
/// of the records (B1, B2). It is computed from the records and never written by a client. It exists only from the first record of the invoice (P6). The version is also the concurrency token, so two records of one invoice
/// that are saved at the same time cannot both be applied to the same version (X1). Tenant-scoped; the invoice is held by id (ADR 0009) and the balance's id is the invoice's.
/// </summary>
public sealed class PaymentBalance : ITenantScoped
{
    /// <summary>The invoice, which is also the identifier of the balance.</summary>
    public Guid InvoiceId { get; init; }

    /// <summary>The tenant. The data layer sets it.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The seller of the invoice.</summary>
    public Guid SellerId { get; init; }

    /// <summary>The document number of the invoice.</summary>
    public string? InvoiceNumber { get; init; }

    /// <summary>The currency of the invoice.</summary>
    public string Currency { get; init; } = string.Empty;

    /// <summary>The grand total of the invoice. A confirmed invoice does not change, so it is read once.</summary>
    public decimal GrandTotal { get; init; }

    /// <summary>The sum of the signed amounts of the records of the invoice.</summary>
    public decimal PaidAmount { get; private set; }

    /// <summary>See <see cref="BalanceStates"/>.</summary>
    public string State { get; private set; } = BalanceStates.Unpaid;

    /// <summary>1 when the balance comes into being, and one more with every change; the concurrency token.</summary>
    public long Version { get; private set; }

    /// <summary>When the balance came into being, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the balance last changed, in UTC.</summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>What is still to be paid; zero when the invoice is paid or overpaid, because the surplus is shown by <see cref="PaidAmount"/>.</summary>
    public decimal Outstanding => Math.Max(0m, GrandTotal - PaidAmount);

    /// <summary>Opens the balance of an invoice with its first record: version 1.</summary>
    public static PaymentBalance Open(Guid invoiceId, Guid sellerId, string? invoiceNumber, string currency, decimal grandTotal, decimal firstAmount, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(currency);
        var balance = new PaymentBalance
        {
            InvoiceId = invoiceId,
            SellerId = sellerId,
            InvoiceNumber = invoiceNumber,
            Currency = currency,
            GrandTotal = grandTotal,
            CreatedAt = now,
        };
        balance.Change(firstAmount, now, 1);
        return balance;
    }

    /// <summary>Adds the signed amount of a new record: the sum, the state and the version move together.</summary>
    public void Apply(decimal signedAmount, DateTimeOffset now) => Change(signedAmount, now, Version + 1);

    private void Change(decimal signedAmount, DateTimeOffset now, long version)
    {
        PaidAmount += signedAmount;
        State = BalanceStates.For(GrandTotal, PaidAmount);
        Version = version;
        UpdatedAt = now;
    }
}
