using System.Globalization;
using System.Net;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Healfin.Probes;

/// <summary>
/// After-upgrade checklist (SPEC §4.5): plugin statuses, GPU readiness, the version served by default for films with
/// several versions, real client addresses behind relays, expected settings. Runs once the server is stable, then
/// daily. A control without policy is off and never counts.
/// </summary>
public sealed class ChecklistProbe(IServiceProvider services) : IProbe
{
    public string Id => "checklist";

    public TimeSpan Cadence => TimeSpan.FromHours(24);

    public bool Heavy => false;

    public TimeSpan MaxDuration => TimeSpan.FromMinutes(2);

    public sealed record Control(string Name, Verdict Status, string Reason, IReadOnlyList<string> Details);

    public Task<ProbeResult> RunAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Run(Plugin.Instance?.Configuration ?? new PluginConfiguration(), cancellationToken));

    public ProbeResult Run(PluginConfiguration config, CancellationToken cancellationToken)
    {
        var off = config.ChecklistOff.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A control turned off is not even run.
        Control Guard(string name, Func<Control> check) =>
            off.Contains(name) ? new Control(name, Verdict.Off, "turned off in the configuration", []) : ChecklistProbe.Guard(name, check);

        IReadOnlyList<Control> controls =
        [
            Guard("plugins", () => Plugins(config.ExcusedPlugins)),
            Guard("gpu", Gpu),
            Guard("defaultVersion", () => DefaultVersion(cancellationToken)),
            Guard("clientAddress", () => ClientAddress(config.RelayAddresses)),
            Guard("expectedSettings", () => ExpectedSettings(config.ExpectedSettings)),
        ];
        return Summarize(controls);
    }

    public static ProbeResult Summarize(IReadOnlyList<Control> controls)
    {
        var active = controls.Where(c => c.Status != Verdict.Off).ToList();
        var status = active.Count == 0 ? Verdict.Off : Verdicts.Worst(active.Select(c => c.Status));
        var notOk = active.Where(c => c.Status != Verdict.Ok).Select(c => $"{c.Name}: {c.Reason}").ToList();
        var reason = notOk.Count == 0 ? $"{active.Count} check(s) ok, {controls.Count - active.Count} off" : string.Join("; ", notOk);
        var data = controls.ToDictionary(c => c.Name, c => (object)c.Status.Wire());
        return new ProbeResult(status, reason, data) { Detail = controls.Select(c => new { c.Name, Status = c.Status.Wire(), c.Reason, c.Details }).ToList() };
    }

    // One control failing to read must not hide the others.
    private static Control Guard(string name, Func<Control> check)
    {
        try
        {
            return check();
        }
        catch (Exception e)
        {
            return new Control(name, Verdict.Unknown, $"error: {e.GetType().Name}", []);
        }
    }

    /// <summary>
    /// Measured in 12.4 (SPEC F18): the status alone lies. A plugin whose targetAbi is above the server is skipped at
    /// load yet listed Active; one built for an older major version loads, is listed Active, and runs: not a fault.
    /// </summary>
    public static Control JudgePlugins(IEnumerable<(string Name, string Version, string Abi, PluginStatus Status, bool Loaded)> plugins, Version server, string[]? excused = null)
    {
        var accepted = (excused ?? []).Select(e => e.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // System.Version ranks a missing component below 0 (12.4.0.0 > 12.4.0): compare major.minor.build only.
        static Version Norm(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
        server = Norm(server);
        var list = plugins.ToList();
        var problems = new List<string>();
        var verdict = Verdict.Ok;
        foreach (var p in list)
        {
            var abi = Version.TryParse(p.Abi, out var v) ? Norm(v) : null;
            (Verdict Level, string What)? issue = p.Status switch
            {
                PluginStatus.Malfunctioned or PluginStatus.NotSupported => (Verdict.Fail, p.Status.ToString()),
                PluginStatus.Active when !p.Loaded => (Verdict.Fail, "listed Active but not loaded"),
                PluginStatus.Active when abi is not null && abi > server => (Verdict.Fail, $"built for {p.Abi}, newer than the server"),
                PluginStatus.Restart => (Verdict.Warn, "waits for a restart"),
                // An older major that loaded runs (F18; prod: Moonbase built for 10.10, GetAvatar for 10.11): a break shows
                // as Malfunctioned or not loaded, both judged above. The ABI stays in the details.
                _ => null,
            };
            if (issue is not null && accepted.Contains(p.Name))
            {
                continue; // known and accepted: listed in the details only
            }

            if (issue is { } i)
            {
                problems.Add($"{p.Name} {i.What}");
                verdict = Verdicts.Worst([verdict, i.Level]);
            }
        }

        var details = list.Select(p => $"{p.Name} {p.Version} abi {p.Abi}: {p.Status}{(p.Loaded ? string.Empty : ", not loaded")}{(accepted.Contains(p.Name) ? ", excused" : string.Empty)}").ToList();
        return new Control("plugins", verdict, problems.Count == 0 ? $"{list.Count} loaded" : string.Join(", ", problems), details);
    }

    private Control Plugins(string[] excused) => JudgePlugins(
        services.Require<IPluginManager>().Plugins.Select(p => (p.Name, p.Version.ToString(), p.Manifest.TargetAbi ?? string.Empty, p.Manifest.Status, p.Instance is not null)),
        services.Require<MediaBrowser.Controller.IServerApplicationHost>().ApplicationVersion,
        excused);

    /// <summary>
    /// No hardware acceleration configured: off. Configured: the encoder and the render device must exist.
    /// ponytail: the 2 s encode self-test of SPEC §4.5 is not built; it can only be proven in production.
    /// </summary>
    private Control Gpu()
    {
        var encoding = services.Require<IConfigurationManager>().GetEncodingOptions();
        if (encoding.HardwareAccelerationType == HardwareAccelerationType.none)
        {
            return new Control("gpu", Verdict.Off, "no hardware acceleration configured", []);
        }

        var encoder = services.Require<IMediaEncoder>().EncoderPath;
        var device = encoding.HardwareAccelerationType switch
        {
            HardwareAccelerationType.vaapi => encoding.VaapiDevice,
            HardwareAccelerationType.qsv => encoding.QsvDevice,
            _ => null,
        };
        var missing = new List<string>();
        if (string.IsNullOrEmpty(encoder) || !File.Exists(encoder))
        {
            missing.Add("encoder");
        }

        if (!string.IsNullOrEmpty(device) && !File.Exists(device))
        {
            missing.Add("render device"); // never the path: the summary may be read with the monitoring token
        }

        var accel = encoding.HardwareAccelerationType.ToString();
        return missing.Count > 0
            ? new Control("gpu", Verdict.Fail, $"{accel} configured, missing {string.Join(", ", missing)}", [])
            : new Control("gpu", Verdict.Ok, $"{accel} configured, encoder and device present (encode self-test not built)", []);
    }

    /// <summary>Case D2: for each film with several versions, the first source the server offers should be the heaviest.</summary>
    public static Control JudgeDefaultVersions(IEnumerable<(Guid Item, string Name, IReadOnlyList<long?> Sizes)> films)
    {
        var multi = films.Where(f => f.Sizes.Count > 1).ToList();
        if (multi.Count == 0)
        {
            return new Control("defaultVersion", Verdict.Off, "no film with several versions", []);
        }

        var wrong = multi.Where(f => (f.Sizes[0] ?? 0) < f.Sizes.Max(s => s ?? 0)).Select(f => $"{f.Name} ({f.Item:N})").ToList();
        return wrong.Count == 0
            ? new Control("defaultVersion", Verdict.Ok, $"{multi.Count} film(s): heaviest version first", [])
            : new Control("defaultVersion", Verdict.Warn, $"{wrong.Count}/{multi.Count} film(s) serve a lighter version first", wrong);
    }

    private Control DefaultVersion(CancellationToken cancellationToken)
    {
        var library = services.Require<ILibraryManager>();
        var sources = services.Require<IMediaSourceManager>();
        var films = library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie], Recursive = true, IsVirtualItem = false })
            .OfType<Video>()
            .Where(v => v.MediaSourceCount > 1)
            .Select(v =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (v.Id, v.Name, (IReadOnlyList<long?>)sources.GetStaticMediaSources(v, false, null).Select(s => s.Size).ToList());
            });
        return JudgeDefaultVersions(films);
    }

    /// <summary>Case H5: if every remote session comes from a relay address, the relay hides the real clients.</summary>
    public static Control JudgeClientAddresses(IEnumerable<string?> remoteEndPoints, string[] relays)
    {
        if (relays.Length == 0)
        {
            return new Control("clientAddress", Verdict.Off, "no relay address configured", []);
        }

        var addresses = remoteEndPoints.Where(a => !string.IsNullOrEmpty(a)).Select(a => Host(a!)).ToList();
        if (addresses.Count == 0)
        {
            return new Control("clientAddress", Verdict.Ok, "no session to judge", []);
        }

        var behind = addresses.Count(a => relays.Any(r => string.Equals(Host(r), a, StringComparison.OrdinalIgnoreCase)));
        return behind == addresses.Count
            ? new Control("clientAddress", Verdict.Warn, $"all {addresses.Count} session(s) come from a relay address: real clients are hidden", [])
            : new Control("clientAddress", Verdict.Ok, $"{addresses.Count - behind}/{addresses.Count} session(s) with a real address", []);
    }

    private static string Host(string endPoint) =>
        IPEndPoint.TryParse(endPoint, out var ep) ? ep.Address.ToString() : endPoint.Trim();

    private Control ClientAddress(string[] relays) =>
        JudgeClientAddresses(services.Require<ISessionManager>().Sessions.Select(s => s.RemoteEndPoint), relays);

    /// <summary>
    /// Rules: "server.&lt;Property&gt; &lt;op&gt; &lt;value&gt;", "encoding.&lt;Property&gt; &lt;op&gt; &lt;value&gt;" (op: = != &gt;= &lt;= &gt; &lt;),
    /// or "task &lt;Key&gt; scheduled". Values are read by reflection on the server's configuration objects, never written.
    /// </summary>
    public static Control JudgeExpected(string[] rules, Func<string, string, object?> setting, Func<string, int?> taskTriggers)
    {
        if (rules.Length == 0)
        {
            return new Control("expectedSettings", Verdict.Off, "no expected setting configured", []);
        }

        // The reason reaches the summary, which the monitoring token reads: names only, never a value (a rule may
        // target a secret setting). The detail, for administrators, keeps the values.
        List<string> reasons = [], details = [];
        for (var i = 0; i < rules.Length; i++)
        {
            var rule = rules[i];
            var parts = rule.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            (string Reason, string Detail)? failure;
            if (parts is ["task", var key, "scheduled"])
            {
                failure = taskTriggers(key) switch
                {
                    null => ($"task {key}: no such task", $"{rule}: no such task"),
                    0 => ($"task {key}: no trigger", $"{rule}: no trigger"),
                    _ => null,
                };
            }
            else if (parts is [var path, var op, .. var rest] && path.Split('.') is [var scope, var name] && rest.Length > 0)
            {
                var expected = string.Join(' ', rest);
                var actual = setting(scope, name);
                failure = actual is null ? ($"{path}: unknown setting", $"{rule}: unknown setting")
                    : Compare(actual, op, expected) is { } ok ? (ok ? null : ($"{path} is not as expected", $"{path} is {Format(actual)}, expected {op} {expected}"))
                    : ($"{path}: cannot compare", $"{rule}: cannot compare");
            }
            else
            {
                failure = ($"rule {i + 1}: unreadable", $"{rule}: unreadable rule");
            }

            if (failure is { } f)
            {
                reasons.Add(f.Reason);
                details.Add(f.Detail);
            }
        }

        return reasons.Count == 0
            ? new Control("expectedSettings", Verdict.Ok, $"{rules.Length} rule(s) met", [])
            : new Control("expectedSettings", Verdict.Warn, string.Join("; ", reasons), details);
    }

    private static string Format(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    private static bool? Compare(object actual, string op, string expected)
    {
        int? order = double.TryParse(Format(actual), NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
                     && double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var e)
            ? a.CompareTo(e)
            : op is "=" or "!=" ? (string.Equals(Format(actual), expected, StringComparison.OrdinalIgnoreCase) ? 0 : 1) : null;
        return order is not { } o ? null : op switch
        {
            "=" => o == 0,
            "!=" => o != 0,
            ">=" => o >= 0,
            "<=" => o <= 0,
            ">" => o > 0,
            "<" => o < 0,
            _ => null,
        };
    }

    private Control ExpectedSettings(string[] rules)
    {
        var configuration = services.Require<IServerConfigurationManager>();
        object? Setting(string scope, string name)
        {
            object? source = scope switch
            {
                "server" => configuration.Configuration,
                "encoding" => configuration.GetEncodingOptions(),
                _ => null,
            };
            return source?.GetType().GetProperty(name)?.GetValue(source);
        }

        var tasks = services.Require<ITaskManager>().ScheduledTasks;
        return JudgeExpected(rules, Setting, key => tasks.FirstOrDefault(t => t.ScheduledTask.Key == key)?.Triggers.Count);
    }
}
