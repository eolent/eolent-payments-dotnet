using System;
using Eolent.Kernel.Load;
using Eolent.Payments.Application;
using Eolent.Payments.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Payments.Load;

/// <summary>Registers, in a load program that has the Payments module, how its payments are written.</summary>
public static class PaymentsLoadWriters
{
    /// <summary>
    /// The writer of <c>Payments.Payment</c>. Call it after <c>AddEolentLoad</c>; the Invoicing module of the program accepts the payment state (<c>AcceptsPaymentState = true</c>). In a mapping the entry of the old payments stands
    /// before the entry of the invoices that are only known as paid, and the entry of the negative ones (money given back) after both.
    /// </summary>
    public static IServiceCollection AddPaymentsLoadWriters(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<PaymentsLoading>();
        services.AddEolentLoadWriter(new LoadWriter<LoadPayment>
        {
            Module = "payments",
            Entity = "Payment",
            RecordType = typeof(Payment),
            MayMark = PaymentsLoading.Marks,
            MayLeaveOut = [PaymentsLoading.NothingOpen],
            Create = static (s, request, record, ct) => s.GetRequiredService<PaymentsLoading>().CreateAsync(request, record.Mark, record.LeaveOut, ct),
            Rebuild = static (s, ct) => s.GetRequiredService<PaymentsLoading>().OpenBalancesAsync(ct),
        });
        return services;
    }
}
