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
