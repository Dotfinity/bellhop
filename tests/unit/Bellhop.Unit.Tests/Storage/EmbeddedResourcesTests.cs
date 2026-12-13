using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>Reading a SQL store's embedded migration: a missing one fails naming the resource and the assembly.</summary>
public sealed class EmbeddedResourcesTests
{
    [Fact]
    [Trait("Req", "TECH-46")]
    public void AMissingMigration_FailsNamingTheResourceAndTheAssembly()
    {
        var assembly = typeof(EmbeddedResourcesTests).Assembly;

        FluentActions.Invoking(() => EmbeddedResources.ReadMigration(assembly, "Bellhop.Tests.Migrations.0001-missing.sql"))
            .Should().Throw<InvalidOperationException>()
            .WithMessage($"The embedded migration Bellhop.Tests.Migrations.0001-missing.sql is missing from {assembly.FullName}.");
    }
}
