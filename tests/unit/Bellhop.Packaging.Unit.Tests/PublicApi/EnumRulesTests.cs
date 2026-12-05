using System.Text.RegularExpressions;
using Bellhop.Packaging.Tests.TestSupport;

namespace Bellhop.Packaging.Tests.PublicApi;

/// <summary>
/// Stores keep enum values as numbers, so every enum under src/ sets each member's value: an implicit value shifts
/// when a member is inserted or removed above it.
/// </summary>
public sealed partial class EnumRulesTests
{
    [Fact]
    [Trait("Req", "NFR-20")]
    public void EveryEnumUnderSrc_SetsEachMembersValue()
    {
        var enums = Directory.GetFiles(Path.Combine(Repository.Root, "src"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(path => Scan(File.ReadAllText(path))
                .Select(found => (File: Path.GetRelativePath(Repository.Root, path), found.Name, found.ImplicitMembers)))
            .ToList();

        enums.Select(e => e.Name).Should().Contain(["JobState", "JobTransitionReason", "DashboardPermission"], "the scan must see the enums it guards");
        enums.SelectMany(e => e.ImplicitMembers.Select(member => $"{e.File}: {e.Name}.{member}"))
            .Should().BeEmpty("a member without a value is renumbered when another is inserted or removed above it");
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    public void Scan_ReportsMembersWithoutAValue_AndIgnoresCommentsAttributesAndStrings()
    {
        const string source = """
            /// <summary>An enum.</summary>
            public enum Mixed
            {
                /// <summary>First, set.</summary>
                First = 0,

                // Second has no value, despite the = in this comment.
                Second,

                [Obsolete("Use First, Second = 2.")]
                Third,
            }

            [Flags]
            internal enum Set : int { None = 0, A = 1, B = 2, Both = A | B }

            internal static class Log
            {
                private const string Glob = "**/*.cs";
                private const string Message = "Unknown enum member {Member}, skipped";
            }

            internal enum Tricky
            {
                [Display(Name = "{0}")]
                Braced = 0,
                Unset,
            #if DEBUG
                [Description("5\" x = 1")]
                Quoted,
            #endif
                [Obsolete("See https://example.com/a,b")]
                Linked,
            }

            internal enum @class { A = 0 }
            """;

        var enums = Scan(source);

        enums.Select(e => e.Name).Should().Equal("Mixed", "Set", "Tricky", "@class");
        enums[0].ImplicitMembers.Should().Equal("Second", "Third");
        enums[1].ImplicitMembers.Should().BeEmpty();
        enums[2].ImplicitMembers.Should().Equal("Unset", "Quoted", "Linked");
        enums[3].ImplicitMembers.Should().BeEmpty();
    }

    /// <summary>
    /// Blanks string and char literals in the pass that drops comments and preprocessor lines, so a brace, comma,
    /// equals sign, "enum" or comment marker inside a string is never read as code. Raw string literals are not
    /// understood; none sits next to an enum in src/.
    /// </summary>
    private static List<(string Name, string[] ImplicitMembers)> Scan(string source)
    {
        var code = LiteralOrComment().Replace(source, m => m.Value[0] is '"' or '@' or '\'' ? "\"\"" : string.Empty);
        return EnumDeclaration().Matches(code)
            .Select(declaration => (
                declaration.Groups["name"].Value,
                Attribute().Replace(declaration.Groups["body"].Value, string.Empty)
                    .Split(',')
                    .Select(member => member.Trim())
                    .Where(member => member.Length > 0 && !member.Contains('=', StringComparison.Ordinal))
                    .ToArray()))
            .ToList();
    }

    [GeneratedRegex("""@"(?:[^"]|"")*"|"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])+'|//[^\n]*|/\*.*?\*/|^[ \t]*#[^\n]*""", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex LiteralOrComment();

    [GeneratedRegex(@"\benum\s+(?<name>@?\w+)[^{;]*\{(?<body>[^}]*)\}")]
    private static partial Regex EnumDeclaration();

    [GeneratedRegex(@"\[[^\[\]]*\]")]
    private static partial Regex Attribute();
}
