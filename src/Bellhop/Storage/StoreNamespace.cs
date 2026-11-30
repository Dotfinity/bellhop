using Bellhop.Hosting;

namespace Bellhop.Storage;

/// <summary>
/// The rules for the name of a namespace of a store (<see cref="BellhopOptions.Namespace"/>). The rule is deliberately
/// narrow, so every store can keep a namespace in a column, a key prefix or a hash tag with no escaping.
/// </summary>
public static class StoreNamespace
{
    /// <summary>The namespace a node works in unless another is configured, and the one every store has.</summary>
    public const string Default = "default";

    /// <summary>The longest valid namespace, in characters.</summary>
    public const int MaxLength = 32;

    /// <summary>The rule a valid namespace follows, for messages that refuse one.</summary>
    internal const string Rule =
        "it must be 1 to 32 lowercase letters a-z, digits 0-9 or underscores, starting with a letter";

    /// <summary>
    /// Whether <paramref name="value"/> is a valid namespace: 1 to <see cref="MaxLength"/> characters, each a lowercase
    /// ASCII letter a-z, a digit 0-9 or an underscore, the first a letter.
    /// </summary>
    /// <param name="value">The namespace to check; null is not valid.</param>
    /// <returns>True when the namespace is valid.</returns>
    public static bool IsValid(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= MaxLength
        && value[0] is >= 'a' and <= 'z'
        && value.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

    /// <summary>Throws when <paramref name="value"/> is not a valid namespace, for a store bound to one.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> is not a valid namespace.</exception>
    internal static void Validate(string value, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        if (!IsValid(value))
        {
            throw new ArgumentException($"The namespace {ConfigurationText.Quote(value)} is not valid; {Rule}.", paramName);
        }
    }
}
