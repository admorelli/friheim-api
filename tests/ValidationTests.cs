using Friheim.Api;
using Xunit;

public class ValidationTests
{
    [Theory]
    [InlineData("allan_1", true)]
    [InlineData("ab", false)]
    [InlineData("nome com espaços", false)]
    [InlineData("a'; DROP TABLE login; --", false)]
    public void UsernameRules(string input, bool expected) =>
        Assert.Equal(expected, Validation.ValidUsername(input));

    [Theory]
    [InlineData("a@b.pt", true)]
    [InlineData("sem-arroba.pt", false)]
    [InlineData("a@b", false)]
    [InlineData("a b@c.pt", false)]
    public void EmailRules(string input, bool expected) =>
        Assert.Equal(expected, Validation.ValidEmail(input));

    [Theory]
    [InlineData("12345678", true)]
    [InlineData("curta", false)]
    public void PasswordRules(string input, bool expected) =>
        Assert.Equal(expected, Validation.ValidPassword(input));
}
