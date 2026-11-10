using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Bellhop.Serialization;

/// <summary>The serializer Bellhop uses when the application registers none.</summary>
internal static class DefaultJobSerializer
{
    // Trimmed and Native AOT applications turn reflection-based System.Text.Json off by default, and the trimmer then
    // removes this branch; an application that turns it back on accepts the reflection.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only reached when reflection-based serialization is enabled.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only reached when reflection-based serialization is enabled.")]
    public static IJobSerializer Create() =>
        JsonSerializer.IsReflectionEnabledByDefault
            ? new SystemTextJsonJobSerializer()
            : throw new InvalidOperationException(
                "Reflection-based System.Text.Json is disabled in this application (it is trimmed or compiled ahead of " +
                "time), so Bellhop has no default job serializer. Register one built from your JsonSerializerContext: " +
                "services.AddSingleton<IJobSerializer>(new SystemTextJsonJobSerializer(MyJsonContext.Default)).");
}
