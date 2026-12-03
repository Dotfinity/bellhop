namespace Bellhop.Storage;

/// <summary>What a dashboard API key lets a script do: the dashboard's view or operate permission.</summary>
/// <remarks>Stores keep the value as a number, so a value never changes and a removed one is never reused.</remarks>
public enum ApiKeyScope
{
    /// <summary>Every page and JSON API read, as the dashboard's view permission.</summary>
    View = 0,

    /// <summary>View, and the operate actions, as the dashboard's operate permission; never creating or revoking a key.</summary>
    Operate = 1,
}
