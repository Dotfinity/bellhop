namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A Valkey container of one test class's own, whatever server the suite runs on: <see cref="ValkeyImageVariable"/>, or
/// <see cref="DefaultValkeyImage"/> when unset. Valkey reports redis_version 7.2.4 in INFO beside its own version.
/// </summary>
public sealed class ValkeyServer() : RedisServer(dedicated: true, image: Environment.GetEnvironmentVariable(ValkeyImageVariable) is { Length: > 0 } image ? image : DefaultValkeyImage)
{
    public const string ValkeyImageVariable = "BELLHOP_VALKEY_IMAGE";
    public const string DefaultValkeyImage = "valkey/valkey:8.1-alpine";
}
