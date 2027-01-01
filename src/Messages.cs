namespace Friheim.Api;

/// <summary>
/// Every user-facing API string, in one place. Friheim is English-first:
/// this English source is canonical and translations are generated from
/// it later — do not add other locales here yet. Keep messages honest
/// and free of secrets, connection details and raw database errors.
/// </summary>
public static class Messages
{
    public const string RateLimited =
        "Too many requests. Wait a minute and try again.";

    public const string InvalidRegisterRequest =
        "Username of 4-23 characters (letters, numbers, _ or -), a valid email, a password of 10+ characters that is not your username, and acceptance of the server rules.";

    public const string RegistrationManual =
        "Online registration is not open yet. In this closed-testers phase, accounts are created manually by the Friheim team.";

    public const string RegistrationThrottled =
        "Too many registration attempts from this connection. Wait an hour and try again.";
    public const string CaptchaRequired =
        "A captcha check is required before this account can be created.";
    public const string EmailInUse =
        "An account already uses this email. Sign in instead, or use a different email.";
    public const string EmailVerificationInvalid =
        "That email verification link is invalid or expired.";

    public const string NotFound =
        "Endpoint does not exist.";

    public const string PanelInvalidCredentials =
        "Username or password is incorrect.";
    public const string PanelLoginThrottled =
        "Too many failed attempts. Wait 15 minutes and try again.";
    public const string PanelUnauthorized =
        "Sign in to view your account.";
    public const string PanelUnavailable =
        "The account panel is unavailable right now. Try again later.";
    public const string PanelCsrf =
        "Request rejected. Reload the panel and try again.";
    public const string UseGlobalAccount =
        "Sign in with your Friheim account in the launcher or on the website, then choose a server. There is no separate sign-in per server.";
    public const string UnknownRealm =
        "That server does not exist. Choose Pure, Swift or Storm.";
    public const string RealmAccountConflict =
        "That username already exists on this server and cannot be linked automatically. Contact the Friheim team.";
    public const string AhUnavailable =
        "The Auction House is unavailable on this server right now. Try again later.";
    public const string AhListingUnavailable =
        "That listing is no longer available. Refresh the Auction House and try again.";
    public const string AhListingExpired =
        "That listing has expired and is returning to its seller.";
    public const string AhOrderUnavailable =
        "That buy order is no longer available. Refresh the Auction House and try again.";
    public const string AhOwnListing =
        "That is your own listing. Cancel it under Mine instead.";
    public const string AhCharacterOnline =
        "That character is online. Log it out of the game first, then buy from the website; or buy in game with @ah.";
    public const string AhCharacterNotFound =
        "That character does not exist on this server.";
    public const string AhInsufficientZeny =
        "That character does not have enough zeny for this purchase.";
    public const string AhInvalidQuantity =
        "Choose a valid quantity for this listing.";
    public const string AhNotProvisioned =
        "Enter this server in game once first, so your account exists there.";
    public const string AhBusy =
        "The Auction House is busy with another trade. Nothing was charged; try again.";
    public const string AhCurrencyInGameOnly =
        "This price is not in zeny, so it cannot be paid from the website or launcher yet. Trade it in game with @ah, where your items and credits are checked live. Nothing was charged.";
    public const string AhInvalidCurrency =
        "That Auction House unit does not exist. Choose zeny, a barter item, episode coins/tokens, valuables, Blessings, credits or cosmetics.";
    public const string AhInvalidCategory =
        "That Auction House category does not exist.";
    public const string AhInvalidSort =
        "That Auction House sort does not exist. Prices only sort inside one currency.";
    public const string AhInvalidPriceRange =
        "Choose a valid price range for this currency.";
    public const string AhPriceFilterNeedsCurrency =
        "A price range needs one exact currency: amounts of different currencies are never compared or converted.";
    public const string AhInvalidFilter =
        "One of the Auction House filters is invalid.";
    public const string AhMetadataUnavailable =
        "Category filters are not available on this server yet. Browse without them, or trade in game with @ah.";
    public const string AhInvalidPreview =
        "That price or quantity cannot trade in this currency.";

    public const string GuildInvalidCategory =
        "That guild ranking does not exist. Choose WoE, Battlegrounds, MVP or founding guilds.";
    public const string GuildRankingsUnavailable =
        "Guild rankings are unavailable on this server right now. Try again later.";

    public const string SsoNotConfigured =
        "This sign-in provider is not open yet.";
    public const string SsoIdentityLinked =
        "This identity is already linked to an account. Sign in instead.";
    public const string SsoEmailInUse =
        "An account already uses this email. Sign in and link this provider from your panel instead of creating a second account.";
    public const string SsoPendingExpired =
        "This sign-up link expired. Start again.";
    public const string UsernameTaken =
        "That username is taken. Choose another.";

    public const string DiscordBridgeRejected =
        "Discord bridge request rejected.";

    /// <summary>Default tag for news items that arrive without one.</summary>
    public const string DefaultNewsTag = "news";
}
