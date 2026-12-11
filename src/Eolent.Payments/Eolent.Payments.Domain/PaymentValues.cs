using System;
using System.Collections.Generic;
using System.Linq;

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

    /// <summary>Whether the text is one of the channels.</summary>
    public static bool IsValid(string? channel) => channel is InPerson or Remote or PostalCollection;
}

/// <summary>How the money moved (PRD section 3). The list is the one of an invoice's payment method in Invoicing.</summary>
public static class PaymentMethods
{
    /// <summary>A bank transfer.</summary>
    public const string BankTransfer = "bankTransfer";

    /// <summary>A QR code payment.</summary>
    public const string QrPayment = "qrPayment";

    /// <summary>Cash.</summary>
    public const string Cash = "cash";

    /// <summary>A payment card.</summary>
    public const string Card = "card";

    /// <summary>Cash on delivery.</summary>
    public const string CashOnDelivery = "cashOnDelivery";

    /// <summary>A voucher.</summary>
    public const string Voucher = "voucher";

    /// <summary>A cheque.</summary>
    public const string Cheque = "cheque";

    /// <summary>A virtual asset.</summary>
    public const string VirtualAsset = "virtualAsset";

    /// <summary>An offset against another debt.</summary>
    public const string Offset = "offset";

    /// <summary>Anything else.</summary>
    public const string Other = "other";

    /// <summary>Every method, in the order of the PRD.</summary>
    public static IReadOnlyList<string> All { get; } = [BankTransfer, QrPayment, Cash, Card, CashOnDelivery, Voucher, Cheque, VirtualAsset, Offset, Other];

    /// <summary>Whether the text is one of the methods.</summary>
    public static bool IsValid(string? method) => method is not null && All.Contains(method, StringComparer.Ordinal);

    /// <summary>The method as the last part of the name of its channel default setting: <c>bankTransfer</c> is <c>BankTransfer</c>.</summary>
    public static string SettingSuffix(string method)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        return char.ToUpperInvariant(method[0]) + method[1..];
    }
}

/// <summary>The rules of money in this module: amounts are <c>decimal</c> with two places (repository rule 6).</summary>
public static class MoneyRules
{
    /// <summary>The decimals of every currency in v1, as in Invoicing.</summary>
    public const int Decimals = 2;

    /// <summary>The largest amount a column holds: twelve digits and two decimals.</summary>
    public const decimal Max = 999_999_999_999.99m;

    /// <summary>Rounds half away from zero to the two decimals of the currency (PRD R3).</summary>
    public static decimal Round(decimal amount) => decimal.Round(amount, Decimals, MidpointRounding.AwayFromZero);

    /// <summary>Whether the amount has no more decimals than a currency has.</summary>
    public static bool HasValidDecimals(decimal amount) => decimal.Round(amount, Decimals) == amount;
}
