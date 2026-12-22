using Jellyfin.Plugin.Healfin.Probes;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Control = Jellyfin.Plugin.Healfin.Probes.ChecklistProbe.Control;

namespace Jellyfin.Plugin.Healfin.Tests;

public class ChecklistTests
{
    [Theory]
    [InlineData(PluginStatus.Active, "12.4.0.0", true, Verdict.Ok)]
    [InlineData(PluginStatus.Active, "", true, Verdict.Ok)]             // bundled plugins carry no targetAbi
    [InlineData(PluginStatus.Disabled, "12.4.0.0", false, Verdict.Ok)]
    [InlineData(PluginStatus.Restart, "12.4.0.0", true, Verdict.Warn)]
    [InlineData(PluginStatus.Active, "10.11.10.0", true, Verdict.Ok)]   // built for an older major, loads and runs (F18)
    [InlineData(PluginStatus.Active, "10.10.0.0", true, Verdict.Ok)]    // prod: Moonbase 3.2.0
    [InlineData(PluginStatus.Active, "99.0.0.0", false, Verdict.Fail)]  // listed Active, never loaded
    [InlineData(PluginStatus.NotSupported, "12.4.0.0", false, Verdict.Fail)]
    [InlineData(PluginStatus.Malfunctioned, "12.4.0.0", false, Verdict.Fail)]
    public void Plugins(PluginStatus status, string abi, bool loaded, Verdict expected) =>
        Assert.Equal(expected, ChecklistProbe.JudgePlugins(
            [("Healfin", "0.1.0.0", "12.4.0.0", PluginStatus.Active, true), ("Other", "1.0", abi, status, loaded)], new Version(12, 4, 0)).Status);

    [Fact]
    public void AnExcusedPlugin_NoLongerCounts_TheOthersStillDo()
    {
        var getAvatar = ("GetAvatar", "1.0", "10.11.10.0", PluginStatus.Active, true);
        var server = new Version(12, 4, 0);
        var excused = ChecklistProbe.JudgePlugins([getAvatar], server, ["getavatar"]);
        Assert.Equal(Verdict.Ok, excused.Status);
        Assert.Contains("GetAvatar 1.0 abi 10.11.10.0: Active, excused", excused.Details);
        Assert.Equal(Verdict.Fail, ChecklistProbe.JudgePlugins([getAvatar, ("Broken", "1.0", "12.4.0.0", PluginStatus.Malfunctioned, false)], server, ["GetAvatar"]).Status);
    }

    [Fact]
    public void DefaultVersion_NamesTheFilm()
    {
        var id = Guid.NewGuid();
        Assert.Equal([$"Some Film (2016) ({id:N})"], ChecklistProbe.JudgeDefaultVersions([(id, "Some Film (2016)", [300L, 500L])]).Details);
    }

    [Fact]
    public void DefaultVersion_WantsTheHeaviestFirst()
    {
        Assert.Equal(Verdict.Off, ChecklistProbe.JudgeDefaultVersions([(Guid.NewGuid(), "Film", [100L])]).Status);
        Assert.Equal(Verdict.Ok, ChecklistProbe.JudgeDefaultVersions([(Guid.NewGuid(), "Film", [500L, 300L])]).Status);
        var wrong = ChecklistProbe.JudgeDefaultVersions([(Guid.NewGuid(), "Film", [500L, 300L]), (Guid.NewGuid(), "Film", [300L, 500L])]);
        Assert.Equal((Verdict.Warn, "1/2 film(s) serve a lighter version first"), (wrong.Status, wrong.Reason));
    }

    [Fact]
    public void ClientAddresses_WarnWhenEverySessionComesFromARelay()
    {
        Assert.Equal(Verdict.Off, ChecklistProbe.JudgeClientAddresses(["10.0.0.5"], []).Status);
        Assert.Equal(Verdict.Warn, ChecklistProbe.JudgeClientAddresses(["172.18.0.2:41234", "172.18.0.2"], ["172.18.0.2"]).Status);
        Assert.Equal(Verdict.Ok, ChecklistProbe.JudgeClientAddresses(["172.18.0.2", "203.0.113.9"], ["172.18.0.2"]).Status);
    }

    [Fact]
    public void ExpectedSettings_AreReadNotWritten_AndEachFailureIsNamed()
    {
        var settings = new Dictionary<string, object> { ["server.LogFileRetentionDays"] = 3, ["encoding.AllowHevcEncoding"] = false };
        object? Setting(string scope, string name) => settings.GetValueOrDefault($"{scope}.{name}");
        int? Triggers(string key) => key == "RefreshLibrary" ? 1 : key == "CleanupUserDataTask" ? 0 : null;

        Assert.Equal(Verdict.Off, ChecklistProbe.JudgeExpected([], Setting, Triggers).Status);
        Assert.Equal(Verdict.Ok, ChecklistProbe.JudgeExpected(["server.LogFileRetentionDays <= 3", "encoding.AllowHevcEncoding = false", "task RefreshLibrary scheduled"], Setting, Triggers).Status);

        var r = ChecklistProbe.JudgeExpected(["server.LogFileRetentionDays >= 14", "task CleanupUserDataTask scheduled", "server.Nope = 1", "gibberish"], Setting, Triggers);
        Assert.Equal(Verdict.Warn, r.Status);
        Assert.Equal(
            ["server.LogFileRetentionDays is 3, expected >= 14", "task CleanupUserDataTask scheduled: no trigger", "server.Nope = 1: unknown setting", "gibberish: unreadable rule"],
            r.Details);

        // The reason reaches the summary, read with the monitoring token: no value, no raw rule.
        Assert.Equal("server.LogFileRetentionDays is not as expected; task CleanupUserDataTask: no trigger; server.Nope: unknown setting; rule 4: unreadable", r.Reason);
        var secret = ChecklistProbe.JudgeExpected(["server.CertificatePassword = guess"], (_, _) => "hunter2", Triggers);
        Assert.DoesNotContain("hunter2", secret.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("guess", secret.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AControlTurnedOff_IsNotRun_AndNeverCounts()
    {
        // No server services at all: every control that runs reads unknown; the one turned off reads off.
        var probe = new ChecklistProbe(new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider());
        var r = probe.Run(new PluginConfiguration { ChecklistOff = ["DefaultVersion"] }, default);
        Assert.Equal("off", r.Data!["defaultVersion"]);
        Assert.Equal("unknown", r.Data["plugins"]);
    }

    [Fact]
    public void Summary_IgnoresOffControls_AndIsOffWhenNothingIsChecked()
    {
        Assert.Equal(Verdict.Off, ChecklistProbe.Summarize([new Control("gpu", Verdict.Off, "none", [])]).Status);
        var r = ChecklistProbe.Summarize([new Control("plugins", Verdict.Ok, "7 loaded", []), new Control("gpu", Verdict.Off, "none", []), new Control("defaultVersion", Verdict.Warn, "1/1", [])]);
        Assert.Equal((Verdict.Warn, "defaultVersion: 1/1"), (r.Status, r.Reason));
        Assert.Equal("off", r.Data!["gpu"]);
    }
}
