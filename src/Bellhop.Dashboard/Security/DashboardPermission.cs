using System.Diagnostics.CodeAnalysis;

namespace Bellhop.Dashboard.Security;

/// <summary>What a request may do on the dashboard. Ordered: operate includes view.</summary>
[SuppressMessage("Naming", "CA1711", Justification = "The specification names the levels view and operate permission; it is no code access security permission.")]
public enum DashboardPermission
{
    /// <summary>Nothing: every page, read and action is refused. Not a level that can be granted.</summary>
    None = 0,

    /// <summary>Read every page and JSON API read.</summary>
    View = 1,

    /// <summary>View, and perform the operate actions: trigger, pause, resume, edit, requeue and the others.</summary>
    Operate = 2,
}
