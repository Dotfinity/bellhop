using System.Globalization;
using System.Text;

namespace Bellhop.Notifications;

/// <summary>
/// The store's notification lease, which makes one node with the alerts registration the one that evaluates the rules
/// and writes their deliveries.
/// </summary>
/// <remarks>
/// <para>
/// The token identifies one take of the lease: every write that needs the lease gives it, and the store accepts the write
/// only while the lease is held under it and unexpired. Renewing keeps the token; taking the lease again, after it
/// expired or was released, gives a new one.
/// </para>
/// <para>
/// Reading the lease returns its token too, so a node whose take succeeded but whose answer was lost can find its own
/// lease. Only the node that took it writes with it. Printing the lease never prints the token.
/// </para>
/// </remarks>
/// <param name="Token">The token of this take of the lease.</param>
/// <param name="Node">The id of the node that holds it.</param>
/// <param name="ExpiresAt">When it ends without a renewal, by the store's clock: it is held up to and including this instant.</param>
public sealed record NotificationLease(string Token, string Node, DateTimeOffset ExpiresAt)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"Node = {Node}, ExpiresAt = {ExpiresAt:O}");
        return true;
    }
}
