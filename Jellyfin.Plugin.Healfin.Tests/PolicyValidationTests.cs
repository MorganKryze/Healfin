using System.Reflection;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

[Collection("Plugin.Instance")]
public class PolicyValidationTests
{
    private static IReadOnlyList<string> Faults(Action<PluginConfiguration> change)
    {
        var c = new PluginConfiguration();
        change(c);
        return Plugin.PolicyFaults(c);
    }

    [Fact]
    public void TheDefaults_HaveNoFault() => Assert.Empty(Plugin.PolicyFaults(new PluginConfiguration()));

    public static TheoryData<string, double, double?> IntBounds => new()
    {
        { nameof(PluginConfiguration.GraceSeconds), 0, 3600 },
        { nameof(PluginConfiguration.WindowStartHour), 0, 23 },
        { nameof(PluginConfiguration.WindowEndHour), 0, 23 },
        { nameof(PluginConfiguration.LossWindowDays), 1, 90 },
        { nameof(PluginConfiguration.RetentionDays), 1, 3650 },
        { nameof(PluginConfiguration.WalNoGoMegabytes), 1, null },
        { nameof(PluginConfiguration.ReconcileWarnCount), 1, null },
        { nameof(PluginConfiguration.ReconcileFailCount), 1, null },
        { nameof(PluginConfiguration.ReconcileRootTimeoutMinutes), 1, 120 },
        { nameof(PluginConfiguration.ImagesWarnLost), 1, null },
        { nameof(PluginConfiguration.ImagesFailLost), 1, null },
        { nameof(PluginConfiguration.WatchedWarnLost), 1, null },
        { nameof(PluginConfiguration.WatchedFailLost), 1, null },
        { nameof(PluginConfiguration.WatchedRetentionDays), 1, 3650 },
        { nameof(PluginConfiguration.ReconcileFailPercent), 0, 100 },
        { nameof(PluginConfiguration.ImagesFailPoints), 0, 100 },
        { nameof(PluginConfiguration.WatchedFailPercent), 0, 100 },
    };

    private static void Set(PluginConfiguration c, string name, double value)
    {
        var p = typeof(PluginConfiguration).GetProperty(name)!;
        p.SetValue(c, p.PropertyType == typeof(int) ? (object)(int)value : value);
        // keep the pairs valid while one side moves
        if (name.EndsWith("WarnCount", StringComparison.Ordinal)) c.ReconcileFailCount = Math.Max(c.ReconcileFailCount, (int)value);
        if (name == nameof(PluginConfiguration.ImagesWarnLost)) c.ImagesFailLost = Math.Max(c.ImagesFailLost, (int)value);
        if (name == nameof(PluginConfiguration.WatchedWarnLost)) c.WatchedFailLost = Math.Max(c.WatchedFailLost, (int)value);
        if (name.EndsWith("FailCount", StringComparison.Ordinal)) c.ReconcileWarnCount = Math.Max(1, Math.Min(c.ReconcileWarnCount, (int)value));
        if (name == nameof(PluginConfiguration.ImagesFailLost)) c.ImagesWarnLost = Math.Max(1, Math.Min(c.ImagesWarnLost, (int)value));
        if (name == nameof(PluginConfiguration.WatchedFailLost)) c.WatchedWarnLost = Math.Max(1, Math.Min(c.WatchedWarnLost, (int)value));
    }

    [Theory]
    [MemberData(nameof(IntBounds))]
    public void EachBound_PassesAtItsEdge_AndFailsOneStepPast(string name, double min, double? max)
    {
        Assert.Empty(Faults(c => Set(c, name, min)));
        Assert.Equal([name], Faults(c => Set(c, name, min - 1)));
        if (max is double top)
        {
            Assert.Empty(Faults(c => Set(c, name, top)));
            Assert.Equal([name], Faults(c => Set(c, name, top + 1)));
        }
    }

