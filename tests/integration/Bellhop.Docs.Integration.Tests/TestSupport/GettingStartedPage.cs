using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Bellhop.Docs.Tests.TestSupport;

/// <summary>
/// What the getting-started page tells a reader to do, read from the page itself: the commands that create the project,
/// the files to add at the paths it names, and the requests to send once it runs. The acceptance run follows it from
/// <c>dotnet new web</c>; <see cref="Check"/> finds what would stop a reader before that run, cheaply.
/// </summary>
/// <param name="Setup">The setup block's commands, in order, each split into its words.</param>
/// <param name="Files">Every file the page shows whole, at the path in the reader's project it names.</param>
/// <param name="Requests">The <c>curl</c> requests the page has the reader send to the running application.</param>
internal sealed partial record GettingStartedPage(IReadOnlyList<IReadOnlyList<string>> Setup, IReadOnlyList<GettingStartedPage.PageFile> Files, IReadOnlyList<GettingStartedPage.PageRequest> Requests)
{
    public const string PagePath = "docs/getting-started.md";

    /// <summary>The page's application; its files are the ones the page shows, at the same paths.</summary>
    public const string Project = "docs/snippets/Bellhop.Docs.GettingStarted/";

    public const string ProjectFile = Project + "Bellhop.Docs.GettingStarted.csproj";

    private const string _localhost = "http://localhost:<port>";

    // The dotnet commands the setup may run: each finishes on its own, and the run follows it as written.
    private static readonly string[] _setupVerbs = ["new", "add", "user-secrets"];

    // What a shell would read as more than words, outside double quotes; the run passes words to dotnet as they are.
    private static readonly char[] _shellCharacters = ['&', '|', ';', '\\', '\'', '$', '`', '<', '>', '#', '(', ')', '*', '?'];

    // What the template's project file has, or what the page's commands add: anything else in the page's project file
    // would build in the repository and not in a reader's project.
    private static readonly string[] _readersProperties = ["RootNamespace", "NoWarn"];

    /// <summary>Reads the page.</summary>
    /// <exception cref="FormatException">The page has a problem <see cref="Check"/> reports.</exception>
    public static GettingStartedPage Read(string markdown)
    {
        var (page, _, problems) = Parse(markdown);
        return problems.Count == 0 ? page : throw new FormatException(string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// Everything that would stop a reader who has only the page, each naming the page's line; empty when nothing would.
    /// </summary>
    /// <param name="markdown">The page's text.</param>
    /// <param name="projectFiles">The page application's C# files, relative to the repository's root.</param>
    /// <param name="projectFile">The page application's project file's text.</param>
    public static IReadOnlyList<string> Check(string markdown, IEnumerable<string> projectFiles, string projectFile)
    {
        GettingStartedPage page;
        IReadOnlyList<DocSnippets.Block> blocks;
        List<string> problems;
        try
        {
            (page, blocks, problems) = Parse(markdown);
        }
        catch (FormatException exception)
        {
            return [$"{PagePath}: {exception.Message}"];
        }

        var shownWhole = page.Files.Select(f => Project + f.Path).ToHashSet(StringComparer.Ordinal);
        var shownByRegion = blocks.Select(b => b.Marker).OfType<DocSnippets.Marker>().Where(m => m.Region is not null).Select(m => m.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var file in projectFiles)
        {
            if (!shownWhole.Contains(file) && !shownByRegion.Contains(file))
            {
                problems.Add($"{PagePath}: {file} is in the page's application but not on the page, so a reader's project would not have it.");
            }
            else if (shownWhole.Contains(file) && shownByRegion.Contains(file))
            {
                problems.Add($"{PagePath}: {file} is shown whole and by a region; show a file the reader creates whole only.");
            }
        }

        var lines = Lines(markdown);
        var inBlock = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inBlock = !inBlock;
                continue;
            }

            foreach (Match named in NamedFile().Matches(inBlock ? "" : lines[i]))
            {
                if (!page.Files.Any(f => f.Path == named.Groups["path"].Value))
                {
                    problems.Add($"{PagePath}:{i + 1}: names {named.Groups["path"].Value}, which the page does not show whole.");
                }
            }
        }

        CheckProjectFile(page, projectFile, problems);
        return problems;
    }

    // The repository builds the page's application from its project file, a reader from the template's and the page's
    // commands: the two must need the same packages and nothing else.
    private static void CheckProjectFile(GettingStartedPage page, string projectFile, List<string> problems)
    {
        var project = XDocument.Parse(projectFile).Root!;
        if ((string?)project.Attribute("Sdk") != "Microsoft.NET.Sdk.Web")
        {
            problems.Add($"{ProjectFile}: is not a Microsoft.NET.Sdk.Web project, which dotnet new web makes.");
        }

        var added = page.Setup.Where(c => c is ["dotnet", "add", "package", _, ..]).Select(c => c[3]).Order(StringComparer.Ordinal).ToList();
        var referenced = project.Descendants("ProjectReference")
            .Select(r => Path.GetFileNameWithoutExtension(((string)r.Attribute("Include")!).Replace('\\', '/').Split('/')[^1]))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (!added.SequenceEqual(referenced, StringComparer.Ordinal))
        {
            problems.Add($"{ProjectFile}: references [{string.Join(", ", referenced)}], but the page's setup adds the packages [{string.Join(", ", added)}].");
        }

        foreach (var item in project.Elements("ItemGroup").Elements().Where(e => e.Name.LocalName != "ProjectReference"))
        {
            problems.Add($"{ProjectFile}: has a {item.Name.LocalName} item, which a reader's project does not have.");
        }

        foreach (var property in project.Elements("PropertyGroup").Elements().Where(e => !_readersProperties.Contains(e.Name.LocalName)))
        {
            problems.Add($"{ProjectFile}: sets {property.Name.LocalName}, which a reader's project does not.");
        }
    }

