using System.Globalization;

namespace Bellhop.Docs.GettingStarted.Acceptance;

/// <summary>
/// <c>POST /acceptance/users</c> registers a new user through the page's <see cref="RegisterUser"/> and answers the
/// user's id; it needs the run's admin token, as the dashboard does. It goes in front of Program.cs' pipeline.
/// </summary>
public sealed class SignUpEndpoint : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Map("/acceptance/users", branch => branch.Run(async context =>
        {
            var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
            if (!AdminTokenHandler.Matches(configuration, context.Request.Headers.Authorization))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (!HttpMethods.IsPost(context.Request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }

            var user = new User(Guid.NewGuid());
            await context.RequestServices.GetRequiredService<RegisterUser>().RegisterAsync(user);
            await context.Response.WriteAsync(user.Id.ToString("D", CultureInfo.InvariantCulture), context.RequestAborted);
        }));
        next(app);
    };
}
