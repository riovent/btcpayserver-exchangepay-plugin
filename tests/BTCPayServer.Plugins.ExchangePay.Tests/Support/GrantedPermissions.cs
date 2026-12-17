using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>
/// BTCPay Server's answer to "may whoever sent this request do that in this store", for a part of the
/// plugin that asks it of the request at hand: the permissions a test grants, and every question asked.
/// </summary>
internal sealed class GrantedPermissions(params (string Store, string Policy)[] granted) : IAuthorizationService
{
    public List<(object? Store, string Policy)> Calls { get; } = [];

    public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) =>
        throw new InvalidOperationException("The permission is asked for by the name of its policy.");

    public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
    {
        Calls.Add((resource, policyName));
        return Task.FromResult(resource is string store && granted.Contains((store, policyName)) ? AuthorizationResult.Success() : AuthorizationResult.Failed());
    }

    /// <summary>A request these permissions answer for.</summary>
    public IHttpContextAccessor Request() =>
        new At(new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IAuthorizationService>(this).BuildServiceProvider() });

    /// <summary>No request at hand, as for work the server does by itself.</summary>
    public static IHttpContextAccessor NoRequest() => new At(null);

    private sealed class At(HttpContext? context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = context;
    }
}
