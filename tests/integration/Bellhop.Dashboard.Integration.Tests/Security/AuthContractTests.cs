using Bellhop.Dashboard.Tests.Hosting;
using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// The dashboard's auth behaviour has no document to compare with the last release's: its contract is the test classes
/// below, which pin who may sign in, with which permission, what each refusal answers, the lockout, API keys and the start
/// rules of an unprotected dashboard. Every test those classes had at the release baseline must still be a test of the
/// build's, with no fewer InlineData rows (<see cref="AuthContract"/>).
/// </summary>
public sealed class AuthContractTests
{
    private const string _folder = "tests/integration/Bellhop.Dashboard.Integration.Tests";

    // The folder the tests had before they were split by kind, where a baseline from before the split keeps them.
    private const string _folderBeforeKinds = "tests/Bellhop.Dashboard.Tests";
    private const string _rootNamespace = "Bellhop.Dashboard.Tests";

    private static readonly Type[] _contract =
    [
        typeof(DashboardAccessTests),
        typeof(DashboardGrantTests),
        typeof(DashboardRoleAndClaimTests),
        typeof(DashboardStartupTests),
        typeof(DashboardBasicAuthTests),
        typeof(DashboardBasicAuthSignInTests),
        typeof(DashboardBasicAuthLockoutTests),
        typeof(DashboardBasicAuthOptionsTests),
        typeof(DashboardBasicAuthStartupTests),
        typeof(BasicAuthLockoutTests),
        typeof(BasicAuthCredentialsTests),
        typeof(BasicAuthConcurrentSignInTests),
        typeof(BasicAuthPropertyTests),
        typeof(ConfiguredBasicAuthUserTests),
        typeof(DashboardPasswordHashTests),
        typeof(PasswordCheckSlotsTests),
        typeof(DashboardApiKeyAuthenticationTests),
        typeof(DashboardApiKeyBindingTests),
        typeof(DashboardApiKeyCreateTests),
        typeof(DashboardApiKeyExpiryTests),
        typeof(DashboardApiKeyMintingTests),
        typeof(DashboardApiKeyRevokeTests),
        typeof(DashboardApiKeyStartupTests),
        typeof(DashboardApiKeyNodesTests),
        typeof(ApiKeyPropertyTests),
        typeof(ApiKeyTextTests),
    ];

