using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>Endpoints a test adds to a dashboard, through the same internal mapping the dashboard's own use.</summary>
internal static class Probes
{
    public const string OperateRoute = "/api/probe";
    public const string Index = "probe";
    public const string Value = "hit";

    /// <summary>An operate action that writes one entry to the store's index.</summary>
    public static BellhopDashboardConventionBuilder WithOperateProbe(this BellhopDashboardConventionBuilder dashboard)
    {
        dashboard.Dashboard.Endpoints.Map(HttpMethods.Post, OperateRoute, DashboardPermission.Operate, async context =>
        {
            var index = context.RequestServices.GetRequiredService<IJobIndex>();
            await index.AddAsync(new JobId(Guid.NewGuid().ToString("N")), Index, Value, context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        return dashboard;
    }

    /// <summary>What the operate probe has written so far.</summary>
    public static Task<long> WrittenAsync(this TestApp app) =>
        app.App.Services.GetRequiredService<IJobIndex>().CountAsync(Index, Value, TestContext.Current.CancellationToken);
}
