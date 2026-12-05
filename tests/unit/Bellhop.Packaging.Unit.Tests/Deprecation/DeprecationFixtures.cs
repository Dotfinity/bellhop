namespace Bellhop.Packaging.Tests.Deprecation;

/// <summary>
/// Deprecated APIs that <see cref="DeprecationRulesTests"/> reads from this assembly's metadata, one for each way a
/// deprecation can break the rule and one that keeps it. Nothing uses them: a use would warn, and warnings are errors.
/// </summary>
public static class DeprecationFixtures
{
    public const string HelpLink = "https://github.com/Dotfinity/bellhop/blob/main/docs/diagnostics.md#{0}";

    [Obsolete("Use Kept.", DiagnosticId = "BELLHOP901", UrlFormat = HelpLink)]
    public const int Kept = 0;

    [Obsolete("Use Kept.")]
    public static int Plain => 0;

    [Obsolete("Use Kept.", DiagnosticId = "CA9999", UrlFormat = HelpLink)]
    public static int ForeignId => 0;

    [Obsolete("Use Kept.", DiagnosticId = "BELLHOP001", UrlFormat = HelpLink)]
    public static int AnalyzersId => 0;

    [Obsolete("Use Kept.", DiagnosticId = "BELLHOP901")]
    public static int NoLink => 0;

    [Obsolete("Use Kept.", DiagnosticId = "BELLHOP901", UrlFormat = "https://example.com/diagnostics/{0}")]
    public static event EventHandler? ForeignLink
    {
        add { }
        remove { }
    }

    [Obsolete("Use Kept.", DiagnosticId = "BELLHOP902", UrlFormat = HelpLink)]
    public static void Undocumented()
    {
    }

    [Obsolete("Use Kept.")]
    public sealed class PlainType;

    /// <summary>Its constructor carries the compiler's own [Obsolete] for old compilers, which deprecates nothing.</summary>
    public sealed class WithRequiredMember
    {
        public required string Name { get; init; }
    }

    /// <summary>Its constructor's own [Obsolete] replaces the compiler's, and is read.</summary>
    public sealed class WithRequiredMemberAndPlainConstructor
    {
        [Obsolete("Use Kept.")]
        public WithRequiredMemberAndPlainConstructor()
        {
        }

        public required string Name { get; init; }
    }

    public abstract class Members
    {
        [Obsolete("Use Kept.")]
        protected abstract void ProtectedPlain();

        [Obsolete("Use Kept.")]
        internal abstract void InternalPlain();
    }
}
