namespace Bellhop.Acceptance.Tests.Compatibility;

/// <summary>
/// The public API comparison with the release baseline, as a release is checked: every package of the committed build is
/// packed with the SDK's package validation against the baseline's package of the same id (src/Directory.Build.targets
/// wires it), and a breaking change fails the pack. A baseline whose fixtures add public API the build lacks shows that
/// the same pack refuses a removed member, a renamed option and a changed attribute constructor.
/// </summary>
/// <remarks>
/// The build is packed from a worktree of HEAD, apart from the tree the acceptance run itself builds, so the two never
/// write the same outputs. Changes that are not committed are therefore not compared.
/// </remarks>
public sealed class ApiCompatibilityTests(DemoApps apps)
{
    private const string _fixtureSuffix = "fixture.1";
    private const string _compared = ": API compared with ";

    private static CancellationToken Ct => AcceptanceRun.Ct;

    [Fact]
    [Trait("Req", "NFR-20")]
    public async Task EveryPackageOfTheBuild_KeepsThePublicApiOfTheBaselinesPackage()
    {
        AcceptanceRun.RequireEnabled();
        RequireSameMajor();
        var records = AcceptanceRun.RecordsDirectory("api-compatibility");
        var baseline = await apps.GetBaselinePackagesAsync();
        var baselineIds = PackageIds(baseline.Directory);

        var output = Path.Combine(records, "packages");
        var (exitCode, log) = await PackHeadAsync("Bellhop.slnx", output, baseline);
        await File.WriteAllTextAsync(Path.Combine(records, "pack.log"), log, Ct);
        await File.WriteAllTextAsync(
            Path.Combine(records, "baseline.txt"),
            $"baseline {baseline.Reference} = {baseline.Commit}, packed as {baseline.Version}{(baseline.SameTreeAsHead ? "; the same files as HEAD" : "")}\n",
            Ct);

        exitCode.Should().Be(0, "no package of the build breaks its baseline's API; the pack's output was:{0}{1}", Environment.NewLine, log);
        PackageIds(output).Should().Contain(baselineIds, "a package the baseline shipped is never dropped within a major version");
        foreach (var id in baselineIds)
        {
            log.Should().Contain(id + _compared, "package validation compares {0} with the baseline's package", id);
        }
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    public async Task ABaselineWithApiTheBuildLacks_FailsThePack_NamingEachRemovedMember()
    {
        AcceptanceRun.RequireEnabled();
        var records = AcceptanceRun.RecordsDirectory("api-compatibility-fixtures");
        var fixture = await PreviousPackages.PackAsync(
            ReleaseBaseline.Current.Reference,
            _fixtureSuffix,
            Path.Combine(records, "fixture-packages"),
            ReleaseBaseline.Property,
            AddFixturesAsync,
            Path.Combine("src", "Bellhop", "Bellhop.csproj"));

        var (exitCode, log) = await PackHeadAsync(Path.Combine("src", "Bellhop", "Bellhop.csproj"), Path.Combine(records, "packages"), fixture);
        await File.WriteAllTextAsync(Path.Combine(records, "pack.log"), log, Ct);

        exitCode.Should().NotBe(0, "a breaking change fails the pack; the pack's output was:{0}{1}", Environment.NewLine, log);
        var breaks = log.ReplaceLineEndings("\n").Split('\n').Where(l => l.Contains("CP0002", StringComparison.Ordinal)).Distinct().ToList();
        breaks.Should().Contain(l => l.Contains("BellhopBuilder.ReleaseFixtureMethod()", StringComparison.Ordinal), "a removed public member is reported");
        breaks.Should().Contain(l => l.Contains("BellhopOptions.ReleaseFixtureOption", StringComparison.Ordinal), "a renamed option is a removed property");
        breaks.Should().Contain(
            l => l.Contains("JobNameAttribute", StringComparison.Ordinal) && l.Contains("string, int", StringComparison.Ordinal),
            "an attribute constructor that changed is the old one removed");
    }

    // The fixtures are public API added to the baseline, which the build therefore lacks: to the build, each is removed.
    private static async Task AddFixturesAsync(string source)
    {
        var src = Path.Combine(source, "src", "Bellhop");
        await InsertMemberAsync(Path.Combine(src, "BellhopBuilder.cs"), "public sealed class BellhopBuilder", "public BellhopBuilder ReleaseFixtureMethod() => this;");
        await InsertMemberAsync(Path.Combine(src, "BellhopOptions.cs"), "public sealed class BellhopOptions", "public int ReleaseFixtureOption { get; set; }");
        await InsertMemberAsync(
            Path.Combine(src, "Attributes", "JobNameAttribute.cs"),
            "public sealed class JobNameAttribute",
            "public JobNameAttribute(string name, int releaseFixture) : this(name) => _ = releaseFixture;");
    }

    // Inserts the member as the first of the type whose declaration line starts with the given text.
    private static async Task InsertMemberAsync(string path, string declaration, string member)
    {
        var lines = (await File.ReadAllTextAsync(path, Ct)).ReplaceLineEndings("\n").Split('\n').ToList();
        var type = lines.FindIndex(l => l.TrimStart().StartsWith(declaration, StringComparison.Ordinal));
        type.Should().BeGreaterThanOrEqualTo(0, "{0} declares {1}", path, declaration);
        var body = lines.FindIndex(type, l => l.Trim() == "{");
        body.Should().BeGreaterThan(type, "{0} opens the body of {1}", path, declaration);
        lines.InsertRange(body + 1, ["    /// <summary>A fixture.</summary>", "    " + member]);
        await File.WriteAllTextAsync(path, string.Join('\n', lines), Ct);
    }

    // Packs the committed build with package validation against the packages in the baseline's folder.
    private static async Task<(int ExitCode, string Log)> PackHeadAsync(string project, string output, PreviousPackages baseline)
    {
        var result = (ExitCode: -1, Log: "");
        await PreviousPackages.InWorktreeAsync("HEAD", async source =>
        {
            var (exitCode, stdout, stderr, _) = await CommandLine.RunUncheckedAsync(
                CommandLine.DotNet,
                [
                    "pack", project, "-c", "Release", "-o", output,
                    $"-p:BellhopBaselinePackages={baseline.Directory}", $"-p:BellhopBaselineVersion={baseline.Version}",
                    "--disable-build-servers", "-nologo",
                ],
                source,
                timeout: TimeSpan.FromMinutes(20));
            result = (exitCode, stdout + stderr);
        });
        return result;
    }

    private static IReadOnlyList<string> PackageIds(string directory) =>
        [.. Directory.GetFiles(directory, "*.nupkg").Select(PackageInfo.Read).Select(p => p.Id).Distinct().Order(StringComparer.Ordinal)];

    private static void RequireSameMajor()
    {
        if (!ReleaseBaseline.Current.SameMajor)
        {
            Assert.Skip(
                $"This build ({ReleaseBaseline.Current.BuildVersion}) starts a new major version after the baseline ({ReleaseBaseline.Current.Version}), " +
                "so breaking changes are allowed; the major's breaking-change list in docs/upgrading/ is required instead.");
        }
    }
}
