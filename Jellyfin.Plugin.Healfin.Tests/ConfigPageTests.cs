using System.Text.RegularExpressions;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

/// <summary>
/// Reads the embedded admin page as the server serves it and pins its hygiene and its labels: the page has no JS test
/// bench, so what the markup and script must and must not contain is checked here.
/// </summary>
public class ConfigPageTests
{
    private const string PageResource = "Jellyfin.Plugin.Healfin.Configuration.configPage.html";

    private static string Page()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(PageResource)
            ?? throw new InvalidOperationException(PageResource + " is not embedded");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Between(string text, string open, string close)
    {
        var start = text.IndexOf(open, StringComparison.Ordinal);
        Assert.True(start >= 0, open + " is missing");
        start = text.IndexOf('>', start) + 1;
        var end = text.IndexOf(close, start, StringComparison.Ordinal);
        Assert.True(end > start, close + " is missing");
        return text[start..end];
    }

    private static string Style() => Between(Page(), "<style", "</style>");

    private static string Script() => Between(Page(), "<script", "</script>");

    // The body of a named script function, whitespace collapsed: the page has no JS bench, so the statements its
    // display logic rests on are pinned here, and removing or weakening one turns a test red.
    private static string Function(string name)
    {
        var script = Script();
        var start = script.IndexOf("function " + name + "(", StringComparison.Ordinal);
        Assert.True(start >= 0, "function " + name + " is missing");
        var open = script.IndexOf('{', start);
        var depth = 0;
        for (var i = open; i < script.Length; i++)
        {
            depth += script[i] == '{' ? 1 : script[i] == '}' ? -1 : 0;
            if (depth == 0)
            {
                return Regex.Replace(script[open..(i + 1)], @"\s+", " ");
            }
        }

        throw new InvalidOperationException("function " + name + " is not closed");
    }

