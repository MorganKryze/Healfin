using Jellyfin.Plugin.Healfin.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Xunit;
using static Jellyfin.Plugin.Healfin.Tests.PolicyValidationTests;

namespace Jellyfin.Plugin.Healfin.Tests;

[Collection("Plugin.Instance")]
public sealed class SummaryTokenTests
{
    [Fact]
    public void OnlyTheIssuedToken_Matches()
    {
        var token = SummaryToken.New();
        var hash = SummaryToken.Hash(token);
        Assert.Equal(43, token.Length); // 256 bits, base64url, no padding
        Assert.DoesNotContain(token, hash, StringComparison.Ordinal);
        Assert.True(SummaryToken.Matches(token, hash));
        Assert.True(SummaryToken.Matches(token, hash.ToLowerInvariant()));
        Assert.False(SummaryToken.Matches(SummaryToken.New(), hash));
        Assert.False(SummaryToken.Matches(token + " ", hash));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("anything", "")]          // no token configured: nobody gets in
    [InlineData("anything", null)]
    [InlineData("anything", "not-a-hash")]
    public void NoConfiguredOrPresentedToken_NeverMatches(string? presented, string? stored) =>
        Assert.False(SummaryToken.Matches(presented, stored));

    [Fact]
    public void APageSave_KeepsTheTokenGeneratedSinceThePageLoaded()
    {
        var dir = Directory.CreateTempSubdirectory("healfin-token-");
        try
        {
            var plugin = new Plugin(Fake<IApplicationPaths>.With(dir.FullName), Fake<IXmlSerializer>.With(dir.FullName));
            var hash = SummaryToken.Hash(SummaryToken.New());
            plugin.SetSummaryTokenHash(hash);

            plugin.UpdateConfiguration(new PluginConfiguration { SummaryTokenHash = string.Empty }); // what an old page sends
            Assert.Equal(hash, plugin.Configuration.SummaryTokenHash);

            plugin.UpdateConfiguration(new PluginConfiguration { SummaryTokenHash = new string('0', 64) }); // nor can a save set one
            Assert.Equal(hash, plugin.Configuration.SummaryTokenHash);

            plugin.SetSummaryTokenHash(null);
            Assert.Equal(string.Empty, plugin.Configuration.SummaryTokenHash);
        }
        finally
        {
            Plugin.Instance?.SetSummaryTokenHash(null);
            dir.Delete(true);
        }
    }
}
