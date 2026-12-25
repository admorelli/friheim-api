using Friheim.Api;
using Xunit;

public class ValidationTests
{
    [Theory]
    [InlineData("allan_1", true)]
    [InlineData("ab", false)]
    [InlineData("name with spaces", false)]
    [InlineData("a'; DROP TABLE login; --", false)]
    public void UsernameRules(string input, bool expected) =>
        Assert.Equal(expected, Validation.ValidUsername(input));

    [Theory]
    [InlineData("a@b.example", true)]
    [InlineData("no-at-sign.example", false)]
    [InlineData("a@b", false)]
    [InlineData("a b@c.example", false)]
    public void EmailRules(string input, bool expected) =>
        Assert.Equal(expected, Validation.ValidEmail(input));

    [Theory]
    [InlineData("12345678", true)]
    [InlineData("short", false)]
    public void PasswordRules(string input, bool expected) =>
        Assert.Equal(expected, Validation.ValidPassword(input));
}

public class MessagesTests
{
    // English-first source: translations are generated from these later.
    [Fact]
    public void UserFacingMessagesAreTheEnglishSource()
    {
        Assert.Contains("not open yet", Messages.RegistrationManual);
        Assert.Contains("Too many requests", Messages.RateLimited);
        Assert.Equal("news", Messages.DefaultNewsTag);
    }
}

public class RegistrationValidationTests
{
    [Theory]
    [InlineData("tester@example.invalid", true)]
    [InlineData("a-very-long-local-part-for-login@example.invalid", false)] // login.email varchar(39)
    public void RegisterEmailRules(string input, bool expected) =>
        Assert.Equal(expected, Validation.ValidRegisterEmail(input));

    [Theory]
    [InlineData("correct-horse-9", "tester1", true)]
    [InlineData("short9", "tester1", false)]
    [InlineData("Tester1", "tester1", false)] // password == username (and short)
    [InlineData("password123", "tester1", false)]
    public void RegisterPasswordRules(string password, string username, bool expected) =>
        Assert.Equal(expected, Validation.ValidRegisterPassword(password, username));

    [Theory]
    [InlineData("admin", true)]
    [InlineData("Friheim", true)]
    [InlineData("tester1", false)]
    public void ReservedUsernames(string input, bool expected) =>
        Assert.Equal(expected, Validation.ReservedUsername(input));
}
