// Application/ApplicationSetup.cs
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

public static class ApplicationSetup
{
    private const string _signInPath = "/sign-in";

    public static void AddApplicationServices(this IServiceCollection services)
    {
        services.AddSingleton<IEmailSender, LoggingEmailSender>();
        services.AddScoped<RegisterUser>();
        // The cookie's challenge sends a signed-out visitor of the dashboard to the LoginPath.
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options => options.LoginPath = _signInPath);
    }

    public static void MapApplicationEndpoints(this WebApplication app)
    {
        // Stand-ins for your sign-up and sign-in pages, for Development only: anyone who reaches
        // /sign-in becomes an Admin, and anyone can register users at /users.
        if (!app.Environment.IsDevelopment())
        {
            return;
        }

        // Loopback host names only, so a web page cannot reach them by rebinding its own name to this machine.
        var standIns = app.MapGroup("").RequireHost("localhost", "127.0.0.1");

        standIns.MapPost("/users", async (RegisterUser registration) =>
        {
            var user = new User(Guid.NewGuid());
            await registration.RegisterAsync(user);
            return user.Id;
        });

        // The cookie redirects to RedirectUri after a sign-in only on its LoginPath.
        standIns.MapGet(_signInPath, () => Results.SignIn(
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "developer"), new Claim(ClaimTypes.Role, "Admins")],
                authenticationType: "Development")),
            new AuthenticationProperties { RedirectUri = "/jobs" }));
    }
}
