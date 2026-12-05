using System.Reflection;
using System.Text.RegularExpressions;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// The rule that keeps the dashboard's auth behaviour within a major version: the contract classes' tests at the release
/// baseline, read from their source, must all still be tests of the build's classes, and no theory may lose InlineData
/// rows. Tests may be added, and so may rows; a test that changes what it expects is a breaking change review catches.
/// </summary>
/// <remarks>
/// A test is a method with [Fact] or [Theory], by name; one skipped outright (Skip without SkipUnless or SkipWhen) is not
/// counted, at the baseline or in the build, since it proves nothing. A theory's rows are its [InlineData] attributes;
/// MemberData and ClassData rows are not counted.
/// </remarks>
internal static partial class AuthContract
{
    /// <summary>The tests of a class's source file, each with its number of InlineData rows (0 for a fact).</summary>
    public static IReadOnlyDictionary<string, int> TestsInSource(string source)
    {
        var lines = source.ReplaceLineEndings("\n").Split('\n');
        var tests = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Length; i++)
        {
            var signature = Signature().Match(lines[i]);
            if (!signature.Success)
            {
                continue;
            }

            var attributes = string.Join('\n', AttributesAbove(lines, i));
            var test = TestAttribute().Match(attributes);
            if (test.Success && !SkippedOutright(test.Groups["arguments"].Value))
            {
                tests[signature.Groups["name"].Value] = InlineData().Count(attributes);
            }
        }

        return tests;
    }

    /// <summary>The tests of a compiled class and the classes nested in it, each with its number of InlineData rows.</summary>
    public static IReadOnlyDictionary<string, int> TestsOf(Type type)
    {
        var tests = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (method.GetCustomAttribute<FactAttribute>(inherit: true) is { } fact
                && (fact.Skip is null || fact.SkipUnless is not null || fact.SkipWhen is not null))
            {
                tests[method.Name] = method.GetCustomAttributes<InlineDataAttribute>().Count();
            }
        }

        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            foreach (var (name, rows) in TestsOf(nested))
            {
                tests[name] = rows;
            }
        }

        return tests;
    }

    /// <summary>Each test of the baseline that is no test of the build, and each theory that lost rows, one line each.</summary>
    public static IReadOnlyList<string> Violations(string className, IReadOnlyDictionary<string, int> baseline, IReadOnlyDictionary<string, int> build)
    {
        var violations = new List<string>();
        foreach (var (name, rows) in baseline.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            if (!build.TryGetValue(name, out var now))
            {
                violations.Add($"{className}.{name} is no longer a test");
            }
            else if (now < rows)
            {
                violations.Add($"{className}.{name} has {now} InlineData rows, fewer than the baseline's {rows}");
            }
        }

        return violations;
    }

    // The attribute lines right above a member: up to a blank line, a doc comment, or the end of the member before it.
    private static IEnumerable<string> AttributesAbove(string[] lines, int signature)
    {
        var above = new List<string>();
        for (var i = signature - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("///", StringComparison.Ordinal))
            {
                break;
            }

            if (line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            if (!line.StartsWith('[') && (line.EndsWith('}') || line.EndsWith(';') || line.EndsWith('{')))
            {
                break;
            }

            above.Add(line);
        }

        above.Reverse();
        return above;
    }

    private static bool SkippedOutright(string arguments) =>
        SkipArgument().IsMatch(arguments) && !arguments.Contains("SkipUnless", StringComparison.Ordinal) && !arguments.Contains("SkipWhen", StringComparison.Ordinal);

    [GeneratedRegex(@"^\s*(?:(?:public|internal|private|protected|static|async|override|virtual)\s+)+[^=;(]*?\b(?<name>\w+)\s*\(")]
    private static partial Regex Signature();

    [GeneratedRegex(@"[\[,]\s*(?:Fact|Theory)\b(?:\((?<arguments>[^\]]*)\))?")]
    private static partial Regex TestAttribute();

    [GeneratedRegex(@"\bInlineData\s*\(")]
    private static partial Regex InlineData();

    [GeneratedRegex(@"\bSkip\s*=")]
    private static partial Regex SkipArgument();
}
