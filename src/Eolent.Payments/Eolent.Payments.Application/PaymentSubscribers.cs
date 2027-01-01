using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Contracts;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Eolent.Payments.Contracts;
using Eolent.Payments.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.Payments.Application;

/// <summary>The name of the event of Invoicing that Payments consumes (PRD section 7).</summary>
public static class InvoicingEvents
{
    /// <summary>An invoice was confirmed and got its document number.</summary>
    public const string InvoiceConfirmed = "invoicing.invoice.confirmed";

    /// <summary>A credit note was confirmed: its invoice's credited total changed.</summary>
    public const string CreditNoteConfirmed = "invoicing.credit-note.confirmed";
}

/// <summary>
/// Handles <c>invoicing.invoice.confirmed</c> (PRD P6, P7). The event names the invoice; what the record needs is read from the lookup, which is the invoice as it was confirmed.
/// Delivery is at least once, so a repeat must change nothing (see <see cref="PaymentService.HandleInvoiceConfirmedAsync"/>).
/// </summary>
public sealed class InvoiceConfirmedSubscriber : IEventSubscriber
{
    private readonly PaymentService _service;

    /// <summary>Creates the subscriber; it lives as long as the delivery of one event.</summary>
    public InvoiceConfirmedSubscriber(PaymentService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = [InvoicingEvents.InvoiceConfirmed];

    /// <inheritdoc />
    public Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var data = envelope.Data;
        if (!data.TryGetProperty("invoiceId", out var id) || !id.TryGetGuid(out var invoiceId))
        {
            throw new InvalidOperationException("The event invoicing.invoice.confirmed carries no invoiceId.");
        }

        // The confirmation time when the event carries it, else the time of the event (when the change was committed).
        var confirmedAt = data.TryGetProperty("confirmedAt", out var at) && at.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : envelope.Time;
        return _service.HandleInvoiceConfirmedAsync(invoiceId, confirmedAt, cancellationToken);
    }
}

/// <summary>Handles <c>invoicing.credit-note.confirmed</c> (PRD B4). The event names the corrected invoice; its credited total is read from the lookup.</summary>
public sealed class CreditNoteConfirmedSubscriber : IEventSubscriber
{
    private readonly PaymentService _service;

    /// <summary>Creates the subscriber; it lives as long as the delivery of one event.</summary>
    public CreditNoteConfirmedSubscriber(PaymentService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = [InvoicingEvents.CreditNoteConfirmed];

    /// <inheritdoc />
    public Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (!envelope.Data.TryGetProperty("correctedInvoiceId", out var id) || !id.TryGetGuid(out var invoiceId))
        {
            throw new InvalidOperationException("The event invoicing.credit-note.confirmed carries no correctedInvoiceId.");
        }

        return _service.HandleCreditNoteConfirmedAsync(invoiceId, cancellationToken);
    }
}

/// <summary>
/// Tells Invoicing the paid state (PRD B2) after every <c>payments.invoice.balance-changed</c>, through the write operation of the Invoicing Contracts. It is a subscriber of the outbox, so that records and balances do not depend on
/// the write: when the host has not granted it, or the call fails, the exception makes the dispatcher deliver the event again later, and no record is lost or refused. The balance's version makes repeats and reordering harmless.
/// <c>overpaid</c> is sent as <c>paid</c>, with the paid amount.
/// </summary>
public sealed partial class InvoicePaymentStateSubscriber : IEventSubscriber
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IServiceProvider _services;
    private readonly ILogger<InvoicePaymentStateSubscriber> _logger;

    /// <summary>Creates the subscriber; it lives as long as the delivery of one event.</summary>
    public InvoicePaymentStateSubscriber(IServiceProvider services, ILogger<InvoicePaymentStateSubscriber> logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(logger);
        _services = services;
        _logger = logger;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = [PaymentEvents.BalanceChanged];

    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var data = envelope.Data.Deserialize<BalanceChangedEventData>(Json)
            ?? throw new InvalidOperationException("The event payments.invoice.balance-changed carries no data.");
        var sink = _services.GetService<IInvoicePaymentState>();
        if (sink is null)
        {
            LogNotGranted(_logger, data.InvoiceId);
            throw new InvalidOperationException("The host has not granted the write of the payment state of Invoicing (AcceptsPaymentState); the event is delivered again later.");
        }

        var state = data.State == BalanceStates.Overpaid ? InvoicePaymentStates.Paid : data.State;
        await sink.UpdateAsync(data.InvoiceId, state, data.PaidAmount, data.Version, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The payment state of invoice {InvoiceId} cannot be written to Invoicing: the host has not granted it. The delivery is retried.")]
    private static partial void LogNotGranted(ILogger logger, Guid invoiceId);
}
