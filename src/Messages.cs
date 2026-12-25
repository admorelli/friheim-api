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
        "Username of 4-23 characters (letters, numbers, _ or -), a valid email and a password of 8+ characters.";

    public const string RegistrationManual =
        "Online registration is not open yet. In this closed-testers phase, accounts are created manually by the Friheim team.";

    public const string NotFound =
        "Endpoint does not exist.";

    /// <summary>Default tag for news items that arrive without one.</summary>
    public const string DefaultNewsTag = "news";
}
