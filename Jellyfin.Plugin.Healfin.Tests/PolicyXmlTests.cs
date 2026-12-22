using System.Xml.Serialization;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

/// <summary>
/// Jellyfin stores the policy as XML. The serializer appends to a list that a constructor already filled, so a list
/// with initial values would double on every reload; these tests pin that a saved policy reads back as saved.
/// </summary>
public class PolicyXmlTests
{
    private static PluginConfiguration RoundTrip(PluginConfiguration config)
    {
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        serializer.Serialize(writer, config);
        using var reader = new StringReader(writer.ToString());
        return (PluginConfiguration)serializer.Deserialize(reader)!;
    }

    [Fact]
    public void PolicyLists_SurviveASaveAndReloadWithoutDuplicates()
    {
        var saved = new PluginConfiguration
        {
            ReconcileIgnore = ["*/sample/*", "*/extras/*"],
            RelayAddresses = ["192.0.2.10"],
            ExcusedPlugins = ["Some Plugin"],
            InterruptibleTasks = ["SomeTaskKey"],
            ExpectedSettings = ["server.LogFileRetentionDays >= 14", "task RefreshLibrary scheduled"],
            ChecklistOff = ["gpu"],
        };

        var reloaded = RoundTrip(RoundTrip(saved));

        Assert.Equal(saved.ReconcileIgnore, reloaded.ReconcileIgnore);
        Assert.Equal(saved.RelayAddresses, reloaded.RelayAddresses);
        Assert.Equal(saved.ExcusedPlugins, reloaded.ExcusedPlugins);
        Assert.Equal(saved.InterruptibleTasks, reloaded.InterruptibleTasks);
        Assert.Equal(saved.ExpectedSettings, reloaded.ExpectedSettings);
        Assert.Equal(saved.ChecklistOff, reloaded.ChecklistOff);
    }
}
