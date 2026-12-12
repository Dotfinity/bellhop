// Writes a Markdown summary of the last SonarQube analysis of the bellhop project, for eng/sonar.sh.
// Usage: SONAR_HOST_URL=... SONAR_TOKEN=... dotnet run eng/sonar-report.cs -- <output.md>
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

// A file-based app is one script: its top-level program can't take a type's file name.
#pragma warning disable MA0048

const string Project = "bellhop";
const int MaxIssues = 10_000; // SonarQube's issue search returns no more than this.

if (args.Length != 1)
{
    Console.Error.WriteLine("usage: dotnet run eng/sonar-report.cs -- <output.md>");
    return 2;
}

var host = Environment.GetEnvironmentVariable("SONAR_HOST_URL") ?? "http://localhost:12900";
var token = Environment.GetEnvironmentVariable("SONAR_TOKEN");
if (string.IsNullOrEmpty(token))
{
    Console.Error.WriteLine("SONAR_TOKEN is not set");
    return 2;
}

using var http = new HttpClient { BaseAddress = new Uri(host), Timeout = TimeSpan.FromSeconds(60) };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

var md = new StringBuilder();
var inv = CultureInfo.InvariantCulture;

var gate = await GetAsync($"api/qualitygates/project_status?projectKey={Project}");
var gateStatus = gate.GetProperty("projectStatus").GetProperty("status").GetString();
md.AppendLine("# SonarQube report: Bellhop").AppendLine();
md.AppendLine(inv, $"Generated {DateTimeOffset.Now:yyyy-MM-dd HH:mm} from {host}/dashboard?id={Project}").AppendLine();
md.AppendLine(inv, $"**Quality gate: {gateStatus}**").AppendLine();
foreach (var condition in gate.GetProperty("projectStatus").GetProperty("conditions").EnumerateArray())
{
    if (!string.Equals(condition.GetProperty("status").GetString(), "OK", StringComparison.Ordinal))
    {
        md.AppendLine(inv, $"- {condition.GetProperty("metricKey").GetString()}: {Text(condition, "actualValue")} (threshold {Text(condition, "errorThreshold")})");
    }
}

// Which metrics exist depends on the server's version and mode (standard or multi-quality), so ask for the ones it has.
var known = new HashSet<string>(StringComparer.Ordinal);
foreach (var metric in (await GetAsync("api/metrics/search?ps=500")).GetProperty("metrics").EnumerateArray())
{
    known.Add(metric.GetProperty("key").GetString()!);
}

string[] wanted =
[
    "ncloc", "coverage", "line_coverage", "branch_coverage", "uncovered_lines", "duplicated_lines_density",
    "software_quality_reliability_issues", "software_quality_security_issues", "software_quality_maintainability_issues",
    "software_quality_reliability_rating", "software_quality_security_rating", "software_quality_maintainability_rating",
    "bugs", "vulnerabilities", "code_smells", "reliability_rating", "security_rating", "sqale_rating",
    "security_hotspots", "security_review_rating", "sqale_index", "cognitive_complexity",
];
var metricKeys = string.Join(',', wanted.Where(known.Contains));
var measures = (await GetAsync($"api/measures/component?component={Project}&metricKeys={metricKeys}"))
    .GetProperty("component").GetProperty("measures").EnumerateArray()
    .ToDictionary(m => m.GetProperty("metric").GetString()!, m => Text(m, "value"), StringComparer.Ordinal);

md.AppendLine().AppendLine("## Measures").AppendLine();
md.AppendLine("| Metric | Value |").AppendLine("|---|---|");
foreach (var key in wanted.Where(measures.ContainsKey))
{
    var value = measures[key];
    if (key.EndsWith("_rating", StringComparison.Ordinal) && double.TryParse(value, inv, out var rating))
    {
        value = ((char)('A' + (int)rating - 1)).ToString();
    }
    else if (string.Equals(key, "sqale_index", StringComparison.Ordinal) && int.TryParse(value, inv, out var minutes))
    {
        value = $"{minutes / 60 / 8} days ({minutes / 60} h)";
    }
    else if (key is "coverage" or "line_coverage" or "branch_coverage" or "duplicated_lines_density")
    {
        value += " %";
    }

    md.AppendLine(inv, $"| {key} | {value} |");
}

var (issues, rules, total) = await AllIssuesAsync();
md.AppendLine().AppendLine(inv, $"## Open issues: {total}").AppendLine();
if (total > issues.Count)
{
    md.AppendLine(inv, $"SonarQube returns at most {MaxIssues:N0} issues, so the counts below cover the first {issues.Count:N0}.").AppendLine();
}

Table("By software quality and severity", "Quality / severity",
    issues.SelectMany(i => i.Impacts).GroupBy(x => x).Select(g => (g.Key, g.Count())));
