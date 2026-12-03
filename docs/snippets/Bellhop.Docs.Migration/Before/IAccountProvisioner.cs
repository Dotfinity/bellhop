namespace Bellhop.Docs.Migration.Before;

/// <summary>The application's account service, which the Hangfire continuation's parent job calls.</summary>
public interface IAccountProvisioner
{
    /// <summary>Creates a new user's account in the systems it needs.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="ct">Cancels the work.</param>
    /// <returns>A task that completes once the account exists.</returns>
    Task ProvisionAsync(Guid userId, CancellationToken ct);
}