    // the page's percent inputs step by 0.1, so one step past an edge is 0.1 away
    [Theory]
    [InlineData(nameof(PluginConfiguration.ReconcileFailPercent))]
    [InlineData(nameof(PluginConfiguration.ImagesFailPoints))]
    [InlineData(nameof(PluginConfiguration.WatchedFailPercent))]
    public void APercent_PassesAtItsEdges_AndFailsOneTenthPast(string name)
    {
        Assert.Empty(Faults(c => Set(c, name, 0)));
        Assert.Empty(Faults(c => Set(c, name, 100)));
        Assert.Equal([name], Faults(c => Set(c, name, -0.1)));
        Assert.Equal([name], Faults(c => Set(c, name, 100.1)));
    }

    [Theory]
    [InlineData(nameof(PluginConfiguration.ReconcileFailCount), nameof(PluginConfiguration.ReconcileWarnCount))]
    [InlineData(nameof(PluginConfiguration.ImagesFailLost), nameof(PluginConfiguration.ImagesWarnLost))]
    [InlineData(nameof(PluginConfiguration.WatchedFailLost), nameof(PluginConfiguration.WatchedWarnLost))]
    public void AFailThresholdBelowItsWarn_IsAFault(string fail, string warn)
    {
        var c = new PluginConfiguration();
        typeof(PluginConfiguration).GetProperty(warn)!.SetValue(c, 5);
        typeof(PluginConfiguration).GetProperty(fail)!.SetValue(c, 5);
        Assert.Empty(Plugin.PolicyFaults(c));
        typeof(PluginConfiguration).GetProperty(fail)!.SetValue(c, 4);
        Assert.Equal([fail], Plugin.PolicyFaults(c));
    }

    [Theory]
    [InlineData(nameof(PluginConfiguration.ReconcileFailPercent), double.NaN)]
    [InlineData(nameof(PluginConfiguration.ImagesFailPoints), double.NaN)]
    [InlineData(nameof(PluginConfiguration.WatchedFailPercent), double.NaN)]
    [InlineData(nameof(PluginConfiguration.ReconcileFailPercent), double.PositiveInfinity)]
    [InlineData(nameof(PluginConfiguration.ImagesFailPoints), double.NegativeInfinity)]
    [InlineData(nameof(PluginConfiguration.WatchedFailPercent), double.PositiveInfinity)]
    public void ANonFinitePercent_IsAFault(string name, double value) =>
        Assert.Equal([name], Faults(c => typeof(PluginConfiguration).GetProperty(name)!.SetValue(c, value)));

    [Fact]
    public void EveryFaultyProperty_IsNamed() =>
        Assert.Equal(
            [nameof(PluginConfiguration.WindowStartHour), nameof(PluginConfiguration.ReconcileRootTimeoutMinutes)],
            Faults(c => { c.WindowStartHour = 99; c.ReconcileRootTimeoutMinutes = -5; }));

    [Fact]
    public void UpdateConfiguration_RefusesABadPolicy_AndKeepsTheStoredOne()
    {
        var dir = Directory.CreateTempSubdirectory("healfin-policy-");
        try
        {
            var plugin = new Plugin(Fake<IApplicationPaths>.With(dir.FullName), Fake<IXmlSerializer>.With(dir.FullName));
            var before = plugin.Configuration;
            var bad = new PluginConfiguration { WindowStartHour = 99 };

            var e = Assert.Throws<ArgumentException>(() => plugin.UpdateConfiguration(bad));
            Assert.Contains(nameof(PluginConfiguration.WindowStartHour), e.Message, StringComparison.Ordinal);
            Assert.Same(before, plugin.Configuration);

            // constructing a plugin sets Plugin.Instance, which other tests read: only the defaults are ever stored here
            var good = new PluginConfiguration();
            plugin.UpdateConfiguration(good);
            Assert.Same(good, plugin.Configuration);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    /// <summary>A stand-in: string members answer a scratch folder, deserializing answers a fresh policy, the rest does nothing.</summary>
    public class Fake<T> : DispatchProxy
        where T : class
    {
        private string _dir = string.Empty;

        public static T With(string dir)
        {
            var proxy = Create<T, Fake<T>>();
            ((Fake<T>)(object)proxy)._dir = dir;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var type = targetMethod!.ReturnType;
            if (type == typeof(string)) return _dir;
            if (targetMethod.Name.StartsWith("Deserialize", StringComparison.Ordinal)) return new PluginConfiguration();
            return type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
        }
    }
}
