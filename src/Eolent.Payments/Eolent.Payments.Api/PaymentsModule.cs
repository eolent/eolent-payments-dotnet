using System;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Payments.Application;
using Eolent.Payments.Contracts;
using Eolent.Payments.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Payments.Api;

/// <summary>
/// The Payments module. Add it with <c>builder.AddModule(new PaymentsModule())</c> after the Invoicing module it depends on; the application's context must be given the module's model (<c>IModuleModel</c>), which this registers.
/// Map the operations with <c>endpoints.MapEolentPayments()</c> and call <c>AddEolentListQueries()</c> for their cursors.
/// </summary>
public sealed class PaymentsModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, PaymentsModel>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IPaymentStore, EfPaymentStore>();
        services.TryAddScoped<IPaymentBalanceStore, EfPaymentBalanceStore>();
        services.TryAddScoped<PaymentService>();

        // What other modules use (PRD K1): both interfaces are served by one object per request.
        services.TryAddScoped<PaymentLookups>();
        services.TryAddScoped<IPaymentLookup>(static sp => sp.GetRequiredService<PaymentLookups>());
        services.TryAddScoped<IPaymentBalanceLookup>(static sp => sp.GetRequiredService<PaymentLookups>());
    }
}
