using System;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Payments.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Payments.Api;

/// <summary>The Payments module. Add it with <c>builder.AddModule(new PaymentsModule())</c> next to the Invoicing module.</summary>
public sealed class PaymentsModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, PaymentsModel>());
    }
}