    [Fact]
    [Trait("Req", "NFR-20")]
    public void EveryAuthContractTestOfTheBaseline_IsStillATest_WithNoFewerRows()
    {
        var baseline = SameMajorBaseline();
        var atBaseline = PathsAtBaseline(baseline);
        var violations = new List<string>();
        var read = 0;

        foreach (var type in _contract)
        {
            if (!atBaseline.TryGetValue(type, out var path))
            {
                // A class the contract gained after the baseline holds nothing a release kept.
                continue;
            }

            var before = AuthContract.TestsInSource(baseline.ReadFile(path));
            read += before.Count;
            violations.AddRange(AuthContract.Violations(type.Name, before, AuthContract.TestsOf(type)));
        }

        read.Should().BeGreaterThan(_contract.Length, "the baseline's contract classes hold tests");
        string.Join(Environment.NewLine, violations).Should().BeEmpty(
            "the dashboard's auth behaviour may not lose a test or a row within a major version of {0} ({1})", baseline.Reference, baseline.Version);
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    public void ReadingTheSource_FindsTheTestsAndRowsTheCompiledClassesHave()
    {
        foreach (var type in _contract)
        {
            var source = File.ReadAllText(Path.Combine(ReleaseBaseline.RepositoryRoot, SourcePath(type)));

            AuthContract.TestsInSource(source).Should().BeEquivalentTo(
                AuthContract.TestsOf(type), "the source of {0} is read as the compiler reads its tests", type.Name);
        }
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    public void ARemovedTest_AndARemovedRow_OfABaselineContractClass_AreReported()
    {
        var baseline = SameMajorBaseline();
        var before = AuthContract.TestsInSource(baseline.ReadFile(PathsAtBaseline(baseline)[typeof(DashboardRoleAndClaimTests)]));
        var theory = before.Where(t => t.Value > 0).OrderBy(t => t.Key, StringComparer.Ordinal).First().Key;
        var fact = before.Where(t => t.Value == 0).OrderBy(t => t.Key, StringComparer.Ordinal).First().Key;
        var build = AuthContract.TestsOf(typeof(DashboardRoleAndClaimTests)).ToDictionary(StringComparer.Ordinal);

        build.Remove(fact);
        build[theory] = before[theory] - 1;

        AuthContract.Violations(nameof(DashboardRoleAndClaimTests), before, build).Should().BeEquivalentTo(
            $"{nameof(DashboardRoleAndClaimTests)}.{fact} is no longer a test",
            $"{nameof(DashboardRoleAndClaimTests)}.{theory} has {before[theory] - 1} InlineData rows, fewer than the baseline's {before[theory]}");
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [InlineData("Kept", 2, null)]
    [InlineData("Kept", 3, null)]
    [InlineData("Kept", 1, "Sample.Kept has 1 InlineData rows, fewer than the baseline's 2")]
    [InlineData("Renamed", 2, "Sample.Kept is no longer a test")]
    public void TheRule_OnLiteralTests(string name, int rows, string? expected)
    {
        var baseline = new Dictionary<string, int>(StringComparer.Ordinal) { ["Kept"] = 2, ["Plain"] = 0 };
        var build = new Dictionary<string, int>(StringComparer.Ordinal) { [name] = rows, ["Plain"] = 0, ["Added"] = 0 };

        var violations = AuthContract.Violations("Sample", baseline, build);

        violations.Should().Equal(expected is null ? [] : [expected]);
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    public void TheSource_IsReadForFactsTheoriesAndTheirRows_LeavingOutTestsSkippedOutright()
    {
        const string Source = """
            public sealed class Sample
            {
                private static readonly int[] Values = [1, 2];

                [Fact]
                [Trait("Req", "X")]
                public void AFact()
                {
                }

                [Theory]
                [Trait("Req", "X")]
                // A comment between the attributes.
                [InlineData(1)]
                [InlineData(
                    2)]
                [InlineData(3), InlineData(4)]
                public async Task ATheory(int value)
                {
                    await Task.Yield();
                }

                [Fact(Skip = "not yet")]
                public void ASkippedFact()
                {
                }

                [Fact(Skip = "not here", SkipUnless = nameof(Ready))]
                public void AConditionalFact()
                {
                }

                /// <summary>Not a test.</summary>
                public static bool Ready => true;

                public void NotATest()
                {
                }

                [Theory]
                [MemberData(nameof(Values))]
                public static void ATheoryOfMembers(int value) => _ = value;
            }
            """;

        AuthContract.TestsInSource(Source).Should().BeEquivalentTo(
            new Dictionary<string, int> { ["AFact"] = 0, ["ATheory"] = 4, ["AConditionalFact"] = 0, ["ATheoryOfMembers"] = 0 });
    }

    private static ReleaseBaseline SameMajorBaseline()
    {
        var baseline = ReleaseBaseline.Current;
        if (!baseline.SameMajor)
        {
            Assert.Skip(
                $"This build ({baseline.BuildVersion}) is a new major version after the baseline {baseline.Version}: auth behaviour may change, " +
                "and the major's breaking-change list in docs/upgrading/ is required instead.");
        }

        return baseline;
    }

    // A test class's source, in the folder its namespace names.
    private static string SourcePath(Type type) =>
        $"{_folder}{type.Namespace![_rootNamespace.Length..].Replace('.', '/')}/{type.Name}.cs";

    // Where each contract class's source is at the baseline, found by its file name in the folder or any of the build's
    // feature folders, under the project's folder now or before the split, so a class that changed folder since the
    // baseline (as all did when the tests got folders) is still compared. A class the baseline does not have is left out.
    private static Dictionary<Type, string> PathsAtBaseline(ReleaseBaseline baseline)
    {
        var features = Directory.GetDirectories(Path.Combine(ReleaseBaseline.RepositoryRoot, _folder))
            .Select(directory => $"/{Path.GetFileName(directory)}")
            .Append("")
            .ToList();
        var listed = new[] { _folder, _folderBeforeKinds }
            .SelectMany(folder => features.Select(feature => folder + feature))
            .SelectMany(baseline.ListFiles)
            .ToList();
        var paths = new Dictionary<Type, string>();
        foreach (var type in _contract)
        {
            if (listed.FirstOrDefault(path => path.EndsWith($"/{type.Name}.cs", StringComparison.Ordinal)) is { } path)
            {
                paths[type] = path;
            }
        }

        return paths;
    }
}
