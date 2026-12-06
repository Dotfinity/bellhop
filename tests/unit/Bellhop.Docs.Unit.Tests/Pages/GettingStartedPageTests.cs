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

    [Fact]
    [Trait("Req", "NFR-28")]
    public void ACompletePage_HasNoProblem()
    {
        Check(_complete).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void AFileOfTheApplicationThatThePageDoesNotShow_IsAProblem()
    {
        GettingStartedPage.Check(_complete, [_project + "Jobs/A.cs", _project + "Jobs/B.cs"], _projectFile)
            .Should().ContainSingle().Which.Should().Contain("Jobs/B.cs is in the page's application but not on the page");
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void AFileShownOnlyByARegion_IsAccountedFor_AndIsNotOneOfTheReadersFiles()
    {
        var page = _setup + "An illustration:\n\n<!-- snippet: " + _project + "Split.cs#split -->\n```csharp\nx\n```\n\n" + _run;

        GettingStartedPage.Check(page, [_project + "Split.cs"], _projectFile).Should().BeEmpty();
        GettingStartedPage.Read(page).Files.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Add this file:\n\n")]
    [InlineData("Add `Jobs/A.cs`:\n\nThen this one.\n\n")]
    [InlineData("Add `A.cs`:\n\n")]
    [Trait("Req", "NFR-28")]
    public void AFileWhosePathTheLineAboveDoesNotName_IsAProblem(string above)
    {
        Check(_setup + above + Block("Jobs/A.cs") + "\n" + _run)
            .Should().Contain(p => p.Contains("does not name `Jobs/A.cs`", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void ProseThatNamesAFileThePageDoesNotShow_IsAProblem()
    {
        Check(_setup + "Add `Jobs/A.cs`, and see `Jobs/Missing.cs`:\n\n" + Block("Jobs/A.cs") + "\n" + _run)
            .Should().ContainSingle().Which.Should().Contain("names Jobs/Missing.cs, which the page does not show whole");
    }

    [Theory]
    [InlineData("```bash\ndotnet add package Bellhop.PostgreSql\n```\n\n", "has 0 bash blocks that start with dotnet new web")]
    [InlineData("```bash\ndotnet new web\n```\n\n```bash\ndotnet new web -o B\n```\n\n", "has 2 bash blocks that start with dotnet new web")]
    [InlineData("```bash\ndotnet new web -o MyApp\nmkdir Jobs\ndotnet add package Bellhop.PostgreSql\n```\n\n", "the setup runs \"mkdir Jobs\"")]
    [InlineData("```bash\ndotnet new web -o MyApp\ndotnet run\ndotnet add package Bellhop.PostgreSql\n```\n\n", "the setup runs \"dotnet run\"")]
    [InlineData("```bash\ndotnet new web -o MyApp\ncd ..\ndotnet add package Bellhop.PostgreSql\n```\n\n", "the setup runs \"cd ..\"")]
    [InlineData("```bash\ndotnet new web -o MyApp && cd MyApp\ndotnet add package Bellhop.PostgreSql\n```\n\n", "a character a shell reads as more than words")]
    [InlineData("```bash\ndotnet new web -o MyApp\ndotnet add package Bellhop.PostgreSql \\\n  --prerelease\n```\n\n", "a character a shell reads as more than words")]
    [InlineData("```bash\ndotnet new web -o MyApp\ndotnet add package 'Bellhop.PostgreSql'\n```\n\n", "a character a shell reads as more than words")]
    [InlineData("```bash\ndotnet new web -o \"MyApp\ndotnet add package Bellhop.PostgreSql\n```\n\n", "has a quote left open")]
    [Trait("Req", "NFR-28")]
    public void ASetupTheRunCannotFollow_IsAProblem(string setup, string problem)
    {
        Check(setup + "Add `Jobs/A.cs`:\n\n" + Block("Jobs/A.cs") + "\n" + _run).Should().Contain(p => p.Contains(problem, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("```bash\ncurl -d \"\" \"http://localhost:<port>/users\"\n```\n", "is not curl -X <method>")]
    [InlineData("```bash\ncurl -X POST http://localhost:5000/users\n```\n", "is not curl -X <method>")]
    [InlineData("```bash\ncurl -X POST http://localhost:<port>/users\n```\n", "a character a shell reads as more than words")]
    [InlineData("No request.\n", "has no curl request")]
    [Trait("Req", "NFR-28")]
    public void ARequestTheRunCannotSend_OrNone_IsAProblem(string run, string problem)
    {
        Check(_setup + "Add `Jobs/A.cs`:\n\n" + Block("Jobs/A.cs") + "\n" + run).Should().Contain(p => p.Contains(problem, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<ProjectReference Include=\"..\\Bellhop.Dashboard\\Bellhop.Dashboard.csproj\" />", "but the page's setup adds the packages [Bellhop.PostgreSql]")]
    [InlineData("<PackageReference Include=\"Npgsql\" />", "has a PackageReference item")]
    [InlineData("<Using Include=\"Bellhop\" />", "has a Using item")]
    [Trait("Req", "NFR-28")]
    public void AProjectFileThatNeedsMoreThanThePageAdds_IsAProblem(string item, string problem)
    {
        var projectFile = _projectFile.Replace("</ItemGroup>", item + "\n  </ItemGroup>", StringComparison.Ordinal);

        GettingStartedPage.Check(_complete, [_project + "Jobs/A.cs"], projectFile).Should().Contain(p => p.Contains(problem, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void AProjectFileThatSetsAPropertyTheTemplateDoesNot_IsAProblem()
    {
        var projectFile = _projectFile.Replace("</PropertyGroup>", "<LangVersion>preview</LangVersion>\n  </PropertyGroup>", StringComparison.Ordinal);

        GettingStartedPage.Check(_complete, [_project + "Jobs/A.cs"], projectFile).Should().ContainSingle().Which.Should().Contain("sets LangVersion");
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void APageWithAFenceLeftOpen_IsAProblem_NotAnException()
    {
        Check(_setup + "```csharp\nnever closed\n").Should().ContainSingle().Which.Should().Contain("never closed");
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void TheSetupsWords_AreSplitAsAShellSplitsThem()
    {
        var page = "```bash\ndotnet new web -o MyApp\ndotnet user-secrets set \"ConnectionStrings:Default\" \"Host=h;Password=<p w>\"\n```\n\n" + _run;

        GettingStartedPage.Read(page).Setup[1].Should().Equal("dotnet", "user-secrets", "set", "ConnectionStrings:Default", "Host=h;Password=<p w>");
    }

    [Fact]
    [Trait("Req", "NFR-28")]
    public void ReadingAPageWithAProblem_Throws_NamingIt()
    {
        var read = () => GettingStartedPage.Read(_setup + "Add this:\n\n" + Block("Jobs/A.cs") + "\n" + _run);

        read.Should().Throw<FormatException>().WithMessage("*does not name `Jobs/A.cs`*");
    }

    private static IReadOnlyList<string> Check(string page) => GettingStartedPage.Check(page, [_project + "Jobs/A.cs"], _projectFile);

    private static string Block(string file) => $"<!-- snippet: {_project}{file} -->\n```csharp\n// {file}\n```\n";
}
