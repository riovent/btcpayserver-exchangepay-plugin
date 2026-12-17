using System.Net;
using BTCPayServer.Plugins.ExchangePay.Controllers;
using BTCPayServer.Plugins.ExchangePay.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using NicolasDorier.RateLimits;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>The checkout's public endpoint as a call reaches it, for the tests of what it answers.</summary>
internal static class CheckoutEndpoint
{
    /// <summary>
    /// The endpoint as a call reaches it: made anew for the call, with the address the call comes from.
    /// Without a table of callers given, the call is the first of its caller.
    /// </summary>
    public static ExchangePayCheckoutController For(Checkout checkout, IRateLimitService limits, IStringLocalizer? localizer = null,
        CheckoutRateLimit? callers = null, string caller = "203.0.113.7")
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(caller);
        return new ExchangePayCheckoutController(checkout.Prompts, GiftCardScene.Cards(checkout.Host), limits,
            callers ?? new CheckoutRateLimit(TimeProvider.System), localizer ?? new PlainLocalizer())
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    /// <summary>The body of an answer, as the page receives it.</summary>
    public static string Json(IActionResult result) => JsonConvert.SerializeObject(Assert.IsAssignableFrom<ObjectResult>(result).Value);
}

/// <summary>BTCPay Server's limit per invoice, which lets everything through or nothing and writes down what it was asked.</summary>
internal sealed class CheckoutLimits(bool allow) : IRateLimitService
{
    public List<(string Zone, string Scope)> Asked { get; } = [];

    public int BucketsCount => 0;

    public void SetZone(LimitRequestZone zone)
    {
    }

    public void SetZone(string zone)
    {
    }

    public Task<bool> Throttle(string zoneName, object scope, CancellationToken cancellationToken)
    {
        Asked.Add((zoneName, scope.ToString() ?? ""));
        return Task.FromResult(allow);
    }
}

/// <summary>A clock that stands still, so that a count of calls does not go down while a test runs.</summary>
internal sealed class StillClock : TimeProvider
{
    private long _milliseconds = 1_000_000;

    public override long TimestampFrequency => 1000;
    public override long GetTimestamp() => _milliseconds;
    public void Pass(int milliseconds) => _milliseconds += milliseconds;
}

/// <summary>A server whose language is not English: it has other words for some of the plugin's sentences.</summary>
internal sealed class TranslatedLocalizer(Dictionary<string, string> words) : IStringLocalizer
{
    public LocalizedString this[string name] => new(name, words.GetValueOrDefault(name, name));
    public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(words.GetValueOrDefault(name, name), arguments));
    public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
}
