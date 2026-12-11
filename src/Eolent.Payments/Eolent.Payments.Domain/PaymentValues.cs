namespace Eolent.Payments.Domain;

/// <summary>The kinds of a payment record (PRD section 3).</summary>
public static class PaymentKinds
{
    /// <summary>Money received.</summary>
    public const string Payment = "payment";

    /// <summary>Money given back for an earlier payment.</summary>
    public const string Refund = "refund";

    /// <summary>A record made by mistake is cancelled.</summary>
    public const string Reversal = "reversal";
}

/// <summary>Where the payer was (PRD section 3).</summary>
public static class PaymentChannels
{
    /// <summary>In personal contact, or at the seller's premises or vehicle.</summary>
    public const string InPerson = "inPerson";

    /// <summary>Not in contact.</summary>
    public const string Remote = "remote";

    /// <summary>Cash collected by a postal service and transferred.</summary>
    public const string PostalCollection = "postalCollection";
}