Table("By type and severity (standard mode)", "Type / severity",
    issues.GroupBy(i => $"{i.Type} / {i.Severity}").Select(g => (g.Key, g.Count())));
// external_roslyn issues are the build's own analyzers at levels the build doesn't fail on, mostly IDE hints; SonarQube's
// rules are listed apart so they aren't buried under them.
Table("Top 15 SonarQube rules", "Rule",
    issues.Where(i => !i.Rule.StartsWith("external_", StringComparison.Ordinal))
        .GroupBy(i => i.Rule).Select(g => ($"`{g.Key}` {rules.GetValueOrDefault(g.Key, "")}", g.Count())), 15);
Table("Top 15 rules of the build's own analyzers (not failing the build)", "Rule",
    issues.Where(i => i.Rule.StartsWith("external_", StringComparison.Ordinal))
        .GroupBy(i => i.Rule).Select(g => ($"`{g.Key}` {rules.GetValueOrDefault(g.Key, "")}", g.Count())), 15);
Table("Top 15 files", "File", issues.GroupBy(i => i.File).Select(g => (g.Key, g.Count())), 15);
Table("By project", "Project", issues.GroupBy(i => ProjectOf(i.File)).Select(g => (g.Key, g.Count())));

var serious = issues
    .Where(i => i.Impacts.Exists(x => x.StartsWith("RELIABILITY", StringComparison.Ordinal) || x.StartsWith("SECURITY", StringComparison.Ordinal))
        || i.Type is "BUG" or "VULNERABILITY")
    .OrderBy(i => SeverityOrder(i.Severity)).ThenBy(i => i.File, StringComparer.Ordinal).ThenBy(i => i.Line)
    .ToList();
md.AppendLine().AppendLine(inv, $"## Reliability and security issues: {serious.Count}").AppendLine();
if (serious.Count > 0)
{
    md.AppendLine("| Severity | Location | Rule | Message |").AppendLine("|---|---|---|---|");
    foreach (var issue in serious.Take(500))
    {
        md.AppendLine(inv, $"| {issue.Severity} | {issue.File}:{issue.Line} | `{issue.Rule}` | {Cell(issue.Message)} |");
    }

    if (serious.Count > 500)
    {
        md.AppendLine().AppendLine(inv, $"The first 500 of {serious.Count} are listed; the rest are in the UI.");
    }
}

var hotspots = (await GetAsync($"api/hotspots/search?project={Project}&status=TO_REVIEW&ps=500")).GetProperty("hotspots");
md.AppendLine().AppendLine(inv, $"## Security hotspots to review: {hotspots.GetArrayLength()}").AppendLine();
if (hotspots.GetArrayLength() > 0)
{
    md.AppendLine("| Probability | Location | Category | Message |").AppendLine("|---|---|---|---|");
    foreach (var hotspot in hotspots.EnumerateArray())
    {
        md.AppendLine(inv, $"| {Text(hotspot, "vulnerabilityProbability")} | {RelativePath(Text(hotspot, "component"))}:{Text(hotspot, "line")} | {Text(hotspot, "securityCategory")} | {Cell(Text(hotspot, "message"))} |");
    }
}

md.AppendLine().AppendLine("## Coverage by project").AppendLine();
md.AppendLine("| Project | Lines of code | Coverage | Uncovered lines |").AppendLine("|---|---:|---:|---:|");
foreach (var dir in await TreeAsync("DIR"))
{
    if (dir.Path.StartsWith("src/", StringComparison.Ordinal) && dir.Path.Count(c => c == '/') == 1 && dir.Measures.ContainsKey("ncloc"))
    {
        md.AppendLine(inv, $"| {dir.Path} | {dir.Measures.GetValueOrDefault("ncloc", "")} | {dir.Measures.GetValueOrDefault("coverage", "")} % | {dir.Measures.GetValueOrDefault("uncovered_lines", "")} |");
    }
}

md.AppendLine().AppendLine("## Least covered source files (50 or more lines of code)").AppendLine();
md.AppendLine("| File | Lines of code | Coverage | Uncovered lines |").AppendLine("|---|---:|---:|---:|");
var files = (await TreeAsync("FIL"))
    .Where(f => f.Path.StartsWith("src/", StringComparison.Ordinal) && f.Path.EndsWith(".cs", StringComparison.Ordinal)
        && int.TryParse(f.Measures.GetValueOrDefault("ncloc", ""), inv, out var lines) && lines >= 50)
    .OrderByDescending(f => int.TryParse(f.Measures.GetValueOrDefault("uncovered_lines", ""), inv, out var u) ? u : 0)
    .Take(20);
foreach (var file in files)
{
    md.AppendLine(inv, $"| {file.Path} | {file.Measures.GetValueOrDefault("ncloc", "")} | {file.Measures.GetValueOrDefault("coverage", "")} % | {file.Measures.GetValueOrDefault("uncovered_lines", "")} |");
}

