using System.Net;
using ExchangePay.Core;

namespace BTCPayServer.Plugins.ExchangePay.Tests.Support;

/// <summary>A gift card of the pretend exchange.</summary>
public sealed record FakeGiftCard(string Code, string Asset, decimal Amount, string? Number, string? Passphrase)
{
    /// <summary>The exchange's name for the redemption, once the card was redeemed.</summary>
    public string? Reference { get; set; }
    public DateTimeOffset? RedeemedAt { get; set; }
    /// <summary>True when somebody else's account redeemed the card: this account's list does not have it.</summary>
    public bool RedeemedElsewhere { get; set; }
    public bool Redeemed => Reference is not null || RedeemedElsewhere;
}

/// <summary>
/// The gift cards of the pretend exchange, and what it does when one is read by its number, redeemed or
/// looked up. A test puts cards on the desk, says which call fails and how, and reads afterwards what
/// was asked of the exchange.
/// </summary>
public sealed class FakeGiftCardDesk
{
    /// <summary>The codes of the refusals, as <see cref="FakeExchangeClient.ReadGiftCardRefusal"/> reads them.</summary>
    public const string WrongCode = "wrong-entry";
    public const string UsedCode = "already-redeemed";
    public const string LockedCode = "locked-out";
    public const string NotAcceptedCode = "not-accepted";
    public const string AccountCode = "account-cannot";
    public const string KeyCode = "key-cannot";

    private readonly object _gate = new();
    private readonly List<FakeGiftCard> _cards = [];
    private readonly List<GiftCardRedemptionRequest> _requests = [];
    private readonly List<string> _numbersRead = [];
    private readonly List<(string Code, DateTimeOffset Since)> _lookups = [];
    private int _references;

    /// <summary>Thrown by the read by number for as long as it is set.</summary>
    public Exception? CheckError { get; set; }
    /// <summary>Thrown by a redemption before anything is redeemed, for as long as it is set.</summary>
    public Exception? RedeemError { get; set; }
    /// <summary>Thrown by a redemption after the card was redeemed: the answer is lost.</summary>
    public Exception? AnswerLost { get; set; }
    /// <summary>Thrown by the lookup in the list for as long as it is set.</summary>
    public Exception? ListError { get; set; }
    /// <summary>Called when a card is read by its number, before the read answers: a test changes the world under the entry here.</summary>
    public Action? OnCheck { get; set; }
    /// <summary>What a read by number says in place of what the desk would say: a test leaves a part of the answer out here.</summary>
    public Func<GiftCardCheck, GiftCardCheck>? ReadAs { get; set; }
    /// <summary>Awaited before a redemption answers, so a test can hold it open.</summary>
    public Func<CancellationToken, Task>? BeforeRedeem { get; set; }
    /// <summary>Called when a card was redeemed into the account: a test that keeps balances raises one here.</summary>
    public Action<FakeGiftCard>? OnRedeemed { get; set; }
    /// <summary>The time the exchange puts on a redemption; none unless a test sets one.</summary>
    public DateTimeOffset? Clock { get; set; }

    public FakeGiftCard Add(string code, string asset, decimal amount, string? number = null, string? passphrase = null)
    {
        var card = new FakeGiftCard(code, asset, amount, number, passphrase);
        lock (_gate)
            _cards.Add(card);
        return card;
    }

    public IReadOnlyList<GiftCardRedemptionRequest> Requests
    {
        get { lock (_gate) return _requests.ToArray(); }
    }

    public IReadOnlyList<string> NumbersRead
    {
        get { lock (_gate) return _numbersRead.ToArray(); }
    }

    public IReadOnlyList<(string Code, DateTimeOffset Since)> Lookups
    {
        get { lock (_gate) return _lookups.ToArray(); }
    }

    public static ExchangeApiException Refusal(ExchangeKind exchange, string code, string message = "The exchange says no.") =>
        new(exchange, HttpStatusCode.BadRequest, code, message);

    internal GiftCardCheck Check(string number)
    {
        lock (_gate)
            _numbersRead.Add(number);
        OnCheck?.Invoke();
        if (CheckError is { } error)
            throw error;
        lock (_gate)
        {
            var read = _cards.FirstOrDefault(c => c.Number == number) is { Redeemed: false } card
                ? new GiftCardCheck { Valid = true, Asset = card.Asset, Amount = card.Amount }
                : new GiftCardCheck { Valid = false };
            return ReadAs?.Invoke(read) ?? read;
        }
    }

    internal async Task<GiftCardRedemption> RedeemAsync(ExchangeKind exchange, GiftCardRedemptionRequest request, CancellationToken cancellationToken)
    {
        lock (_gate)
            _requests.Add(request);
        if (BeforeRedeem is { } before)
            await before(cancellationToken);
        if (RedeemError is { } error)
            throw error;
        FakeGiftCard? card;
        lock (_gate)
        {
            card = _cards.FirstOrDefault(c => c.Code == request.Code);
            if (card is null || (card.Passphrase is not null && card.Passphrase != request.Passphrase))
                throw Refusal(exchange, WrongCode, "No such code.");
            if (card.Redeemed)
                throw Refusal(exchange, UsedCode, "The code was redeemed before.");
            card.Reference = "redemption-" + ++_references;
            card.RedeemedAt = Clock;
        }
        OnRedeemed?.Invoke(card);
        if (AnswerLost is { } lost)
            throw lost;
        return new GiftCardRedemption { Asset = card.Asset, Amount = card.Amount, Reference = card.Reference, RedeemedAt = card.RedeemedAt };
    }

    internal GiftCardRedemption? Find(string code, DateTimeOffset since)
    {
        lock (_gate)
            _lookups.Add((code, since));
        if (ListError is { } error)
            throw error;
        lock (_gate)
        {
            return _cards.FirstOrDefault(c => c.Code == code && c.Reference is not null) is { } card
                ? new GiftCardRedemption { Asset = card.Asset, Amount = card.Amount, Reference = card.Reference, RedeemedAt = card.RedeemedAt }
                : null;
        }
    }

    internal static GiftCardRefusal Read(ExchangeApiException refusal) => refusal.Code switch
    {
        WrongCode => GiftCardRefusal.WrongEntry,
        UsedCode => GiftCardRefusal.AlreadyRedeemed,
        LockedCode => GiftCardRefusal.LockedOut,
        NotAcceptedCode => GiftCardRefusal.NotAccepted,
        AccountCode => GiftCardRefusal.AccountCannot,
        KeyCode => GiftCardRefusal.KeyCannot,
        _ => GiftCardRefusal.Other
    };
}