    [Fact]
    public void Page_KeepsItsStyleInsideThePage_WithEverySelectorScoped()
    {
        var page = Page();
        var open = page.IndexOf("<div id=\"HealfinConfigPage\"", StringComparison.Ordinal);
        Assert.True(open >= 0);
        var style = page.IndexOf("<style", StringComparison.Ordinal);
        Assert.True(style > open, "the style must sit inside the page div");
        Assert.Equal(-1, page.IndexOf("<style", style + 1, StringComparison.Ordinal));

        var css = Regex.Replace(Style(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var unscoped = new List<string>();
        var prelude = 0;
        for (var i = 0; i < css.Length; i++)
        {
            if (css[i] == '}' || css[i] == ';')
            {
                prelude = i + 1;
            }
            else if (css[i] == '{')
            {
                var head = css[prelude..i].Trim();
                prelude = i + 1;
                if (head.StartsWith("@media", StringComparison.Ordinal) || head.StartsWith("@container", StringComparison.Ordinal))
                {
                    continue;
                }

                unscoped.AddRange(head.Split(',').Select(s => s.Trim())
                    .Where(s => !s.StartsWith("#HealfinConfigPage", StringComparison.Ordinal)));
            }
        }

        Assert.Empty(unscoped);
    }

    [Fact]
    public void Page_LoadsNoExternalAsset()
    {
        var page = Page();
        var loaders = new[]
        {
            @"<link\b", @"@import\b",
            // src=, srcset= in markup and .src = in script, any spacing.
            @"\bsrc(set)?\s*=",
            // CSS functions ignore case; ApiClient.getUrl( is legitimate script, hence the look-behind.
            @"(?<![\w$])url\s*\(", @"image-set\s*\(",
            // A protocol-relative address in a string, an attribute or url(): //host/path.
            @"[""'(]\s*//",
            @"<(img|image|picture|iframe|frame|object|embed|video|audio|source|track|use|base)\b",
            @"\(\s*['""](img|image|iframe|frame|object|embed|video|audio|source|track|use|base|link|script|style)['""]",
            @"\bnew\s+(Image|Audio|Worker|SharedWorker|WebSocket|EventSource)\s*\(",
            @"\bfetch\s*\(", "XMLHttpRequest", "sendBeacon", @"\bimport\s*\(", "importScripts",
        };
        foreach (var loader in loaders)
        {
            Assert.False(Regex.IsMatch(page, loader, RegexOptions.IgnoreCase), "the page loads or sends through " + loader);
        }

        var http = Regex.Matches(page, "https?:[^\"'\\s]*", RegexOptions.IgnoreCase).Select(m => m.Value).Distinct();
        Assert.All(http, h => Assert.Equal("http://www.w3.org/2000/svg", h));
    }

    [Fact]
    public void Page_InsertsServerValuesAsTextOnly()
    {
        var page = Page();
        var sinks = new[]
        {
            "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "createContextualFragment", "DOMParser",
            "parseFromString", "srcdoc", "javascript:", @"\beval\s*\(", @"new\s+Function\b",
            // An inline handler set from script, or a timer given code as a string.
            @"setAttribute\(\s*['""]on", @"setAttributeNS\(", @"\bset(Timeout|Interval)\(\s*['""]",
        };
        foreach (var sink in sinks)
        {
            Assert.False(Regex.IsMatch(page, sink, RegexOptions.IgnoreCase), "the page parses or runs text through " + sink);
        }

        // Every link target, in markup or script, is a constant in-page fragment: a server value never becomes a URL.
        var targets = Regex.Matches(page, @"(\bhref\s*=\s*|setAttribute\(\s*['""](xlink:)?href['""]\s*,\s*)(?<value>.{0,2})", RegexOptions.IgnoreCase)
            .Select(m => m.Groups["value"].Value).ToList();
        Assert.NotEmpty(targets);
        Assert.All(targets, v => Assert.True(v is "'#" or "\"#", "a link target does not start with a constant #: " + v));
    }

    [Fact]
    public void Page_ScriptStaysEs5()
    {
        var script = Script();
        foreach (var modern in new[] { "=>", "let ", "const ", "`", "class " })
        {
            Assert.DoesNotContain(modern, script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Header_NamesEveryGlobalState()
    {
        var page = Page();
        foreach (var label in new[]
                 {
                     "need a look", "probes ok", "Summary unreadable (", "Dashboard, Logs", "Starting",
                     "Not stable yet", "Stable since", "Updated", "hf-live",
                 })
        {
            Assert.Contains(label, page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GlobalVerdict_ReadsUnknownWhenNoProbeIsActive()
    {
        var body = Function("globalVerdict");
        Assert.Contains("if (active.length === 0) { return 'unknown'; }", body, StringComparison.Ordinal);
        Assert.DoesNotContain("return 'ok'", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_AnnouncesOnlyThroughTheOneLiveRegion()
    {
        // #hf-live is the only channel: a role set by the script (a status per note, an alert on the header) is
        // re-created on every rebuild and makes a screen reader read the same outcome twice.
        Assert.DoesNotContain("setAttribute('role'", Script(), StringComparison.Ordinal);
        Assert.Contains("announce(title);", Function("loadSummary"), StringComparison.Ordinal);
    }

    [Fact]
    public void InPageLinks_NeverChangeTheUrl()
    {
        var script = Script();
        foreach (var route in new[] { "location.hash", "pushState", "replaceState", "location.href =", "location.assign", "location.replace" })
        {
            Assert.DoesNotContain(route, script, StringComparison.Ordinal);
        }

        // The delegated listener cancels the link's default before moving: the hash would reach the dashboard router.
        var listener = script.IndexOf("closest('a[href^=\"#hf-\"]')", StringComparison.Ordinal);
        Assert.True(listener >= 0, "the delegated in-page link listener is missing");
        var move = script.IndexOf("goTo(", listener, StringComparison.Ordinal);
        Assert.True(move > listener, "the in-page link listener does not call goTo");
        Assert.Contains("e.preventDefault();", script[listener..move], StringComparison.Ordinal);

        var goTo = Function("goTo");
        Assert.Contains("scrollIntoView(", goTo, StringComparison.Ordinal);
        Assert.Contains(".focus(", goTo, StringComparison.Ordinal);
    }

    [Fact]
    public void ShownVerdict_ReadsStaleOrDisabledProbesAsUnknown()
    {
        var body = Function("shown");
        Assert.StartsWith("{ if (p.stale || p.disabled) { return 'unknown'; }", body, StringComparison.Ordinal);
        // Any other status the server might send also reads as unknown, never as itself.
        Assert.Contains("VERDICTS.indexOf(p.status) >= 0 ? p.status : 'unknown'", body, StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeList_HasAHiddenHeadingAndFoldsForHealthyProbes()
    {
        var page = Page();
        Assert.Contains("<h3 id=\"hf-look-t\" class=\"hf-sr\">Needs a look</h3>", page, StringComparison.Ordinal);
        var fold = Function("fold");
        Assert.Contains("el('details'", fold, StringComparison.Ordinal);
        Assert.Contains("'summary'", fold, StringComparison.Ordinal);
        var render = Function("renderProbes");
        Assert.Contains("probes waiting for a first measure", render, StringComparison.Ordinal);
        Assert.Contains("grace after start", render, StringComparison.Ordinal);
        // The chevron turns without motion when the reader asks for less.
        Assert.Contains("@media (prefers-reduced-motion:reduce){#HealfinConfigPage *{transition:none", Style(), StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeList_NeedsALookRegionHoldsOnlyTheProbesThatNeedALook()
    {
        // The folds sit beside the region, not in it: healthy and waiting probes are not announced as needing a look.
        var page = Page();
        Assert.Contains(
            "<section id=\"hf-probes\" aria-labelledby=\"hf-look-t\">\n    <h3 id=\"hf-look-t\" class=\"hf-sr\">Needs a look</h3>\n    <ul id=\"hf-look\" class=\"hf-list\"></ul>\n  </section>\n  <div id=\"hf-folds\"></div>",
            page,
            StringComparison.Ordinal);
        // With nothing to look at, the region and its heading leave the page.
        Assert.Contains("$('hf-probes').hidden = look.childNodes.length === 0;", Function("renderProbes"), StringComparison.Ordinal);
        Assert.Contains("$('hf-probes').hidden = true;", Function("renderUnreadable"), StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeList_MarksStaleAndDisabledProbes()
    {
        var row = Function("probeRow");
        Assert.Contains("if (p.stale) { line.appendChild(el('span', 'hf-mark', 'Stale')); }", row, StringComparison.Ordinal);
        // The mark promises nothing: the sentence about the restart takes the place of Run instead.
        Assert.Contains("if (p.disabled) { line.appendChild(el('span', 'hf-mark', 'Disabled')); }", row, StringComparison.Ordinal);
        Assert.DoesNotContain("Disabled until restart", Page(), StringComparison.Ordinal);
        Assert.Contains("row.tabIndex = -1;", row, StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeList_OffersNoRunWhileStarting()
    {
        // The server refuses every measure until Jellyfin is stable: neither the waiting fold nor an off probe left
        // in sight may offer Run.
        Assert.Contains("probes.forEach(function (p) { list.appendChild(probeRow(p, kind === 'starting')); });", Function("fold"), StringComparison.Ordinal);
        Assert.Contains("look.appendChild(probeRow(p, starting));", Function("renderProbes"), StringComparison.Ordinal);
        Assert.Contains("if (!noRun) {", Function("probeRow"), StringComparison.Ordinal);
    }

    [Fact]
    public void Fold_SummaryKeepsItsWordsApartForScreenReaders()
    {
        // Margins and flex gaps separate the parts on screen only: a screen reader joins them without a text space.
        var fold = Function("fold");
        Assert.Contains(
            "text.appendChild(el('b', null, label)); text.appendChild(document.createTextNode(' ')); text.appendChild(el('span', 'hf-fold-n',",
            fold,
            StringComparison.Ordinal);
        Assert.Contains("summary.appendChild(document.createTextNode(' ')); var right = el2(summary, 'span', 'hf-fold-r');", fold, StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeList_SortsWorstFirstThenByName()
    {
        Assert.Contains("return rank(a) - rank(b) || (a.id < b.id ? -1 : a.id > b.id ? 1 : 0);", Function("renderProbes"), StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeList_FoldsOnlyFreshOkProbes()
    {
        // The fold reads "N probes ok": only what shows ok may go there. While starting, everything but off waits.
        Assert.Contains("var folded = probes.filter(function (p) { return starting ? shown(p) !== 'off' : !needsLook(p); });", Function("renderProbes"), StringComparison.Ordinal);
        Assert.Equal("{ return shown(p) !== 'ok'; }", Function("needsLook"));
    }

    [Fact]
    public void Age_ReadsAsTimeAgo()
    {
        Assert.Contains("var rel = s < 60 ? 'just now' : short(s) + ' ago';", Function("relTime"), StringComparison.Ordinal);
        Assert.Contains("return 'Measured ' + (lo === hi ? hi : lo + ' to ' + hi) + ' ago';", Function("ageSpan"), StringComparison.Ordinal);
        Assert.Equal(
            "{ return s < 60 ? '<1m' : s < 3600 ? Math.floor(s / 60) + 'm' : s < 86400 ? Math.floor(s / 3600) + 'h' : Math.floor(s / 86400) + 'd'; }",
            Function("short"));
        Assert.Equal("{ return Math.max(0, (Date.now() - date.getTime()) / 1000); }", Function("secondsSince"));
    }

    [Fact]
    public void ProbeList_SplitsOnlyChecklistReasons()
    {
        Assert.Contains("return p.id === 'checklist' ? reason.split('; ') : [reason];", Function("reasonLines"), StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeList_ReplacesTheOldTable()
    {
        var page = Page();
        Assert.DoesNotContain("hf-table", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<table", page, StringComparison.Ordinal);
    }
    [Fact]
    public void Run_ExplainsEachRefusalInPlainWords()
    {
        var page = Page();
        foreach (var text in new[]
        {
            "Not run: Jellyfin is still starting. Run works once startup completes.",
            "Not run: another measure is running. Try again in a few minutes.",
            "Not run: the server is not idle (playback, scan or task). Heavy probes wait for idle.",
            "Not run: this probe is disabled until Jellyfin restarts.",
            "Not run (",
            "Running…",
            "Disabled until Jellyfin restarts.",
        })
        {
            Assert.Contains(text, page, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Dashboard.alert", Function("runProbe"), StringComparison.Ordinal);
    }

    [Fact]
    public void Run_IgnoresASecondActivationWhileItsMeasureRuns()
    {
        Assert.StartsWith("{ if (pending[id]) { return; } pending[id] = true;", Function("runProbe"), StringComparison.Ordinal);
    }

    [Fact]
    public void Run_GivesWayToASentenceOnADisabledProbe()
    {
        Assert.StartsWith(
            "{ if (p.disabled) { return el('p', 'hf-off-run', 'Disabled until Jellyfin restarts.'); }",
            Function("runButton"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Run_ShowsAnUnknownRefusalWithTheBodyReceived()
    {
        Assert.EndsWith(
            "return 'Not run (' + httpText(status) + ')' + (body ? ': ' + body.slice(0, 300) : ''); }",
            Function("refusal"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Run_NamesItsProbeAfterItsVisibleWord()
    {
        var label = Function("runLabel");
        var word = label.IndexOf("button.appendChild(document.createTextNode(pending[id] ? 'Running…' : 'Run'));", StringComparison.Ordinal);
        var probe = label.IndexOf("button.appendChild(el('span', 'hf-sr', ' ' + id));", StringComparison.Ordinal);
        Assert.True(word >= 0, "the visible word is missing");
        Assert.True(probe > word, "the probe name must follow the visible word");
    }

    [Fact]
    public void Run_StaysFocusableWhileItsMeasureRuns()
    {
        var label = Function("runLabel");
        Assert.Contains("if (pending[id]) { button.setAttribute('aria-disabled', 'true');", label, StringComparison.Ordinal);
        Assert.DoesNotContain(".disabled =", label, StringComparison.Ordinal);
        Assert.DoesNotContain("setAttribute('disabled'", label, StringComparison.Ordinal);
    }

    [Fact]
    public void RunRefusal_IsAnnouncedWithoutTheRawBody()
    {
        // The note keeps up to 300 characters of the body; the live region says only "Not run (HTTP n)".
        Assert.Contains("var said = why ? why.replace(/^(Not run \\(HTTP \\d+\\)): [\\s\\S]*$/, '$1') : id + ' measured.';", Function("runProbe"), StringComparison.Ordinal);
    }

    [Fact]
    public void Run_ReadsADisabledProbeFromTheRefusalBody()
    {
        Assert.Contains(
            "if (value && typeof value === 'object' && value.disabled === true) { return 'Not run: this probe is disabled until Jellyfin restarts.'; }",
            Function("refusal"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeList_KeepsFocusOnTheSameElementAcrossARerender()
    {
        var render = Function("refreshProbes");
        Assert.StartsWith("{ var had = document.activeElement;", render, StringComparison.Ordinal);
        Assert.Contains("if (keep) { focusOn(keep); }", render, StringComparison.Ordinal);
    }

    [Fact]
    public void Rerender_KeepsFocusOnAFoldOrAHeaderLink()
    {
        // The fold summary and the header links are rebuilt by every summary load: without a stable id, a keyboard
        // user on them lands on the page body when a measure ends.
        Assert.Contains("summary.id = 'hf-fold-' + kind;", Function("fold"), StringComparison.Ordinal);
        Assert.Contains("a.id = 'hf-ann-' + encodeURIComponent(p.id);", Function("names"), StringComparison.Ordinal);
        var render = Function("refreshProbes");
        Assert.Contains("/^hf-(run|p|fold|ann)-/.test(had.id)", render, StringComparison.Ordinal);
        // The header is rebuilt between the capture and the restore, so its links are covered too.
        Assert.Contains("var title = renderHeader(s); renderProbes(s); if (keep) { focusOn(keep); } return title; }", render, StringComparison.Ordinal);
        Assert.Contains("var title = refreshProbes(s);", Function("loadSummary"), StringComparison.Ordinal);
        // Focus kept on a closed fold's summary leaves the fold closed.
        Assert.Contains("var box = target.tagName === 'SUMMARY' ? null : target.closest('details');", Function("focusOn"), StringComparison.Ordinal);
    }

    [Fact]
    public void HiddenSection_HandsFocusToItsRetry()
    {
        // Focus inside what a render removes or hides drops to the page body; it goes to the Retry that replaces it.
        Assert.Equal(
            "{ return !!node && node !== document.body && (!node.isConnected || !!node.closest('[hidden]')); }",
            Function("gone"));
        var summary = Function("loadSummary");
        Assert.Contains("var had = document.activeElement; var title = renderUnreadable(r && r.status); if (gone(had)) { $('hf-refresh').focus(); } return title;", summary, StringComparison.Ordinal);
        var policy = Function("renderPolicyUnreadable");
        Assert.EndsWith("$('hf-pol-unread').hidden = false; if (gone(had)) { $('hf-pol-retry').focus(); } }", policy, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_GivesFocusBackOnlyWhenItWasLost()
    {
        var run = Function("runProbe");
        Assert.Contains("var lost = !document.activeElement || document.activeElement === document.body;", run, StringComparison.Ordinal);
        Assert.Contains("if (lost) { focusOn('hf-run-' + encodeURIComponent(id)); }", run, StringComparison.Ordinal);
        Assert.DoesNotContain("focusRun", Page(), StringComparison.Ordinal);
    }

    [Fact]
    public void Run_AnnouncesItsOutcomeAndANewTitleTogether()
    {
        Assert.Contains("if (lead) { announce(changed ? lead + ' ' + title : lead); } else if (changed) { announce(title); }", Function("loadSummary"), StringComparison.Ordinal);
        var run = Function("runProbe");
        Assert.Contains("return loadSummary(false, said)", run, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(run, @"announce\("));
    }

    [Fact]
    public void PolicyIndex_ListsTheFiveSections()
    {
        var page = Page();
        foreach (var text in new[] { "Policy sections", "Schedule", "Files on disk and database", "Images", "Watched state", "After-upgrade checklist", "No probe" })
        {
            Assert.Contains(text, page, StringComparison.Ordinal);
        }

        foreach (var id in new[] { "schedule", "reconcile", "images", "watched", "checklist" })
        {
            Assert.Contains("id=\"hf-sec-" + id + "\"", page, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Images and watched state", page, StringComparison.Ordinal);
        var index = Function("renderIndex");
        Assert.Contains("'#' + target", index, StringComparison.Ordinal);
        Assert.Contains("sectionState(s, row[2])", index, StringComparison.Ordinal);
        Assert.Contains("'No probe'", index, StringComparison.Ordinal);
        Assert.Contains("tag(p ? shown(p) : 'unknown', false)", Function("sectionState"), StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeRows_LinkToThePolicyThatGovernsThem()
    {
        var line = Function("thresholdLine");
        foreach (var text in new[] { "Edit policy", "Policy: warn from", "blocks a restart", "is on", "all 5 checklist controls are off" })
        {
            Assert.Contains(text, line, StringComparison.Ordinal);
        }

        // Nothing is said for a healthy probe, nor before the policy is read.
        Assert.Contains("if (!c || shown(p) === 'ok' || !SECTIONS[p.id]) { return null; }", line, StringComparison.Ordinal);
        Assert.Contains("el('span', 'hf-sr', ' for ' + p.id)", line, StringComparison.Ordinal);
        Assert.Contains("thresholdLine(p, page.config)", Function("probeRow"), StringComparison.Ordinal);
        Assert.Contains("renderIndex(c, page.summary)", Function("renderPolicy"), StringComparison.Ordinal);
        Assert.Contains("renderSectionVerdicts(s)", Function("loadSummary"), StringComparison.Ordinal);
    }

    [Fact]
    public void PolicyLinks_PointAtElementsTheInPageListenerHandles()
    {
        // A target outside "#hf-" escapes the listener and the hash reaches the dashboard router; a target with no
        // element leaves goTo with nothing to move to.
        var page = Page();
        var script = Script();
        Assert.Contains("closest('a[href^=\"#hf-\"]')", script, StringComparison.Ordinal);
        var literal = Regex.Match(script, @"var SECTIONS = \{(?<pairs>[^}]*)\};");
        Assert.True(literal.Success, "SECTIONS is missing");
        var sections = Regex.Matches(literal.Groups["pairs"].Value, @"(?<id>\w+): '(?<target>[^']*)'")
            .ToDictionary(m => m.Groups["id"].Value, m => m.Groups["target"].Value);
        Assert.Equal(
            new Dictionary<string, string>
            {
                // busy has no section of its own: its link lands on the WAL field it is judged by.
                ["busy"] = "hf-WalNoGoMegabytes",
                ["reconcile"] = "hf-sec-reconcile",
                ["images"] = "hf-sec-images",
                ["watched"] = "hf-sec-watched",
                ["checklist"] = "hf-sec-checklist",
            },
            sections);
        Assert.All(sections.Values, t => Assert.Contains("id=\"" + t + "\"", page, StringComparison.Ordinal));
        Assert.Contains("a.setAttribute('href', '#' + SECTIONS[p.id]);", Function("thresholdLine"), StringComparison.Ordinal);

        var index = Function("renderIndex");
        Assert.Contains("var target = 'hf-sec-' + row[0];", index, StringComparison.Ordinal);
        Assert.Contains("a.setAttribute('href', '#' + target);", index, StringComparison.Ordinal);
        var rows = Regex.Matches(index, @"\['(?<id>\w+)', '").Select(m => m.Groups["id"].Value).ToList();
        Assert.Equal(new[] { "schedule", "reconcile", "images", "watched", "checklist" }, rows);
        Assert.All(rows, id => Assert.Contains("<fieldset id=\"hf-sec-" + id + "\">", page, StringComparison.Ordinal));
    }

    [Fact]
    public void PolicyVerdicts_FollowTheSummaryAndClearWhenItIsUnreadable()
    {
        // Left as they were, the legends and the index would keep their last ok while the header says unreadable.
        var load = Function("loadSummary");
        var split = load.IndexOf("}, function (r) {", StringComparison.Ordinal);
        Assert.True(split > 0, "the failure handler of loadSummary is missing");
        var read = load[..split];
        var unreadable = load[split..load.IndexOf("}).then(function (title)", split, StringComparison.Ordinal)];
        Assert.Contains("renderSectionVerdicts(s);", read, StringComparison.Ordinal);
        Assert.Contains("renderIndex(page.config, s);", read, StringComparison.Ordinal);
        Assert.Contains("renderSectionVerdicts(null);", unreadable, StringComparison.Ordinal);
        Assert.Contains("renderIndex(page.config, null);", unreadable, StringComparison.Ordinal);
        // With no summary, a section shows no verdict at all rather than a stale one.
        Assert.Contains("if (!s) { return box; }", Function("sectionState"), StringComparison.Ordinal);
    }

    [Fact]
    public void InPageLinkTargets_LandBelowTheDashboardHeader()
    {
        // goTo scrolls a target to the top of the view, where the dashboard's fixed bar sits: without a margin the
        // focused field or legend ends up under it.
        var css = Regex.Replace(Style(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var scrolled = Regex.Matches(css, @"(?<selectors>[^{}]*)\{[^}]*scroll-margin-top:\s*[1-9][^}]*\}")
            .SelectMany(m => m.Groups["selectors"].Value.Split(',').Select(s => s.Trim()))
            .ToList();
        foreach (var target in new[] { "fieldset", "input", ".hf-row" })
        {
            Assert.Contains("#HealfinConfigPage " + target, scrolled);
        }
    }

    [Fact]
    public void SavedPolicy_RedrawsTheIndexAndThresholdLines()
    {
        // Without a redraw, the index and the lines under the probes keep quoting the thresholds just replaced.
        // A saved policy is read back from the server, never taken from the form, and a refused one redraws nothing.
        var submit = Function("save");
        var saved = submit.IndexOf("}).then(function (r) {", StringComparison.Ordinal);
        var refused = submit.IndexOf("}, function (r) {", saved, StringComparison.Ordinal);
        Assert.True(saved > 0 && refused > saved, "the save handlers are missing");
        Assert.Contains("return loadPolicy();", submit[saved..refused], StringComparison.Ordinal);
        Assert.DoesNotContain("loadPolicy(", submit[refused..], StringComparison.Ordinal);
        Assert.Contains("getPluginConfiguration(PLUGIN).then(renderPolicy,", Function("loadPolicy"), StringComparison.Ordinal);
        // renderPolicy is the one place that keeps page.config and redraws the index and the probe rows.
        var policy = Function("renderPolicy");
        Assert.StartsWith("{ page.config = c;", policy, StringComparison.Ordinal);
        Assert.Contains("refreshProbes(page.summary);", policy, StringComparison.Ordinal);
        Assert.Contains("renderIndex(c, page.summary);", policy, StringComparison.Ordinal);
    }

    private static string[] Fields(string code) =>
        Regex.Matches(code, @"\bc\.(\w+)").Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void GovernedSections_FollowTheValidatedMockup()
    {
        // Each governed legend says which probe judges it.
        var page = Page();
        foreach (var id in new[] { "reconcile", "images", "watched", "checklist" })
        {
            Assert.Contains("<p class=\"fieldDescription\">Judged by the " + id + " probe.", page, StringComparison.Ordinal);
        }

        // The checklist line names the controls behind the finding, not every control on.
        var line = Function("thresholdLine");
        Assert.Contains("var named = reasonLines(p).map(function (l) { return l.split(':')[0]; });", line, StringComparison.Ordinal);
        Assert.Contains("var on = controlsOn(c, named);", line, StringComparison.Ordinal);
        Assert.Contains("(!named || named.indexOf(k) >= 0)", Function("controlsOn"), StringComparison.Ordinal);
        Assert.Contains("if (on.length === 0) { on = controlsOn(c); }", line, StringComparison.Ordinal);

        // Header names are read as a list, not run together.
        Assert.Contains("if (i > 0) { g.appendChild(el('span', 'hf-ann-c', ',')); }", Function("names"), StringComparison.Ordinal);
        Assert.Matches(@"#HealfinConfigPage \.hf-ann-c\{[^}]*margin:0 10px 0 -10px", Style());
    }

    [Fact]
    public void ThresholdLines_QuoteTheFieldsOfTheirOwnProbe()
    {
        // A line that quoted another section's value would state a threshold the probe is not judged by.
        var expected = new Dictionary<string, string[]>
        {
            ["images"] = ["ImagesFailLost", "ImagesFailPoints", "ImagesWarnLost"],
            ["reconcile"] = ["ReconcileFailCount", "ReconcileFailPercent", "ReconcileWarnCount"],
            ["watched"] = ["WatchedFailLost", "WatchedFailPercent", "WatchedWarnLost"],
            ["busy"] = ["WalNoGoMegabytes"],
        };
        var branches = Regex.Matches(Function("thresholdLine"), @"p\.id === '(?<id>\w+)'\) \{ (?<body>[^{}]*) \}")
            .ToDictionary(m => m.Groups["id"].Value, m => m.Groups["body"].Value);
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), branches.Keys.Order(StringComparer.Ordinal));
        foreach (var (id, fields) in expected)
        {
            Assert.Equal(fields, Fields(branches[id]));
        }
    }

    [Fact]
    public void PolicyIndex_QuotesTheFieldsOfEachSection()
    {
        var expected = new Dictionary<string, string[]>
        {
            ["schedule"] = ["GraceSeconds", "LossWindowDays", "WindowEndHour", "WindowStartHour"],
            ["reconcile"] = ["ReconcileFailCount", "ReconcileFailPercent", "ReconcileIgnore", "ReconcileWarnCount"],
            ["images"] = ["ImagesFailLost", "ImagesFailPoints", "ImagesWarnLost"],
            ["watched"] = ["WatchedFailLost", "WatchedFailPercent", "WatchedWarnLost"],
            ["checklist"] = ["ExpectedSettings"],
        };
        // One row per section: ['id', 'Label', probe or null, values], up to the next row or the end of the list.
        var rows = Regex.Matches(Function("renderIndex"), @"\['(?<id>\w+)', '[^']*', (?:'\w+'|null), (?<values>.*?)\](?=, \['| \]\.forEach)")
            .ToDictionary(m => m.Groups["id"].Value, m => m.Groups["values"].Value);
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), rows.Keys.Order(StringComparer.Ordinal));
        foreach (var (id, fields) in expected)
        {
            Assert.Equal(fields, Fields(rows[id]));
        }
    }

    [Fact]
    public void Policy_NeverSendsAnUnreadOrInvalidForm()
    {
        var page = Page();
        Assert.Contains("<form id=\"hf-form\" novalidate>", page);
        Assert.Contains("Policy unreadable", page);
        Assert.Contains("Policy not saved", page);
        Assert.Contains("aria-invalid", page);
        Assert.Contains("must be at least", page);
        var save = Function("save");
        Assert.Contains("if (!page.config) { return; }", save);
        Assert.Contains("if (errors.length > 0) { renderErrors(errors); return; }", save);
    }

    [Fact]
    public void PolicyCheck_KeepsEachFieldInItsBoundsAndFailFromAtLeastWarnFrom()
    {
        // A flipped comparison would refuse every ordinary policy (Warn 1, Fail 100) and let an inverted one through.
        var check = Function("validate");
        Assert.Contains("if (input.validity && input.validity.badInput) { text = labelOf(input.id) + ' must be a number.'; } else if (raw === '') { text = labelOf(input.id) + ' is required.'; }", check, StringComparison.Ordinal);
        Assert.Contains("errors.sort(function (a, b) { return $(a.id).compareDocumentPosition($(b.id)) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1; });", check, StringComparison.Ordinal);
        Assert.Contains("else if (!isFinite(n)) { text = labelOf(input.id) + ' must be a number.'; }", check, StringComparison.Ordinal);
        Assert.Contains(
            "else if (!input.hasAttribute('step') && Math.floor(n) !== n) { text = labelOf(input.id) + ' must be a whole number.'; }",
            check,
            StringComparison.Ordinal);
        Assert.Contains("else if (min !== null && n < Number(min)) { text = labelOf(input.id) + ' must be at least ' + min + '.'; }", check, StringComparison.Ordinal);
        Assert.Contains("else if (max !== null && n > Number(max)) { text = labelOf(input.id) + ' must be at most ' + max + '.'; }", check, StringComparison.Ordinal);
        Assert.Contains(
            "[['ReconcileWarnCount', 'ReconcileFailCount'], ['ImagesWarnLost', 'ImagesFailLost'], ['WatchedWarnLost', 'WatchedFailLost']].forEach(",
            check,
            StringComparison.Ordinal);
        Assert.Contains("if (bad[pair[0]] || bad[pair[1]]) { return; }", check, StringComparison.Ordinal);
        Assert.Contains(
            "if (Number($('hf-' + pair[1]).value) < Number($('hf-' + pair[0]).value)) { errors.push({ id: 'hf-' + pair[1], text: labelOf('hf-' + pair[1]) + ' must be at least ' + labelOf('hf-' + pair[0]) + '.' }); }",
            check,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PolicyErrors_TieEachSentenceToItsFieldAndTakeFocus()
    {
        var errors = Function("renderErrors");
        Assert.Contains("input.removeAttribute('aria-invalid'); input.removeAttribute('aria-describedby');", errors, StringComparison.Ordinal);
        Assert.Contains("line.id = err.id + '-e';", errors, StringComparison.Ordinal);
        Assert.Contains("input.setAttribute('aria-invalid', 'true'); input.setAttribute('aria-describedby', line.id);", errors, StringComparison.Ordinal);
        Assert.EndsWith("errorSummary(errors); }", errors, StringComparison.Ordinal);
        var summary = Function("errorSummary");
        Assert.Contains("box.hidden = items.length === 0;", summary, StringComparison.Ordinal);
        Assert.EndsWith("box.focus(); }", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void UnreadablePolicy_HidesTheFormAndSaysWhy()
    {
        // A form left on screen with no policy behind it would offer blanks to save over the real one.
        var unread = Function("renderPolicyUnreadable");
        Assert.StartsWith("{ page.config = null; var had = document.activeElement; renderErrors([]); $('hf-form').hidden = true;", unread, StringComparison.Ordinal);
        Assert.Contains("$('hf-pol-why').textContent = 'Healfin could not read its policy (", unread, StringComparison.Ordinal);
        Assert.Contains("$('hf-pol-unread').hidden = false;", unread, StringComparison.Ordinal);
        Assert.Contains("function (r) { renderPolicyUnreadable(r && r.status); }", Function("loadPolicy"), StringComparison.Ordinal);
        // A policy read again puts the form back and clears the faults of the last attempt.
        Assert.StartsWith(
            "{ page.config = c; $('hf-pol-unread').hidden = true; $('hf-form').hidden = false; renderErrors([]);",
            Function("renderPolicy"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void PolicyRetry_LeavesFocusOnThePolicyHeadingOnceRead()
    {
        // Retry sits in the block a successful read hides: without a new target, focus drops to the top of the page.
        Assert.Contains("<h3 id=\"hf-pol-t\" tabindex=\"-1\"", Page(), StringComparison.Ordinal);
        Assert.Equal("{ return loadPolicy().then(function () { if (page.config) { $('hf-pol-t').focus(); } }); }", Function("retryPolicy"));
        Assert.Contains("$('hf-pol-retry').addEventListener('click', retryPolicy);", Script(), StringComparison.Ordinal);
        Assert.Contains("#HealfinConfigPage #hf-pol-t:focus-visible{outline:2px solid currentColor", Style(), StringComparison.Ordinal);
    }

    [Fact]
    public void Policy_ChecklistControlsAreSwitches()
    {
        var page = Page();
        Assert.Contains("emby-checkbox", page);
        foreach (var key in new[] { "plugins", "gpu", "defaultVersion", "clientAddress", "expectedSettings" })
        {
            Assert.Contains(key + ":", page);
        }
    }

    [Fact]
    public void Save_TextIsBlackOnTheNativeColor()
    {
        Assert.Matches(@"#HealfinConfigPage \.button-submit\{[^}]*color:#000", Style());
    }

    [Fact]
    public void PolicyFields_AreAtLeast44PixelsTall()
    {
        // The native emby-input renders 39 px tall, under the 44 px target every Healfin control keeps.
        Assert.Matches(@"#HealfinConfigPage input\[is=""emby-input""\]\{[^}]*min-height:44px", Style());
    }

    [Fact]
    public void BannerButtons_SitOnTheBannerColor()
    {
        // A transparent button lets contrast checkers pair its white text with the page behind the banner; an opaque
        // fill in the banner's own color makes the measured pair the one on screen.
        var css = Style();
        Assert.Matches(@"#HealfinConfigPage \.hf-band-fail \.hf-btn\{[^}]*background:#c62828", css);
        Assert.Matches(@"#HealfinConfigPage \.hf-band-warn \.hf-btn\{[^}]*background:#f0ad4e", css);
    }

    [Fact]
    public void Run_RemovesTheNoteAlreadyShownInTheRow()
    {
        // A retried Run must not leave the last refusal on screen next to the new measure.
        var run = Function("runProbe");
        var removed = run.IndexOf("var shown = row && row.querySelector('.hf-note'); if (shown) { shown.parentNode.removeChild(shown); }", StringComparison.Ordinal);
        Assert.True(removed >= 0, "runProbe must remove the note shown in the row");
        Assert.True(removed < run.IndexOf("if (HEAVY.indexOf(id) >= 0)", StringComparison.Ordinal), "the old note goes before a new one is added");
    }

    [Fact]
    public void Page_NeverOpensADialog()
    {
        var script = Script();
        Assert.DoesNotContain("Dashboard.alert", script);
        Assert.DoesNotContain("alert(", script);
        Assert.DoesNotContain("confirm(", script);
    }

    [Fact]
    public void Page_FormatsEveryPolicyNumber_AndCountsEveryFailValue()
    {
        // num() is the one door for a number: thousands separators, no float noise such as 0.30000000000000004.
        Assert.Contains("toLocaleString", Function("num"), StringComparison.Ordinal);
        Assert.Contains("num(n)", Function("count"), StringComparison.Ordinal);

        // No policy value reaches the text raw, and a fail value gets its plural like a warn value.
        foreach (var name in new[] { "thresholdLine", "renderIndex" })
        {
            var body = Function(name);
            Assert.DoesNotMatch(@"\+ c\.\w+ \+", body);
            Assert.DoesNotMatch(@"\+ c\.\w+;", body);
        }

        var line = Function("thresholdLine");
        Assert.Contains("count(c.ImagesFailLost, 'lost image', 'lost images')", line, StringComparison.Ordinal);
        Assert.Contains("count(c.ReconcileFailCount, 'file', 'files')", line, StringComparison.Ordinal);
        Assert.Contains("count(c.WatchedFailLost, 'couple', 'couples')", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Page_SaysNoResponse_WhenARequestGotNoStatus()
    {
        var http = Function("httpText");
        Assert.Contains("'HTTP ' + status", http, StringComparison.Ordinal);
        Assert.Contains("'no response'", http, StringComparison.Ordinal);

        // Every path that names a failed request goes through httpText: none prints HTTP 0.
        Assert.DoesNotContain("|| 0)", Script(), StringComparison.Ordinal);
        foreach (var name in new[] { "renderUnreadable", "refusal", "renderPolicyUnreadable", "save" })
        {
            var body = Function(name);
            Assert.Contains("httpText(", body, StringComparison.Ordinal);
            Assert.DoesNotContain("'HTTP '", body, StringComparison.Ordinal);
        }
    }
}
