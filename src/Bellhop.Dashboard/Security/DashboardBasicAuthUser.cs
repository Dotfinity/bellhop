namespace Bellhop.Dashboard.Security;

/// <summary>A user who may sign in to a dashboard with basic authentication.</summary>
public sealed class DashboardBasicAuthUser
{
    /// <summary>
    /// The name the user signs in with, matched exactly, and the principal name the user's actions carry: 1 to 64 ASCII
    /// letters, digits, '.', '_', '-' or '@', starting with a letter or digit. Two users' names differ in more than case,
    /// and "anonymous" and "unnamed", in any case, are the dashboard's own.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The password's salted PBKDF2-HMAC-SHA256 hash, as <see cref="DashboardPasswordHash.Create"/> makes it, starting
    /// <c>$pbkdf2-sha256$</c>. A plain-text password, or a hash of another kind, fails the host's start.
    /// </summary>
    public string? PasswordHash { get; set; }

    /// <summary>
    /// What the user may do: view, the default, so that a user configured without one cannot operate; or operate.
    /// </summary>
    public DashboardPermission Permission { get; set; } = DashboardPermission.View;
}
