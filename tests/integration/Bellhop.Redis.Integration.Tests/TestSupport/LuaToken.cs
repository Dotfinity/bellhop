namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>One token of a Lua script: a name, a string's text (unquoted), a number, or an operator or punctuation.</summary>
/// <param name="Kind">One of <see cref="Name"/>, <see cref="String"/>, <see cref="Number"/> and <see cref="Symbol"/>.</param>
/// <param name="Text">The token's text; a string's contents without its quotes.</param>
/// <param name="Line">The line it starts on, from 1.</param>
internal sealed record LuaToken(string Kind, string Text, int Line)
{
    public const string Name = "name";
    public const string String = "string";
    public const string Number = "number";
    public const string Symbol = "symbol";

    public bool Is(string kind, string text) => Kind == kind && Text == text;

    public bool IsSymbol(string text) => Is(Symbol, text);
}
