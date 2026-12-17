using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Controllers;

/// <summary>
/// On every controller of the plugin but the one that removes it. Once the removal of the plugin's data
/// has begun, a request is answered "not found" before the action runs: the tables it would read are
/// going or gone, and BTCPay Server keeps the plugin's routes until it restarts. A request that got in
/// before is counted for as long as it runs, so that the removal can wait for it.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class StopsWithRemovalAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        using var turn = context.HttpContext.RequestServices.GetRequiredService<RemovalState>().Enter();
        if (turn is null)
        {
            context.Result = new NotFoundResult();
            return;
        }
        await next();
    }
}