    private static (GettingStartedPage Page, IReadOnlyList<DocSnippets.Block> Blocks, List<string> Problems) Parse(string markdown)
    {
        var problems = new List<string>();
        var lines = Lines(markdown);
        var blocks = DocSnippets.ReadBlocks(markdown);

        var setups = blocks.Where(b => b.Language == "bash" && Commands(b).FirstOrDefault() is ["dotnet", "new", "web", ..]).ToList();
        if (setups.Count != 1)
        {
            problems.Add($"{PagePath}: has {setups.Count} bash blocks that start with dotnet new web; the setup must be one block, so a reader runs it in one place.");
        }

        var setup = setups.Count == 1 ? Commands(setups[0]) : [];
        foreach (var command in setup.Where(c => !(c is ["dotnet", var verb, ..] && _setupVerbs.Contains(verb)) && !IsCdDown(c)))
        {
            problems.Add($"{PagePath}:{setups[0].Line}: the setup runs \"{string.Join(' ', command)}\"; the acceptance run follows only dotnet {string.Join(", ", _setupVerbs)}, and cd into a folder below.");
        }

        var files = new List<PageFile>();
        foreach (var block in blocks.Where(b => b.Marker is { Region: null } m && m.Path.StartsWith(Project, StringComparison.Ordinal)))
        {
            var file = block.Marker!.Path[Project.Length..];
            // Block.Line is the fence's, so the marker is the line above it: the reader is told the file's path above that.
            var above = Enumerable.Range(0, block.Line - 2).Reverse().Select(i => lines[i]).FirstOrDefault(l => l.Trim().Length > 0) ?? "";
            if (!above.Contains($"`{file}`", StringComparison.Ordinal))
            {
                problems.Add($"{PagePath}:{block.Line}: the block is {file}, but the line above its marker does not name `{file}`, so a reader does not know where it goes.");
            }

            if (files.Any(f => f.Path == file))
            {
                problems.Add($"{PagePath}:{block.Line}: shows {file} a second time.");
            }

            files.Add(new PageFile(file, block.Text));
        }

        var requests = new List<PageRequest>();
        foreach (var block in blocks.Where(b => b.Language == "bash"))
        {
            foreach (var command in Commands(block).Where(c => c is ["curl", ..]))
            {
                if (command is ["curl", "-X", var method, var url] && url.StartsWith(_localhost + "/", StringComparison.Ordinal))
                {
                    requests.Add(new PageRequest(method, url[_localhost.Length..]));
                }
                else
                {
                    problems.Add($"{PagePath}:{block.Line}: \"{string.Join(' ', command)}\" is not curl -X <method> \"{_localhost}/<path>\", the one form the acceptance run sends.");
                }
            }
        }

        if (requests.Count == 0)
        {
            problems.Add($"{PagePath}: has no curl request, so nothing tells a reader how to register a user.");
        }

        foreach (var block in setups.Concat(blocks.Where(b => b.Language == "bash" && Commands(b).Any(c => c is ["curl", ..]))).Distinct())
        {
            foreach (var line in CommandLines(block).Where(l => !IsPlainWords(l)))
            {
                problems.Add($"{PagePath}:{block.Line}: \"{line}\" has a quote left open, or a character a shell reads as more than words outside double quotes; the acceptance run passes words as they are.");
            }
        }

        return (new GettingStartedPage(setup, files, requests), blocks, problems);
    }

    private static bool IsCdDown(IReadOnlyList<string> command) =>
        command is ["cd", var to] && !Path.IsPathRooted(to) && !to.Replace('\\', '/').Split('/').Contains("..");

    private static IEnumerable<string> CommandLines(DocSnippets.Block block) =>
        Lines(block.Text).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'));

    private static List<IReadOnlyList<string>> Commands(DocSnippets.Block block) => [.. CommandLines(block).Select(Words)];

    // Words only: double quotes closed, and outside them nothing a shell would expand, chain, redirect or continue.
    private static bool IsPlainWords(string line)
    {
        var quoted = false;
        foreach (var c in line)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && _shellCharacters.Contains(c))
            {
                return false;
            }
        }

        return !quoted;
    }

    // A command line's words as a POSIX shell splits them, for the commands the page uses: double quotes group words.
    private static IReadOnlyList<string> Words(string line)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var c in line)
        {
            if (c == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any)
                {
                    words.Add(word.ToString());
                    word.Clear();
                    any = false;
                }
            }
            else
            {
                word.Append(c);
                any = true;
            }
        }

        if (any)
        {
            words.Add(word.ToString());
        }

        return words;
    }

    private static string[] Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    [GeneratedRegex(@"`(?<path>[\w./-]+\.cs)`")]
    private static partial Regex NamedFile();

    /// <summary>A file the page shows whole: its path in the reader's project and its text.</summary>
    internal sealed record PageFile(string Path, string Text);

    /// <summary>A request the page has the reader send: its method and its path on the application.</summary>
    internal sealed record PageRequest(string Method, string Path);
}