await File.WriteAllTextAsync(args[0], md.ToString());
Console.WriteLine($"Wrote {args[0]}: quality gate {gateStatus}, {total} open issues, {hotspots.GetArrayLength()} hotspots to review");
return 0;

async Task<JsonElement> GetAsync(string path)
{
    using var response = await http.GetAsync(new Uri(path, UriKind.Relative));
    var body = await response.Content.ReadAsStringAsync();
    if (!response.IsSuccessStatusCode)
    {
        throw new HttpRequestException($"GET {path} returned {(int)response.StatusCode}: {body}");
    }

    return JsonDocument.Parse(body).RootElement.Clone();
}

async Task<(List<(string Rule, string Type, string Severity, string File, string Line, string Message, List<string> Impacts)> Issues, Dictionary<string, string> Rules, int Total)> AllIssuesAsync()
{
    var all = new List<(string Rule, string Type, string Severity, string File, string Line, string Message, List<string> Impacts)>();
    var names = new Dictionary<string, string>(StringComparer.Ordinal);
    var count = 0;
    for (var page = 1; all.Count < MaxIssues; page++)
    {
        var result = await GetAsync($"api/issues/search?componentKeys={Project}&resolved=false&ps=500&p={page}&additionalFields=rules");
        count = result.GetProperty("paging").GetProperty("total").GetInt32();
        if (result.TryGetProperty("rules", out var ruleList))
        {
            foreach (var rule in ruleList.EnumerateArray())
            {
                names[rule.GetProperty("key").GetString()!] = Text(rule, "name");
            }
        }

        var pageIssues = result.GetProperty("issues");
        foreach (var issue in pageIssues.EnumerateArray())
        {
            var impacts = issue.TryGetProperty("impacts", out var list)
                ? list.EnumerateArray().Select(x => $"{Text(x, "softwareQuality")} / {Text(x, "severity")}").ToList()
                : [];
            all.Add((Text(issue, "rule"), Text(issue, "type"), Text(issue, "severity"), RelativePath(Text(issue, "component")),
                Text(issue, "line"), Text(issue, "message"), impacts));
        }

        if (pageIssues.GetArrayLength() == 0 || all.Count >= count)
        {
            break;
        }
    }

    return (all, names, count);
}

async Task<List<(string Path, Dictionary<string, string> Measures)>> TreeAsync(string qualifier)
{
    var nodes = new List<(string Path, Dictionary<string, string> Measures)>();
    for (var page = 1; ; page++)
    {
        var result = await GetAsync($"api/measures/component_tree?component={Project}&qualifiers={qualifier}&strategy=all&metricKeys=ncloc,coverage,uncovered_lines&ps=500&p={page}");
        var components = result.GetProperty("components");
        foreach (var component in components.EnumerateArray())
        {
            var values = component.GetProperty("measures").EnumerateArray()
                .ToDictionary(m => m.GetProperty("metric").GetString()!, m => Text(m, "value"), StringComparer.Ordinal);
            nodes.Add((Text(component, "path"), values));
        }

        if (components.GetArrayLength() < 500)
        {
            return nodes;
        }
    }
}

void Table(string title, string header, IEnumerable<(string Key, int Count)> rows, int limit = int.MaxValue)
{
    var ordered = rows.Where(r => !string.IsNullOrWhiteSpace(r.Key) && !r.Key.Trim().Equals("/", StringComparison.Ordinal))
        .OrderByDescending(r => r.Count).Take(limit).ToList();
    if (ordered.Count == 0)
    {
        return;
    }

    md.AppendLine().AppendLine(inv, $"### {title}").AppendLine();
    md.AppendLine(inv, $"| {header} | Issues |").AppendLine("|---|---:|");
    foreach (var (key, count) in ordered)
    {
        md.AppendLine(inv, $"| {Cell(key)} | {count} |");
    }
}

static string Text(JsonElement element, string name) =>
    element.TryGetProperty(name, out var value) ? value.ToString() : "";

static string RelativePath(string component) => component.StartsWith(Project + ":", StringComparison.Ordinal) ? component[(Project.Length + 1)..] : component;

static string ProjectOf(string file)
{
    // src/<project>/..., tests/<kind>/<project>/...
    var parts = file.Split('/');
    var depth = string.Equals(parts[0], "tests", StringComparison.Ordinal) ? 3 : 2;
    return parts.Length > depth ? string.Join('/', parts.Take(depth)) : file;
}

static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

static int SeverityOrder(string severity) => severity switch
{
    "BLOCKER" => 0,
    "CRITICAL" => 1,
    "MAJOR" => 2,
    "MINOR" => 3,
    _ => 4,
};
