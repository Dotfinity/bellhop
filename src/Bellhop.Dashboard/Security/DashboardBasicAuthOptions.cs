using Bellhop.Dashboard.Endpoints;

namespace Bellhop.Dashboard.Security;

/// <summary>
/// The users and the lockout of a dashboard's basic authentication. They are read from the configuration section
/// <see cref="SectionName"/> while the node starts, then the action given to
/// <see cref="BellhopDashboardConventionBuilder.RequireBasicAuth(Action{DashboardBasicAuthOptions})"/> may change them;
/// settings outside their bounds fail the host's start.
/// </summary>
public sealed class DashboardBasicAuthOptions
{
    /// <summary>The configuration section the options are read from.</summary>
    public const string SectionName = "Bellhop:Dashboard:BasicAuth";

    /// <summary>
    /// The users who may sign in: at least one, each with a name, a password hash made by
    /// <see cref="DashboardPasswordHash.Create"/> and a permission.
    /// </summary>
    public IList<DashboardBasicAuthUser> Users { get; set; } = [];

    /// <summary>
    /// How many failed sign-ins within <see cref="LoginLockoutWindow"/>, for one user name or from one client address,
    /// lock that name or address out of basic authentication: 1 to 100.
    /// </summary>
    public int MaxFailedLogins { get; set; } = 5;

    /// <summary>
    /// The window failed sign-ins are counted over, and how long a lockout lasts from the failure that began it: more
    /// than zero and at most one day.
    /// </summary>
    public TimeSpan LoginLockoutWindow { get; set; } = TimeSpan.FromMinutes(15);
}
