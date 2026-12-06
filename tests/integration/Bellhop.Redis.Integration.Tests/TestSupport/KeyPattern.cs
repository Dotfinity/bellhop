using System.Text;
using System.Text.RegularExpressions;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// One row of the key-layout document's table: a key pattern such as <c>&lt;prefix&gt;{&lt;namespace&gt;}:job:&lt;id&gt;</c>, its
/// Redis type as the document names it, and what it holds.
/// </summary>
internal sealed record KeyPattern(string Pattern, string Type, string Holds)
{
    /// <summary>The namespace rule: a lowercase letter, then lowercase letters, digits and underscores.</summary>
    private const string _namespaceExpression = "[a-z][a-z0-9_]*";

    /// <summary>The type the server's TYPE command answers for a key of this row.</summary>
    public string RedisType => Type switch
    {
        "sorted set" => "zset",
        "hash" or "list" or "set" or "string" => Type,
        _ => throw new InvalidDataException($"The key layout names the type \"{Type}\" for {Pattern}, which is not a Redis type."),
    };

    /// <summary>
    /// The pattern as a regular expression for the keys under <paramref name="prefix"/>: <c>&lt;prefix&gt;</c> is the prefix,
    /// <c>&lt;namespace&gt;</c> a valid namespace, any other placeholder an encoded key part: one or more characters other
    /// than a brace or a colon. The braces written in the pattern are the hash tag's, and every other character stands
    /// for itself.
    /// </summary>
    public Regex ToRegex(string prefix)
    {
        var expression = new StringBuilder("^");
        var i = 0;
        while (i < Pattern.Length)
        {
            if (Pattern[i] == '<')
            {
                var end = Pattern.IndexOf('>', i);
                var name = Pattern[(i + 1)..end];
                expression.Append(name switch
                {
                    "prefix" => Regex.Escape(prefix),
                    "namespace" => _namespaceExpression,
                    _ => "[^{}:]+",
                });
                i = end + 1;
                continue;
            }

            expression.Append(Regex.Escape(Pattern[i].ToString()));
            i++;
        }

        return new Regex(expression.Append('$').ToString(), RegexOptions.CultureInvariant);
    }
}
