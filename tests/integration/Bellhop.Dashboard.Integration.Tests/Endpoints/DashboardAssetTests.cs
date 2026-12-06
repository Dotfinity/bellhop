using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Bellhop.Dashboard.Endpoints;
using Microsoft.AspNetCore.Builder;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The front end the package embeds and serves under the dashboard path (TECH-91): every built file served with no
/// static-file set-up of the host's, relative references only, a page that works under a strict Content-Security-Policy
/// (NFR-42), a redirect that holds behind any path base (NFR-47), and a build that matches its sources.
/// </summary>
public sealed partial class DashboardAssetTests
{
    private const string _resourcePrefix = "Bellhop.Dashboard.ui/";

    private static readonly Dictionary<string, string> _contentTypes = new(StringComparer.Ordinal)
    {
        [".html"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".svg"] = "image/svg+xml",
    };

    // XML namespace names React writes into the DOM and the base of its error-decoder links: identifiers, never fetched.
    private static readonly string[] _notAssetReferences = ["http://www.w3.org/", "https://react.dev/errors/"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every file the package embeds for the front end, by its path under the dashboard.</summary>
    public static IReadOnlyDictionary<string, byte[]> Embedded()
    {
        var assembly = typeof(BellhopDashboardConventionBuilder).Assembly;
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(_resourcePrefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            files[name[_resourcePrefix.Length..]] = copy.ToArray();
        }

        return files;
    }

    /// <summary>The URL each embedded file is served at for a dashboard at <see cref="TestApp.Path"/>: the page at the path itself.</summary>
    public static IEnumerable<string> ServedPaths() => Embedded().Keys.Select(ServedPath);

    [Fact]
    [Trait("Req", "TECH-91")]
    public void EveryBuiltFile_IsEmbeddedInTheAssembly_ByteForByte()
    {
        var built = Directory.EnumerateFiles(DashboardSources.Dist, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(DashboardSources.Dist, f).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal);

        var embedded = Embedded();

        embedded.Keys.Should().BeEquivalentTo(built.Keys);
        embedded.Keys.Should().Contain(["index.html", "assets/app.js", "assets/index.css"]);
        foreach (var (path, content) in built)
        {
            embedded[path].Should().Equal(content, path);
        }
    }

    [Fact]
    [Trait("Req", "TECH-91")]
    [Trait("Req", "NFR-41")]
    public async Task EveryEmbeddedFile_IsServedAtItsPath_WithItsContentType_AndNoStaticFileSetUpInTheHost()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), recordingStore: false);
        await app.StartAsync();

        foreach (var (path, content) in Embedded())
        {
            var response = await app.GetAsync(ServedPath(path));

            response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            response.Content.Headers.ContentType!.ToString().Should().Be(_contentTypes[Path.GetExtension(path)], path);
            (await response.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(content, path);
            response.Headers.GetValues("X-Content-Type-Options").Should().Equal(["nosniff"], path);
            (response.Headers.CacheControl!.Private, response.Headers.CacheControl.NoCache).Should().Be((true, true), path);
        }
    }

    [Fact]
    [Trait("Req", "TECH-91")]
    public async Task OnlyTheEmbeddedFiles_AreServed_NothingElseUnderThePath()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), recordingStore: false);
        await app.StartAsync();

        foreach (var path in new[] { "/jobs/index.html", "/jobs/assets/", "/jobs/assets/missing.js", "/jobs/../appsettings.json", "/jobs/ui/dist/index.html" })
        {
            (await app.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound, path);
        }
    }

    [Fact]
    [Trait("Req", "TECH-91")]
    public async Task ThePageAndItsStyles_ReferenceOnlyFilesThatAreServed()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), recordingStore: false);
        await app.StartAsync();
        var embedded = Embedded();
        var references = HtmlReferences(Text(embedded["index.html"])).Select(r => (From: "index.html", Reference: r))
            .Concat(embedded.Keys.Where(p => p.EndsWith(".css", StringComparison.Ordinal)).SelectMany(css => CssReferences(Text(embedded[css])).Select(r => (From: css, Reference: r))))
            .ToList();

        references.Should().HaveCountGreaterThanOrEqualTo(3, "the page references its script, styles and icon");
        foreach (var (from, reference) in references)
        {
            var url = new Uri(new Uri(app.Client.BaseAddress!, ServedPath(from)), reference);
            (await app.GetAsync(url.PathAndQuery)).StatusCode.Should().Be(HttpStatusCode.OK, $"{from} references {reference}");
        }
    }

    public static TheoryData<string, string, string, string> Redirects => new()
    {
        { "", "/jobs", "/jobs", "jobs/" },
        { "", "/jobs", "/jobs?tab=queues", "jobs/?tab=queues" },
        { "/base", "/jobs", "/base/jobs", "jobs/" },
        { "", "/ops/jobs", "/ops/jobs", "jobs/" },
        { "/base", "/ops/jobs", "/base/ops/jobs", "jobs/" },
    };

    [Theory]
    [MemberData(nameof(Redirects))]
    [Trait("Req", "NFR-47")]
    [Trait("Req", "TECH-91")]
    public async Task TheDashboardPathWithoutItsSlash_RedirectsToIt_RelativelySoItHoldsBehindAnyPrefix(
        string pathBase, string mountedAt, string requested, string location)
    {
        await using var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(mountedAt),
            pipeline: pathBase.Length == 0 ? null : a => a.UsePathBase(pathBase),
            recordingStore: false);
        await app.StartAsync();

        var redirect = await app.GetAsync(requested);

        redirect.StatusCode.Should().Be(HttpStatusCode.Found);
        redirect.Headers.Location!.OriginalString.Should().Be(location);
        var target = new Uri(new Uri(app.Client.BaseAddress!, requested), redirect.Headers.Location);
        target.AbsolutePath.Should().Be(pathBase + mountedAt + "/");
        var page = await app.GetAsync(target.PathAndQuery);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        page.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
    }

    [Theory]
    [InlineData("index.html")]
    [InlineData("assets/app.js")]
    [InlineData("assets/index.css")]
    [Trait("Req", "TECH-91")]
    public async Task AFileTheBrowserHas_IsRevalidatedWithItsETag_AndAnswered304(string path)
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), recordingStore: false);
        await app.StartAsync();
        var first = await app.GetAsync(ServedPath(path));
        var etag = first.Headers.ETag!;
        etag.IsWeak.Should().BeFalse();

        var unchanged = await SendAsync(app, ServedPath(path), etag);
        var other = await SendAsync(app, ServedPath(path), new EntityTagHeaderValue("\"other\""));

        unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await unchanged.Content.ReadAsByteArrayAsync(Ct)).Should().BeEmpty();
        unchanged.Headers.ETag.Should().Be(etag);
        other.StatusCode.Should().Be(HttpStatusCode.OK);
        (await other.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(Embedded()[path]);
    }

    [Fact]
    [Trait("Req", "NFR-42")]
    [Trait("Req", "TECH-91")]
    public async Task ThePage_IsServedWithAContentSecurityPolicy_ThatAllowsNoInlineScript()
    {
        await using var app = TestApp.Create("Development", a => a.MapBellhopDashboard(TestApp.Path), recordingStore: false);
        await app.StartAsync();

        var page = await app.GetAsync(TestApp.Path + "/");

        var policy = page.Headers.GetValues("Content-Security-Policy").Should().ContainSingle().Subject;
        policy.Split(';', StringSplitOptions.TrimEntries).Should().Contain(["default-src 'self'", "object-src 'none'", "base-uri 'none'"]);
        policy.Should().NotContain("unsafe-inline").And.NotContain("unsafe-eval").And.NotContain("script-src", "script-src falls back to default-src 'self'");
    }

    [Fact]
    [Trait("Req", "NFR-42")]
    public void TheBuiltHtml_HasNoInlineScript_AndNoInlineEventHandler()
    {
        foreach (var (path, content) in Embedded().Where(f => f.Key.EndsWith(".html", StringComparison.Ordinal)))
        {
            var html = Text(content);
            var scripts = ScriptElement().Matches(html);
            scripts.Should().NotBeEmpty($"{path} loads its script");
            foreach (Match script in scripts)
            {
                script.Groups["attributes"].Value.Should().MatchRegex(@"\ssrc\s*=", $"every script in {path} has a src");
                script.Groups["body"].Value.Trim().Should().BeEmpty($"no script in {path} has a body");
            }

            EventHandlerAttribute().Matches(html).Select(m => m.Value).Should().BeEmpty($"{path} has no on*= event-handler attribute");
            html.Should().NotContain("javascript:", $"{path} has no javascript: URL");
        }
    }

    [Fact]
    [Trait("Req", "TECH-91")]
    public void NoAssetReferenceInTheBuiltHtmlCssOrScripts_IsAbsolute()
    {
        var absolute = new List<string>();
        var relative = new List<string>();
        foreach (var (path, content) in Embedded())
        {
            var text = Text(content);
            var references = Path.GetExtension(path) switch
            {
                ".html" => HtmlReferences(text),
                ".css" => CssReferences(text),
                ".js" => ScriptReferences(text),
                _ => [],
            };
            foreach (var reference in references)
            {
                (IsAbsolute(reference) ? absolute : relative).Add($"{path}: {reference}");
            }
        }

        absolute.Should().BeEmpty("TECH-91: every asset reference is relative, so the dashboard loads nothing from another origin or path");

        // The scan sees the references the pages make: the page's files, and the API reads the script makes.
        relative.Should().Contain(["index.html: ./assets/app.js", "index.html: ./assets/index.css", "assets/app.js: api/overview", "assets/app.js: api/events"]);
    }

    public static TheoryData<string, string, bool> Scans => new()
    {
        { ".html", "<script type=\"module\" src=\"/assets/app.js\"></script>", true },
        { ".html", "<link rel=\"stylesheet\" href=\"https://cdn.example/x.css\">", true },
        { ".html", "<img src='//cdn.example/x.png'>", true },
        { ".html", "<img srcset=\"./a.png 1x, /b.png 2x\">", true },
        { ".html", "<script type=\"module\" src=\"./assets/app.js\"></script>", false },
        { ".css", "a{background:url(/x.png)}", true },
        { ".css", "a{background:url('data:image/png;base64,AAAA')}", true },
        { ".css", "@import \"https://fonts.example/f.css\";", true },
        { ".css", "/*! tailwindcss | https://tailwindcss.com */a{background:url(./x.png)}", false },
        { ".js", "fetch(\"/api/overview\")", true },
        { ".js", "import(`https://cdn.example/react.js`)", true },
        { ".js", "new EventSource('//host/api/events')", true },
        { ".js", "const u=`api/overview`;fetch(u)", false },
        { ".js", "e.setAttributeNS(`http://www.w3.org/1999/xlink`,n,v)", false },
    };

    [Theory]
    [MemberData(nameof(Scans))]
    [Trait("Req", "TECH-91")]
    public void TheReferenceScan_FlagsEveryAbsoluteReference(string kind, string text, bool absolute)
    {
        var references = kind switch
        {
            ".html" => HtmlReferences(text),
            ".css" => CssReferences(text),
            _ => ScriptReferences(text),
        };

        references.Any(IsAbsolute).Should().Be(absolute, text);
    }

    [Fact]
    [Trait("Req", "TECH-91")]
    public void TheBuild_MatchesTheFrontEndsSources()
    {
        var stamp = File.ReadAllText(Path.Combine(DashboardSources.Ui, "dist.sha256")).Replace("\r\n", "\n", StringComparison.Ordinal);

        SourceHash(DashboardSources.Ui).Should().Be(
            stamp,
            "ui/dist must be built from the sources as they are: run `npm ci && npm run build` in src/Bellhop.Dashboard/ui and commit dist/ and dist.sha256");
    }

    [Fact]
    [Trait("Req", "TECH-91")]
    public void TheSourceHash_ChangesWithAnySourceFile_ButNotWithItsLineEndings()
    {
        var root = Directory.CreateTempSubdirectory("bellhop-ui-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "src"));
            File.WriteAllText(Path.Combine(root.FullName, "package.json"), "{\n}\n");
            File.WriteAllText(Path.Combine(root.FullName, "src", "main.tsx"), "a\nb\n");
            var hash = SourceHash(root.FullName);

            File.WriteAllText(Path.Combine(root.FullName, "src", "main.tsx"), "a\r\nb\r\n");
            SourceHash(root.FullName).Should().Be(hash, "line endings follow the checkout");

            File.WriteAllText(Path.Combine(root.FullName, "src", "main.tsx"), "a\nc\n");
            SourceHash(root.FullName).Should().NotBe(hash);

            File.WriteAllText(Path.Combine(root.FullName, "src", "main.tsx"), "a\nb\n");
            File.WriteAllText(Path.Combine(root.FullName, "src", "extra.ts"), "");
            SourceHash(root.FullName).Should().NotBe(hash, "a new source file changes it");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// ui/scripts/stamp.mjs, exactly: the listed inputs' files by path relative to ui with '/', in ordinal order, each as
    /// its path and a newline, its text with CRLF made LF, and a newline; SHA-256 in lowercase hex and a newline.
    /// Inputs that do not exist are left out, as they are in a test's own small tree.
    /// </summary>
    private static string SourceHash(string ui)
    {
        string[] inputs = ["components.json", "index.html", "package-lock.json", "package.json", "tsconfig.json", "vite.config.ts", "public", "scripts", "src"];
        var files = inputs
            .Select(i => Path.Combine(ui, i))
            .SelectMany(p => Directory.Exists(p) ? Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories) : File.Exists(p) ? [p] : [])
            .Select(f => Path.GetRelativePath(ui, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(file + "\n"));

            // As node's readFileSync(file, "utf8"): decoded as UTF-8, a byte-order mark kept.
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(ui, file))).Replace("\r\n", "\n", StringComparison.Ordinal);
            hash.AppendData(Encoding.UTF8.GetBytes(text));
            hash.AppendData("\n"u8);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset()) + "\n";
    }

    private static string ServedPath(string path) => path == "index.html" ? TestApp.Path + "/" : $"{TestApp.Path}/{path}";

    private static string Text(byte[] content) => Encoding.UTF8.GetString(content);

    /// <summary>Starts with a scheme, "//" or "/": resolved anywhere but under the dashboard's own path.</summary>
    private static bool IsAbsolute(string reference) =>
        Scheme().IsMatch(reference) || reference.StartsWith('/') || reference.StartsWith('\\');

    private static IEnumerable<string> HtmlReferences(string html) =>
        UrlAttribute().Matches(html).Select(m => m.Groups["value"].Value).SelectMany(v => v.Split(',').Select(c => c.Trim().Split(' ')[0])).Where(v => v.Length > 0);

    private static IEnumerable<string> CssReferences(string css)
    {
        var code = CssComment().Replace(css, "");
        return CssUrl().Matches(code).Select(m => m.Groups["url"].Value.Trim())
            .Concat(CssImport().Matches(code).Select(m => m.Groups["url"].Value.Trim()));
    }

    /// <summary>
    /// The string literals of a script that look like a URL: a scheme with "//", "//", a "/" followed by a path
    /// character, or an api/ path, apart from the identifiers in <see cref="_notAssetReferences"/>. Minified code passes
    /// fetch and EventSource their URLs through variables, so the literals are what can be checked.
    /// </summary>
    private static IEnumerable<string> ScriptReferences(string script) =>
        ScriptUrlLiteral().Matches(script).Select(m => m.Groups["url"].Value)
            .Where(url => !_notAssetReferences.Any(n => url.StartsWith(n, StringComparison.Ordinal)));

    private static Task<HttpResponseMessage> SendAsync(TestApp app, string path, EntityTagHeaderValue ifNoneMatch)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.IfNoneMatch.Add(ifNoneMatch);
        return app.Client.SendAsync(request, Ct);
    }

    [GeneratedRegex(@"<script\b(?<attributes>[^>]*)>(?<body>.*?)</script\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptElement();

    [GeneratedRegex(@"<[a-z][^>]*\son[a-z]+\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex EventHandlerAttribute();

    [GeneratedRegex(@"\s(?:src|href|srcset|poster|action|formaction|data|manifest|background)\s*=\s*(?:""(?<value>[^""]*)""|'(?<value>[^']*)'|(?<value>[^\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex UrlAttribute();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CssComment();

    [GeneratedRegex(@"url\(\s*(?<quote>['""]?)(?<url>.*?)\k<quote>\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrl();

    [GeneratedRegex(@"@import\s+(?:url\()?\s*['""]?(?<url>[^'""\)\s;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CssImport();

    [GeneratedRegex(@"[""'`](?<url>(?:[a-zA-Z][a-zA-Z0-9+.-]*://|//|/(?=[A-Za-z0-9_~%-])|api/)[^""'`\s]*)")]
    private static partial Regex ScriptUrlLiteral();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.-]*:")]
    private static partial Regex Scheme();
}
