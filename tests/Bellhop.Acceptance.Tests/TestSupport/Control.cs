namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>An operable element of a dashboard page, by its place among the page's <see cref="DashboardBrowser.Interactive"/> elements.</summary>
/// <param name="Index">Its place in document order.</param>
/// <param name="Description">Its tag, id and name, for a message.</param>
/// <param name="ScreenReaderOnly">Whether it is shown only when it has the focus, as the skip link is.</param>
/// <param name="Disabled">Whether it is disabled now.</param>
internal sealed record Control(int Index, string Description, bool ScreenReaderOnly, bool Disabled);
