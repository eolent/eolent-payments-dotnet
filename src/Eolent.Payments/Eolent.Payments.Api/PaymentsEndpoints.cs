using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Payments.Application;
using Eolent.Payments.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Payments.Api;

/// <summary>
/// A payment as the API shows it. A record never changes, so it has no <c>version</c>; <c>id</c>, <c>createdAt</c> and <c>updatedAt</c> are on every persisted resource (spec/api-conventions.md section 4), and both
/// timestamps are the time it was recorded. <c>paidAt</c> and <c>recordedAt</c> are in UTC. The amounts are signed (PRD section 3).
/// </summary>
public record PaymentResponse(
    Guid Id,
    Guid SellerId,
    Guid? InvoiceId,
    string? InvoiceNumber,
    string Kind,
    Guid? OriginalPaymentId,
    string Method,
    string Channel,
    DateTimeOffset PaidAt,
    decimal Amount,
    string Currency,
    decimal AccountingAmount,
    string AccountingCurrency,
    string? LocationCode,
    string? RegisterCode,
    string? ReceiptNumber,
    string? Note,
    bool RecordedAtConfirmation,
    Guid? RecordedBy,
    DateTimeOffset RecordedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// One payment record with the refunds and the reversal that point at it (PRD A1). The lists do not carry them. The record's own fields are declared again in the primary constructor (and passed to the base), because the
/// description of the response lists as <c>required</c> the parameters of the type's own constructor: a constructor that took only the record would leave every field of the record out of <c>required</c>.
/// </summary>
public sealed record PaymentDetailResponse(
    Guid Id,
    Guid SellerId,
    Guid? InvoiceId,
    string? InvoiceNumber,
    string Kind,
    Guid? OriginalPaymentId,
    string Method,
    string Channel,
    DateTimeOffset PaidAt,
    decimal Amount,
    string Currency,
    decimal AccountingAmount,
    string AccountingCurrency,
    string? LocationCode,
    string? RegisterCode,
    string? ReceiptNumber,
    string? Note,
    bool RecordedAtConfirmation,
    Guid? RecordedBy,
    DateTimeOffset RecordedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<PaymentResponse> Refunds,
    PaymentResponse? Reversal)
    : PaymentResponse(Id, SellerId, InvoiceId, InvoiceNumber, Kind, OriginalPaymentId, Method, Channel, PaidAt, Amount, Currency, AccountingAmount, AccountingCurrency, LocationCode, RegisterCode, ReceiptNumber, Note, RecordedAtConfirmation, RecordedBy, RecordedAt, CreatedAt, UpdatedAt)
{
    /// <summary>The detail of a record: the record, the refunds of this payment in the order they were made (empty for a refund and a reversal), and the reversal of this record, or null.</summary>
    public static PaymentDetailResponse Of(PaymentResponse record, IReadOnlyList<PaymentResponse> refunds, PaymentResponse? reversal)
        => new(
            record.Id, record.SellerId, record.InvoiceId, record.InvoiceNumber, record.Kind, record.OriginalPaymentId, record.Method, record.Channel, record.PaidAt, record.Amount, record.Currency,
            record.AccountingAmount, record.AccountingCurrency, record.LocationCode, record.RegisterCode, record.ReceiptNumber, record.Note, record.RecordedAtConfirmation, record.RecordedBy,
            record.RecordedAt, record.CreatedAt, record.UpdatedAt, refunds, reversal);
}

/// <summary>
/// The balance of an invoice (PRD section 3). Its <c>id</c> is the invoice's. <c>version</c> is a number that starts at 1 and grows with every change of the records; it is not an entity tag, because a client never writes a balance.
/// <c>outstanding</c> is zero when the invoice is paid or overpaid.
/// </summary>
public sealed record PaymentBalanceResponse(
    Guid Id,
    Guid InvoiceId,
    Guid SellerId,
    string? InvoiceNumber,
    string Currency,
    decimal GrandTotal,
    decimal PaidAmount,
    decimal Outstanding,
    string State,
    long Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    decimal CreditedTotal,
    decimal AmountDue);

/// <summary>The envelope of a list of balances (spec/api-conventions.md section 5).</summary>
public sealed record PaymentBalanceListResponse(IReadOnlyList<PaymentBalanceResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The envelope of a list of payments (spec/api-conventions.md section 5).</summary>
public sealed record PaymentListResponse(IReadOnlyList<PaymentResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>
/// The operations of the module. Each is declared once, with <c>EolentOperation</c>: the OpenAPI description and the manifest <c>operations</c> are generated from these declarations
/// (run the module's tests with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite <c>module.json</c>, then build and run them again to check).
/// </summary>
public static class PaymentsEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "payments";

    private const string CursorPurpose = "payments-payments";
    private const string BalanceCursorPurpose = "payments-balances";

    private static readonly ListQuerySpec BalanceSpec = new()
    {
        Filterable =
        [
            new ListFilterSpec("invoiceId", ListFilterType.Uuid),
            new ListFilterSpec("state"),
        ],
        Sortable = ["invoiceId"],
        DefaultSort = new ListSort("invoiceId", Descending: false),
    };

    private static readonly ListQuerySpec PaymentSpec = new()
    {
        Filterable =
        [
            new ListFilterSpec("sellerId", ListFilterType.Uuid),
            new ListFilterSpec("invoiceId", ListFilterType.Uuid),
            new ListFilterSpec("kind"),
            new ListFilterSpec("method"),
            new ListFilterSpec("channel"),
            new ListFilterSpec("paidAt", ListFilterType.Timestamp, Range: true),
        ],
        Sortable = ["paidAt"],
        DefaultSort = new ListSort("paidAt", Descending: true),
    };

    /// <summary>Maps the operations of the module.</summary>
    public static IEndpointRouteBuilder MapEolentPayments(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/payments", (Func<HttpContext, PaymentService, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("Payments.Payments.Read")
            .EolentOperation(Module, "paymentsPaymentsList", Tenancy.TenantScoped, "Payment", "The payments of the current tenant, latest paidAt first; filter[sellerId], filter[invoiceId], filter[kind], filter[method], filter[channel] and a range of filter[paidAt] ([gte], [gt], [lte], [lt]).")
            .EolentList(PaymentSpec)
            .Produces<PaymentListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/payments", (Func<HttpContext, PaymentService, Task<IResult>>)RecordAsync)
            .RequirePermission("Payments.Payments.Record")
            .EolentOperation(Module, "paymentsPaymentsRecord", Tenancy.TenantScoped, "Payment", "Record money received: a seller, a method, paidAt, an amount and a currency, with or without a confirmed invoice of that seller in the same currency. The channel is the default of the method when left out. Needs an Idempotency-Key.")
            .Idempotent()
            .Accepts<RecordPayment>("application/json")
            .Produces<PaymentResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/payments/{paymentId}", (Func<string, PaymentService, HttpContext, Task<IResult>>)GetAsync)
            .RequirePermission("Payments.Payments.Read")
            .EolentOperation(Module, "paymentsPaymentsGet", Tenancy.TenantScoped, "Payment", "One payment record, with the refunds and the reversal that point at it.")
            .Produces<PaymentDetailResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/payments/{paymentId}/refunds", (Func<string, HttpContext, PaymentService, Task<IResult>>)RefundAsync)
            .RequirePermission("Payments.Payments.Refund")
            .EolentOperation(Module, "paymentsPaymentsRefund", Tenancy.TenantScoped, "Payment", "Give back part or all of a payment: at most its amount minus its refunds that are not reversed. The refund has its own method, channel and paidAt, and the payment's currency, invoice and seller; the caller sends a positive amount and the record keeps it negative. A reversed payment cannot be refunded. Needs an Idempotency-Key.")
            .Idempotent()
            .Accepts<RefundPayment>("application/json")
            .Produces<PaymentResponse>(StatusCodes.Status201Created);
        endpoints.MapPost("/api/v1/payments/{paymentId}/actions/reverse", (Func<string, HttpContext, PaymentService, Task<IResult>>)ReverseAsync)
            .RequirePermission("Payments.Payments.Reverse")
            .EolentOperation(Module, "paymentsPaymentsReverse", Tenancy.TenantScoped, "Payment", "Cancel a record made by mistake with a reversal of its full amount, which takes the original's method, channel, location and register and has its own paidAt; answers with the reversal. It targets a payment or a refund, never a reversal; a record is reversed at most once; a payment with refunds that are not reversed cannot be reversed. Needs an Idempotency-Key.")
            .Idempotent()
            .Accepts<ReversePayment>("application/json")
            .Produces<PaymentResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/payment-balances", (Func<HttpContext, PaymentService, ListCursorCodec, Task<IResult>>)ListBalancesAsync)
            .RequirePermission("Payments.Payments.Read")
            .EolentOperation(Module, "paymentsBalancesList", Tenancy.TenantScoped, "PaymentBalance", "The balances of the invoices that have a record, by invoice; filter[invoiceId] and filter[state]. An invoice with no record has no balance and is not listed.")
            .EolentList(BalanceSpec)
            .Produces<PaymentBalanceListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/payment-balances/{invoiceId}", (Func<string, PaymentService, HttpContext, Task<IResult>>)GetBalanceAsync)
            .RequirePermission("Payments.Payments.Read")
            .EolentOperation(Module, "paymentsBalancesGet", Tenancy.TenantScoped, "PaymentBalance", "The balance of one invoice: grand total, credited total, amount due, sum paid, outstanding, state and version. 404 for an invoice that has no record yet.")
            .Produces<PaymentBalanceResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    private static PaymentResponse Show(Payment p) => new(
        p.Id, p.SellerId, p.InvoiceId, p.InvoiceNumber, p.Kind, p.OriginalPaymentId, p.Method, p.Channel, p.PaidAt, p.Amount, p.Currency, p.AccountingAmount, p.AccountingCurrency,
        p.LocationCode, p.RegisterCode, p.ReceiptNumber, p.Note, p.RecordedAtConfirmation, p.RecordedBy, p.RecordedAt, p.RecordedAt, p.RecordedAt);

    // The platform accepts the key and replays a repeat; it does not require one. Recording, refunding and reversing require it (PRD R4), and the check comes before the body is looked at.
    private static void RequireIdempotencyKey(HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(context.Request.Headers["Idempotency-Key"]))
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", null, "Idempotency-Key")]);
        }
    }

    private static async Task<T> ReadBodyAsync<T>(HttpContext context)
        where T : class
        => await context.Request.ReadFromJsonAsync<T>(context.RequestAborted).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);

    private static async Task<IResult> RecordAsync(HttpContext context, PaymentService service)
    {
        RequireIdempotencyKey(context);
        var request = await ReadBodyAsync<RecordPayment>(context).ConfigureAwait(false);
        var payment = await service.RecordAsync(request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/payments/{payment.Id}", Show(payment));
    }

    private static async Task<IResult> RefundAsync(string paymentId, HttpContext context, PaymentService service)
    {
        RequireIdempotencyKey(context);
        var id = Guid.TryParse(paymentId, out var parsed) ? parsed : throw EolentException.NotFound();
        var request = await ReadBodyAsync<RefundPayment>(context).ConfigureAwait(false);
        var refund = await service.RefundAsync(id, request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/payments/{refund.Id}", Show(refund));
    }

    private static async Task<IResult> ReverseAsync(string paymentId, HttpContext context, PaymentService service)
    {
        RequireIdempotencyKey(context);
        var id = Guid.TryParse(paymentId, out var parsed) ? parsed : throw EolentException.NotFound();
        var request = await ReadBodyAsync<ReversePayment>(context).ConfigureAwait(false);
        var reversal = await service.ReverseAsync(id, request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/payments/{reversal.Id}", Show(reversal));
    }

    private static async Task<IResult> GetAsync(string paymentId, PaymentService service, HttpContext context)
    {
        var id = Guid.TryParse(paymentId, out var parsed) ? parsed : throw EolentException.NotFound();
        var detail = await service.GetDetailAsync(id, context.RequestAborted).ConfigureAwait(false);
        return Results.Ok(PaymentDetailResponse.Of(Show(detail.Payment), [.. detail.Refunds.Select(Show)], detail.Reversal is null ? null : Show(detail.Reversal)));
    }

    private static PaymentBalanceResponse Show(PaymentBalance b) => new(b.InvoiceId, b.InvoiceId, b.SellerId, b.InvoiceNumber, b.Currency, b.GrandTotal, b.PaidAmount, b.Outstanding, b.State, b.Version, b.CreatedAt, b.UpdatedAt, b.CreditedTotal, b.AmountDue);

    private static async Task<IResult> GetBalanceAsync(string invoiceId, PaymentService service, HttpContext context)
    {
        var id = Guid.TryParse(invoiceId, out var parsed) ? parsed : throw EolentException.NotFound();
        return Results.Ok(Show(await service.GetBalanceRequiredAsync(id, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> ListBalancesAsync(HttpContext context, PaymentService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, BalanceSpec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "invoiceId")
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        Guid? invoice = request.Equal.TryGetValue("invoiceId", out var ids) && ids.Count == 1 && ids[0] is Guid one ? one : null;
        string? state = request.Equal.TryGetValue("state", out var states) && states.Count == 1 ? Convert.ToString(states[0], CultureInfo.InvariantCulture) : null;
        var filter = new BalanceFilter(invoice, state);

        BalancePosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(BalanceCursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 1 || !Guid.TryParse(position[0], out var last))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new BalancePosition(last);
        }

        int? total = request.IncludeTotal ? await service.CountBalancesAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListBalancesAsync(request.Limit, after, sort.Descending, filter, context.RequestAborted).ConfigureAwait(false);
        string? next = page.HasMore ? codec.Encode(BalanceCursorPurpose, request, [page.Items[^1].InvoiceId.ToString()]) : null;
        return Results.Json(new PaymentBalanceListResponse([.. page.Items.Select(Show)], next, total));
    }

    private static async Task<IResult> ListAsync(HttpContext context, PaymentService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, PaymentSpec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "paidAt")
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        Guid? One(string name) => request.Equal.TryGetValue(name, out var values) && values.Count == 1 && values[0] is Guid id ? id : null;
        string? Text(string name) => request.Equal.TryGetValue(name, out var values) && values.Count == 1 ? Convert.ToString(values[0], CultureInfo.InvariantCulture) : null;
        DateTimeOffset? Bound(string op) => request.Ranges.FirstOrDefault(r => r.Property == "paidAt" && r.Operator == op)?.Value is DateTimeOffset at ? at : null;
        var filter = new PaymentFilter(One("sellerId"), One("invoiceId"), Text("kind"), Text("method"), Text("channel"), Bound("gte"), Bound("gt"), Bound("lte"), Bound("lt"));

        PaymentPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var paid))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new PaymentPosition(paid, id);
        }

        int? total = request.IncludeTotal ? await service.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(request.Limit, after, sort.Descending, filter, context.RequestAborted).ConfigureAwait(false);
        string? next = null;
        if (page.HasMore)
        {
            var last = page.Items[^1];
            next = codec.Encode(CursorPurpose, request, [last.PaidAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), last.Id.ToString()]);
        }

        return Results.Json(new PaymentListResponse([.. page.Items.Select(Show)], next, total));
    }
}
