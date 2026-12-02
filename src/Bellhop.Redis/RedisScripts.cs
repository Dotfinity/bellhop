namespace Bellhop.Redis;

/// <summary>The store's scripts, read once from the resources embedded in this assembly.</summary>
internal static class RedisScripts
{
    /// <summary>Records the next layout version while the caller holds the migration lock.</summary>
    public static RedisScript MigrateLayout { get; } = Load("migrate-layout");

    /// <summary>Deletes the migration lock when the caller still holds it.</summary>
    public static RedisScript ReleaseMigrationLock { get; } = Load("release-migration-lock");

    /// <summary>Every script, for the checks that read them all.</summary>
    public static IReadOnlyList<RedisScript> All { get; } = [MigrateLayout, ReleaseMigrationLock];

    private static RedisScript Load(string name)
    {
        var resource = $"Bellhop.Redis.Scripts.{name}.lua";
        using var stream = typeof(RedisScripts).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The embedded script {resource} is missing from {typeof(RedisScripts).Assembly.FullName}.");
        using var reader = new StreamReader(stream);
        return new RedisScript(name, reader.ReadToEnd());
    }
}
