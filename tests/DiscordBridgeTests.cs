using System.Text.Json;
using Friheim.Api;
using Xunit;

namespace Friheim.Api.Tests;

/// <summary>
/// Discord bridge rules (Allan, 2026-12-27): webhook URLs are
/// credentials and only the real Discord HTTPS shape is accepted,
/// mentions can never ping through the bridge, and text is cleaned
/// and capped before it leaves the API.
/// </summary>
public class DiscordBridgeTests
{
    private const string Token = "abcdefghijklmnopqrstuvwxyz0123456789ABCD-_";
    private static string Webhook(string host = "discord.com") =>
        $"https://{host}/api/webhooks/123456789012345678/{Token}";

    [Theory]
    [InlineData("discord.com")]
    [InlineData("discordapp.com")]
    public void RealDiscordWebhookUrlsAreAccepted(string host) =>
        Assert.True(DiscordBridgeCore.IsValidWebhookUrl(Webhook(host)));

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    // Plain HTTP, lookalike hosts and internal targets are SSRF bait.
    [InlineData("http://discord.com/api/webhooks/123456789012345678/" + Token)]
    [InlineData("https://discord.com.evil.example/api/webhooks/123456789012345678/" + Token)]
    [InlineData("https://127.0.0.1/api/webhooks/123456789012345678/" + Token)]
    [InlineData("https://discord.com:8443/api/webhooks/123456789012345678/" + Token)]
    [InlineData("https://user:pass@discord.com/api/webhooks/123456789012345678/" + Token)]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/" + Token + "?wait=true")]
    // Wrong shape: short id, short token, extra path.
    [InlineData("https://discord.com/api/webhooks/123/" + Token)]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/short")]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/" + Token + "/extra")]
    [InlineData("https://discord.com/api/channels/123456789012345678/" + Token)]
    public void AnythingElseIsRejected(string url) =>
        Assert.False(DiscordBridgeCore.IsValidWebhookUrl(url));

    [Fact]
    public void BearerNeedsTheExactSecret()
    {
        const string secret = "0123456789abcdef-bridge-secret";
        Assert.True(DiscordBridgeCore.BearerOk("Bearer " + secret, secret));
        Assert.False(DiscordBridgeCore.BearerOk("Bearer wrong-secret-value", secret));
        Assert.False(DiscordBridgeCore.BearerOk(secret, secret));
        Assert.False(DiscordBridgeCore.BearerOk("", secret));
        // A too-short configured secret never authenticates anyone.
        Assert.False(DiscordBridgeCore.BearerOk("Bearer short", "short"));
    }

    [Theory]
    [InlineData("", "Friheim")]
    [InlineData("pure", "Midgard Pure")]
    [InlineData(" Swift ", "Swift")]
    [InlineData("STORM", "Storm")]
    public void KnownRealmsGetLabels(string realm, string label) =>
        Assert.Equal(label, DiscordBridgeCore.RealmLabel(realm));

    [Theory]
    [InlineData("ragnarok")]
    [InlineData("pure; DROP TABLE")]
    public void UnknownRealmsAreRejected(string realm) =>
        Assert.Null(DiscordBridgeCore.RealmLabel(realm));

    [Fact]
    public void MentionsAreNeutralisedAndControlsStripped()
    {
        var cleaned = DiscordBridgeCore.Clean(
            "@everyone @here <@123456> <@&789> <#42>\u0007 hi", 500);
        Assert.DoesNotContain("@everyone", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("@here", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("<@", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("<#", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("\u0007", cleaned, StringComparison.Ordinal);
        Assert.Contains("hi", cleaned);
    }

    [Fact]
    public void CleanCapsLengthAndHandlesEmpty()
    {
        Assert.Equal("", DiscordBridgeCore.Clean(null, 10));
        Assert.Equal("", DiscordBridgeCore.Clean("   ", 10));
        Assert.Equal(10, DiscordBridgeCore.Clean(new string('a', 50), 10).Length);
    }

    [Theory]
    [InlineData("Allfa", true)]
    [InlineData("A B_c-1", true)]
    [InlineData("", false)]
    [InlineData("bad@name", false)]
    [InlineData("**bold**", false)]
    public void CharacterNamesAreConstrained(string name, bool valid) =>
        Assert.Equal(valid, DiscordBridgeCore.ValidCharacter(name));

    [Fact]
    public void EveryPayloadForbidsMentions()
    {
        foreach (var payload in new[]
        {
            DiscordBridgeCore.AnnouncementPayload("@everyone", "body <@1>", "Storm"),
            DiscordBridgeCore.RequestPayload("Allfa", "Storm", "@here help"),
            DiscordBridgeCore.ChatPayload("Allfa", "Storm", "@everyone hi"),
        })
        {
            using var doc = JsonDocument.Parse(payload);
            var parse = doc.RootElement
                .GetProperty("allowed_mentions").GetProperty("parse");
            Assert.Equal(0, parse.GetArrayLength());
            Assert.Equal("Friheim",
                doc.RootElement.GetProperty("username").GetString());
            Assert.DoesNotContain("@everyone", payload, StringComparison.Ordinal);
            Assert.DoesNotContain("@here", payload, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnnouncementAndRequestEmbedsCarryRealmAndCharacter()
    {
        using var announce = JsonDocument.Parse(
            DiscordBridgeCore.AnnouncementPayload("WoE", "Starts soon", "Storm"));
        var embed = announce.RootElement.GetProperty("embeds")[0];
        Assert.Equal("WoE", embed.GetProperty("title").GetString());
        Assert.Equal("Storm",
            embed.GetProperty("footer").GetProperty("text").GetString());

        using var request = JsonDocument.Parse(
            DiscordBridgeCore.RequestPayload("Allfa", "Midgard Pure", "stuck"));
        var fields = request.RootElement.GetProperty("embeds")[0]
            .GetProperty("fields");
        Assert.Equal("Allfa", fields[0].GetProperty("value").GetString());
        Assert.Equal("Midgard Pure", fields[1].GetProperty("value").GetString());
    }

    [Fact]
    public void ChatPayloadIsCappedAtDiscordLimit()
    {
        using var doc = JsonDocument.Parse(DiscordBridgeCore.ChatPayload(
            "Allfa", "Storm", new string('x', 5000)));
        Assert.True(doc.RootElement.GetProperty("content")
            .GetString()!.Length <= 2000);
    }
}
