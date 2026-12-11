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
public sealed record PaymentResponse(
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
            .EolentOperation(Module, "paymentsPaymentsGet", Tenancy.TenantScoped, "Payment", "One payment record.")
            .Produces<PaymentResponse>(StatusCodes.Status200OK);
        return endpoints;
    }

    private static PaymentResponse Show(Payment p) => new(
        p.Id, p.SellerId, p.InvoiceId, p.InvoiceNumber, p.Kind, p.OriginalPaymentId, p.Method, p.Channel, p.PaidAt, p.Amount, p.Currency, p.AccountingAmount, p.AccountingCurrency,
        p.LocationCode, p.RegisterCode, p.ReceiptNumber, p.Note, p.RecordedAtConfirmation, p.RecordedBy, p.RecordedAt, p.RecordedAt, p.RecordedAt);

    private static async Task<IResult> RecordAsync(HttpContext context, PaymentService service)
    {
        // The platform accepts the key and replays a repeat; it does not require one. Recording requires it (PRD R4), and the check comes before the body is looked at.
        if (string.IsNullOrWhiteSpace(context.Request.Headers["Idempotency-Key"]))
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", null, "Idempotency-Key")]);
        }

        var request = await context.Request.ReadFromJsonAsync<RecordPayment>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var payment = await service.RecordAsync(request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/payments/{payment.Id}", Show(payment));
    }

    private static async Task<IResult> GetAsync(string paymentId, PaymentService service, HttpContext context)
    {
        var id = Guid.TryParse(paymentId, out var parsed) ? parsed : throw EolentException.NotFound();
        return Results.Ok(Show(await service.GetRequiredAsync(id, context.RequestAborted).ConfigureAwait(false)));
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
