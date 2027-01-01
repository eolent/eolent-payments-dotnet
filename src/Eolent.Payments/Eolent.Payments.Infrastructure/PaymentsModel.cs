using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Data;
using Eolent.Payments.Application;
using Eolent.Payments.Domain;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Payments.Infrastructure;

/// <summary>The tables of the module (ERD section 3). The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class PaymentsModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<Payment>(payment =>
        {
            payment.ToTable("payments_payment");
            payment.HasKey(static p => p.Id);
            payment.Property(static p => p.Id).ValueGeneratedNever();
            payment.Property(static p => p.InvoiceNumber).HasMaxLength(255);
            payment.Property(static p => p.Kind).HasMaxLength(20).IsRequired();
            payment.Property(static p => p.Method).HasMaxLength(20).IsRequired();
            payment.Property(static p => p.Channel).HasMaxLength(20).IsRequired();
            payment.Property(static p => p.Amount).HasPrecision(14, 2);
            payment.Property(static p => p.Currency).HasMaxLength(3).IsRequired();
            payment.Property(static p => p.AccountingAmount).HasPrecision(14, 2);
            payment.Property(static p => p.AccountingCurrency).HasMaxLength(3).IsRequired();
            payment.Property(static p => p.LocationCode).HasMaxLength(PaymentRules.MaxCodeLength);
            payment.Property(static p => p.RegisterCode).HasMaxLength(PaymentRules.MaxCodeLength);
            payment.Property(static p => p.ReceiptNumber).HasMaxLength(PaymentRules.MaxCodeLength);
            payment.Property(static p => p.Note).HasMaxLength(PaymentRules.MaxNoteLength);

            // The key with the tenant in it, so that a record can point at another record of its own tenant only. No foreign key to Invoicing's tables (ADR 0009): the invoice and the seller are held by id.
            payment.HasAlternateKey(static p => new { p.TenantId, p.Id });
            payment.HasOne<Payment>().WithMany().HasForeignKey(static p => new { p.TenantId, p.OriginalPaymentId }).HasPrincipalKey(static p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.NoAction);

            // X1: the position of a refund or a reversal among the records of its original is unique, so that two requests that read the same records cannot both be saved; and a record is reversed at most once (P2).
            payment.HasIndex(static p => new { p.TenantId, p.OriginalPaymentId, p.Sequence }).IsUnique().HasDatabaseName("ux_payments_payment_sequence").HasFilter("\"Sequence\" IS NOT NULL");
            payment.HasIndex(static p => new { p.TenantId, p.OriginalPaymentId }).IsUnique().HasDatabaseName("ux_payments_payment_reversal").HasFilter("\"Kind\" = 'reversal'");

            // P7: at most one record made at confirmation per invoice, also after it was reversed, so that a redelivered event records nothing more.
            payment.HasIndex(static p => new { p.TenantId, p.InvoiceId }).IsUnique().HasDatabaseName("ux_payments_payment_confirmation").HasFilter("\"RecordedAtConfirmation\" = '1'");
            payment.HasIndex(static p => new { p.TenantId, p.PaidAt, p.Id });
            payment.HasIndex(static p => new { p.TenantId, p.SellerId, p.PaidAt });
            payment.HasIndex(static p => new { p.TenantId, p.InvoiceId, p.PaidAt });
            payment.ToTable(static t =>
            {
                // The sign of an amount follows the kind (PRD section 3): a payment adds, a refund takes away, a reversal takes away what a payment added and adds what a refund took.
                t.HasCheckConstraint(
                    "ck_payments_payment_sign",
                    "(\"Kind\" = 'payment' AND \"Amount\" > 0 AND \"AccountingAmount\" > 0) OR (\"Kind\" = 'refund' AND \"Amount\" < 0 AND \"AccountingAmount\" < 0) OR (\"Kind\" = 'reversal' AND \"Amount\" <> 0 AND \"AccountingAmount\" <> 0)");
                t.HasCheckConstraint(
                    "ck_payments_payment_original",
                    "(\"Kind\" = 'payment' AND \"OriginalPaymentId\" IS NULL) OR (\"Kind\" IN ('refund', 'reversal') AND \"OriginalPaymentId\" IS NOT NULL)");
                t.HasCheckConstraint(
                    "ck_payments_payment_sequence",
                    "(\"Kind\" = 'payment' AND \"Sequence\" IS NULL) OR (\"Kind\" IN ('refund', 'reversal') AND \"Sequence\" IS NOT NULL AND \"Sequence\" >= 1)");
                t.HasCheckConstraint("ck_payments_payment_channel", "\"Channel\" IN ('inPerson', 'remote', 'postalCollection')");
            });
        });

        modelBuilder.Entity<PaymentBalance>(balance =>
        {
            balance.ToTable("payments_balance");
            balance.HasKey(static b => b.InvoiceId);
            balance.Property(static b => b.InvoiceId).ValueGeneratedNever();
            balance.Property(static b => b.InvoiceNumber).HasMaxLength(255);
            balance.Property(static b => b.Currency).HasMaxLength(3).IsRequired();
            balance.Property(static b => b.GrandTotal).HasPrecision(14, 2);
            balance.Property(static b => b.PaidAmount).HasPrecision(14, 2);
            balance.Property(static b => b.CreditedTotal).HasPrecision(14, 2);
            balance.Property(static b => b.State).HasMaxLength(20).IsRequired();

            // The version is the concurrency token: a change made against a version that another change has moved on fails instead of overwriting it (X1).
            balance.Property(static b => b.Version).IsConcurrencyToken().ValueGeneratedNever();
            balance.Ignore(static b => b.AmountDue);
            balance.Ignore(static b => b.Outstanding);
            balance.HasIndex(static b => new { b.TenantId, b.State, b.InvoiceId });
            balance.HasIndex(static b => new { b.TenantId, b.SellerId });
            balance.ToTable(static t =>
            {
                t.HasCheckConstraint("ck_payments_balance_state", "\"State\" IN ('unpaid', 'partlyPaid', 'paid', 'overpaid')");
                t.HasCheckConstraint("ck_payments_balance_version", "\"Version\" >= 1");
            });
        });
    }
}

