using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Payments.Domain;

namespace Eolent.Payments.Application;

/// <summary>The position after which the next page starts: the last item of the previous page.</summary>
/// <param name="PaidAt">When the last item was paid.</param>
/// <param name="Id">Its identifier, which breaks ties.</param>
public sealed record PaymentPosition(DateTimeOffset PaidAt, Guid Id);

/// <summary>A page of payments.</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="HasMore">Whether more items follow.</param>
public sealed record PaymentPage(IReadOnlyList<Payment> Items, bool HasMore);

/// <summary>What a list of payments is narrowed to (PRD A1); every value is optional and the bounds of <c>paidAt</c> are those of <c>filter[paidAt][gte]</c> and its three siblings.</summary>
/// <param name="SellerId">Only this seller.</param>
/// <param name="InvoiceId">Only this invoice.</param>
/// <param name="Kind">Only this kind.</param>
/// <param name="Method">Only this method.</param>
/// <param name="Channel">Only this channel.</param>
/// <param name="PaidAtGte">Paid at or after.</param>
/// <param name="PaidAtGt">Paid after.</param>
/// <param name="PaidAtLte">Paid at or before.</param>
/// <param name="PaidAtLt">Paid before.</param>
public sealed record PaymentFilter(Guid? SellerId = null, Guid? InvoiceId = null, string? Kind = null, string? Method = null, string? Channel = null, DateTimeOffset? PaidAtGte = null, DateTimeOffset? PaidAtGt = null, DateTimeOffset? PaidAtLte = null, DateTimeOffset? PaidAtLt = null);

/// <summary>The persistence the payment use cases need.</summary>
public interface IPaymentStore
{
    /// <summary>One payment, or null.</summary>
    Task<Payment?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A page of payments ordered by <c>paidAt</c> and then id, in the direction asked for.</summary>
    Task<PaymentPage> ListAsync(int limit, PaymentPosition? after, bool descending, PaymentFilter filter, CancellationToken cancellationToken);

    /// <summary>How many payments match.</summary>
    Task<int> CountAsync(PaymentFilter filter, CancellationToken cancellationToken);

    /// <summary>Adds a payment; it is saved by the unit of work.</summary>
    void Add(Payment payment);

    /// <summary>The records that point at any of the given records (their refunds and reversals), ordered by sequence.</summary>
    Task<IReadOnlyList<Payment>> ListPointingAtAsync(IReadOnlyCollection<Guid> originalIds, CancellationToken cancellationToken);

    /// <summary>Whether the invoice already has its record made at confirmation (PRD P7), reversed or not.</summary>
    Task<bool> HasConfirmationRecordAsync(Guid invoiceId, CancellationToken cancellationToken);
}

/// <summary>The position after which the next page of balances starts: the invoice of the last balance.</summary>
/// <param name="InvoiceId">The invoice of the last item of the previous page.</param>
public sealed record BalancePosition(Guid InvoiceId);

/// <summary>A page of balances.</summary>
/// <param name="Items">The items of the page.</param>
/// <param name="HasMore">Whether more items follow.</param>
public sealed record BalancePage(IReadOnlyList<PaymentBalance> Items, bool HasMore);

/// <summary>What a list of balances is narrowed to (PRD section 9).</summary>
/// <param name="InvoiceId">Only this invoice.</param>
/// <param name="State">Only this state.</param>
public sealed record BalanceFilter(Guid? InvoiceId = null, string? State = null);

/// <summary>The persistence of balances.</summary>
public interface IPaymentBalanceStore
{
    /// <summary>One balance, read for a change: the unit of work saves what is changed on it, and loses a race against another change of the same version.</summary>
    Task<PaymentBalance?> FindForUpdateAsync(Guid invoiceId, CancellationToken cancellationToken);

    /// <summary>One balance for reading, or null.</summary>
    Task<PaymentBalance?> GetAsync(Guid invoiceId, CancellationToken cancellationToken);

    /// <summary>The balances of the given invoices; an invoice without one is left out.</summary>
    Task<IReadOnlyList<PaymentBalance>> GetManyAsync(IReadOnlyCollection<Guid> invoiceIds, CancellationToken cancellationToken);

    /// <summary>A page of balances ordered by invoice.</summary>
    Task<BalancePage> ListAsync(int limit, BalancePosition? after, bool descending, BalanceFilter filter, CancellationToken cancellationToken);

    /// <summary>How many balances match.</summary>
    Task<int> CountAsync(BalanceFilter filter, CancellationToken cancellationToken);

    /// <summary>Adds a balance; it is saved by the unit of work.</summary>
    void Add(PaymentBalance balance);
}
