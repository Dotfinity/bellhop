namespace Bellhop.EntityFrameworkCore.Tests;

/// <summary>The application's entity, saved in the same transaction as the job that ships it.</summary>
public sealed class Order
{
    public int Id { get; set; }

    public string Customer { get; set; } = "";
}