/// <summary>Reads and adds payments through the application's context: the tenant filter of the data layer decides what exists.</summary>
public sealed class EfPaymentStore : IPaymentStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfPaymentStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private IQueryable<Payment> Filtered(PaymentFilter filter)
    {
        var query = _context.Set<Payment>().AsNoTracking();
        if (filter.SellerId is { } seller)
        {
            query = query.Where(p => p.SellerId == seller);
        }

        if (filter.InvoiceId is { } invoice)
        {
            query = query.Where(p => p.InvoiceId == invoice);
        }

        if (filter.Kind is { } kind)
        {
            query = query.Where(p => p.Kind == kind);
        }

        if (filter.Method is { } method)
        {
            query = query.Where(p => p.Method == method);
        }

        if (filter.Channel is { } channel)
        {
            query = query.Where(p => p.Channel == channel);
        }

        if (filter.PaidAtGte is { } gte)
        {
            query = query.Where(p => p.PaidAt >= gte);
        }

        if (filter.PaidAtGt is { } gt)
        {
            query = query.Where(p => p.PaidAt > gt);
        }

        if (filter.PaidAtLte is { } lte)
        {
            query = query.Where(p => p.PaidAt <= lte);
        }

        if (filter.PaidAtLt is { } lt)
        {
            query = query.Where(p => p.PaidAt < lt);
        }

        return query;
    }

    /// <inheritdoc />
    public Task<Payment?> GetAsync(Guid id, CancellationToken cancellationToken)
        => _context.Set<Payment>().AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<PaymentPage> ListAsync(int limit, PaymentPosition? after, bool descending, PaymentFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var items = Filtered(filter);
        if (after is not null)
        {
            var (at, id) = (after.PaidAt, after.Id);
            items = descending
                ? items.Where(p => p.PaidAt < at || (p.PaidAt == at && p.Id.CompareTo(id) < 0))
                : items.Where(p => p.PaidAt > at || (p.PaidAt == at && p.Id.CompareTo(id) > 0));
        }

        var ordered = descending ? items.OrderByDescending(static p => p.PaidAt).ThenByDescending(static p => p.Id) : items.OrderBy(static p => p.PaidAt).ThenBy(static p => p.Id);
        var rows = await ordered.Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PaymentPage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(PaymentFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return Filtered(filter).CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public void Add(Payment payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        _context.Set<Payment>().Add(payment);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Payment>> ListPointingAtAsync(IReadOnlyCollection<Guid> originalIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(originalIds);
        var ids = originalIds.ToList();
        return await _context.Set<Payment>().AsNoTracking().Where(p => p.OriginalPaymentId != null && ids.Contains(p.OriginalPaymentId.Value)).OrderBy(static p => p.Sequence).ThenBy(static p => p.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> HasConfirmationRecordAsync(Guid invoiceId, CancellationToken cancellationToken)
        => _context.Set<Payment>().AsNoTracking().AnyAsync(p => p.InvoiceId == invoiceId && p.RecordedAtConfirmation, cancellationToken);
}

/// <summary>Reads and changes balances through the application's context.</summary>
public sealed class EfPaymentBalanceStore : IPaymentBalanceStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfPaymentBalanceStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    private IQueryable<PaymentBalance> Filtered(BalanceFilter filter)
    {
        var query = _context.Set<PaymentBalance>().AsNoTracking();
        if (filter.InvoiceId is { } invoice)
        {
            query = query.Where(b => b.InvoiceId == invoice);
        }

        if (filter.State is { } state)
        {
            query = query.Where(b => b.State == state);
        }

        return query;
    }

    /// <inheritdoc />
    public Task<PaymentBalance?> FindForUpdateAsync(Guid invoiceId, CancellationToken cancellationToken)
        => _context.Set<PaymentBalance>().SingleOrDefaultAsync(b => b.InvoiceId == invoiceId, cancellationToken);

    /// <inheritdoc />
    public Task<PaymentBalance?> GetAsync(Guid invoiceId, CancellationToken cancellationToken)
        => _context.Set<PaymentBalance>().AsNoTracking().SingleOrDefaultAsync(b => b.InvoiceId == invoiceId, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PaymentBalance>> GetManyAsync(IReadOnlyCollection<Guid> invoiceIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoiceIds);
        var ids = invoiceIds.ToList();
        return await _context.Set<PaymentBalance>().AsNoTracking().Where(b => ids.Contains(b.InvoiceId)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<BalancePage> ListAsync(int limit, BalancePosition? after, bool descending, BalanceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var items = Filtered(filter);
        if (after is not null)
        {
            var id = after.InvoiceId;
            items = descending ? items.Where(b => b.InvoiceId.CompareTo(id) < 0) : items.Where(b => b.InvoiceId.CompareTo(id) > 0);
        }

        var ordered = descending ? items.OrderByDescending(static b => b.InvoiceId) : items.OrderBy(static b => b.InvoiceId);
        var rows = await ordered.Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new BalancePage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(BalanceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return Filtered(filter).CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public void Add(PaymentBalance balance)
    {
        ArgumentNullException.ThrowIfNull(balance);
        _context.Set<PaymentBalance>().Add(balance);
    }
}
