using System;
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
                t.HasCheckConstraint("ck_payments_payment_channel", "\"Channel\" IN ('inPerson', 'remote', 'postalCollection')");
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
}
