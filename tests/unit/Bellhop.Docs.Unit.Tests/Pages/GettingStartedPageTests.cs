using Bellhop.Docs.Tests.TestSupport;

namespace Bellhop.Docs.Tests.Pages;

/// <summary>
/// The getting-started page is complete for a reader who starts from <c>dotnet new web</c> with only the page: it shows
/// every file of its application, names where each goes, adds the packages its project file references and nothing
/// else, and sets the project up with commands the acceptance run follows. This is the cheap part, in every build; the
/// opt-in acceptance run builds and runs what the page says (GettingStartedFromNewWebTests). The check is also run on
/// pages in memory, so it cannot pass by finding nothing.
/// </summary>
public sealed class GettingStartedPageTests
{
    private const string _project = GettingStartedPage.Project;

    private const string _setup = "```bash\ndotnet new web -o MyApp\ncd MyApp\ndotnet add package Bellhop.PostgreSql --prerelease\n```\n\n";

    private const string _run = "```bash\ncurl -X POST \"http://localhost:<port>/users\"\n```\n";

    private const string _projectFile = """
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <PropertyGroup>
            <RootNamespace>Sample</RootNamespace>
          </PropertyGroup>
          <ItemGroup>
            <ProjectReference Include="..\..\..\src\Bellhop.PostgreSql\Bellhop.PostgreSql.csproj" />
          </ItemGroup>
        </Project>
        """;

    private static readonly string _complete = _setup + "Add `Jobs/A.cs`:\n\n" + Block("Jobs/A.cs") + "\n" + _run;

    [Fact]
    [Trait("Req", "NFR-24")]
    [Trait("Req", "NFR-28")]
    public void ThePage_ShowsEveryFileOfItsApplication_NamesWhereEachGoes_AndSetsItUpWithCommandsTheRunFollows()
    {
        var problems = GettingStartedPage.Check(
            Repository.Read(GettingStartedPage.PagePath),
            Repository.CSharpFiles(_project),
            Repository.Read(GettingStartedPage.ProjectFile));

        problems.Should().BeEmpty("a reader with only the page must be able to create every file the application needs");
    }

    [Fact]
    [Trait("Req", "NFR-24")]
    [Trait("Req", "NFR-28")]
    public void ThePage_GivesTheReaderProgramCs_ItsJobs_AndItsApplication_StartingFromDotnetNewWeb()
    {
        var page = GettingStartedPage.Read(Repository.Read(GettingStartedPage.PagePath));

        page.Setup[0].Should().Equal("dotnet", "new", "web", "-o", "MyApp");
        page.Setup.Where(c => c is ["dotnet", "user-secrets", "set", "ConnectionStrings:Default", _])
            .Should().ContainSingle("the acceptance run sets its own connection string with this command");
        page.Files.Select(f => f.Path).Should().Contain(["Program.cs", "Jobs/SendWelcomeEmail.cs", "RegisterUser.cs", "Jobs/NightlyCleanup.cs", "Application/ApplicationSetup.cs"]);
        page.Requests.Should().Equal(new GettingStartedPage.PageRequest("POST", "/users"));
    }

    [Theory]
    [Trait("Req", "NFR-28")]
    [InlineData("a file of the application the page does not show", "Jobs/B.cs is in the page's application but not on the page")]
    [InlineData("a file whose path the line above does not name", "does not name `Jobs/A.cs`")]
    [InlineData("prose naming a file the page does not show", "names Jobs/Missing.cs, which the page does not show whole")]
    [InlineData("no setup that starts with dotnet new web", "has 0 bash blocks that start with dotnet new web")]
    [InlineData("a setup a shell must interpret", "a character a shell reads as more than words")]
    [InlineData("no request", "has no curl request")]
    [InlineData("a project reference the setup does not add", "but the page's setup adds the packages [Bellhop.PostgreSql]")]
    [InlineData("a package reference in the project file", "has a PackageReference item")]
    [InlineData("a property the template does not set", "sets LangVersion")]
    public void EachWayThePageFailsItsReader_IsAProblem(string failure, string expected) =>
        Problems(failure).Should().Contain(problem => problem.Contains(expected, StringComparison.Ordinal), failure);

    private static IReadOnlyList<string> Problems(string failure) => failure switch
    {
        "a file of the application the page does not show" =>
            GettingStartedPage.Check(_complete, [_project + "Jobs/A.cs", _project + "Jobs/B.cs"], _projectFile),
        "a file whose path the line above does not name" => Check(_setup + "Add this file:\n\n" + Block("Jobs/A.cs") + "\n" + _run),
        "prose naming a file the page does not show" =>
            Check(_setup + "Add `Jobs/A.cs`, and see `Jobs/Missing.cs`:\n\n" + Block("Jobs/A.cs") + "\n" + _run),
        "no setup that starts with dotnet new web" =>
            Check("```bash\ndotnet add package Bellhop.PostgreSql\n```\n\n" + "Add `Jobs/A.cs`:\n\n" + Block("Jobs/A.cs") + "\n" + _run),
        "a setup a shell must interpret" =>
            Check("```bash\ndotnet new web -o MyApp && cd MyApp\ndotnet add package Bellhop.PostgreSql\n```\n\n" + "Add `Jobs/A.cs`:\n\n" + Block("Jobs/A.cs") + "\n" + _run),
        "no request" => Check(_setup + "Add `Jobs/A.cs`:\n\n" + Block("Jobs/A.cs") + "\nNo request.\n"),
        "a project reference the setup does not add" =>
            WithProjectItem("<ProjectReference Include=\"..\\Bellhop.Dashboard\\Bellhop.Dashboard.csproj\" />"),
        "a package reference in the project file" => WithProjectItem("<PackageReference Include=\"Npgsql\" />"),
        "a property the template does not set" => GettingStartedPage.Check(
            _complete, [_project + "Jobs/A.cs"], _projectFile.Replace("</PropertyGroup>", "<LangVersion>preview</LangVersion>\n  </PropertyGroup>", StringComparison.Ordinal)),
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };

    private static IReadOnlyList<string> WithProjectItem(string item) =>
        GettingStartedPage.Check(_complete, [_project + "Jobs/A.cs"], _projectFile.Replace("</ItemGroup>", item + "\n  </ItemGroup>", StringComparison.Ordinal));

    private static IReadOnlyList<string> Check(string page) => GettingStartedPage.Check(page, [_project + "Jobs/A.cs"], _projectFile);

    private static string Block(string file) => $"<!-- snippet: {_project}{file} -->\n```csharp\n// {file}\n```\n";
}
