using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.TestSupport;

/// <summary>Records when the node's options are first validated; it accepts every value.</summary>
internal sealed class RecordingValidator(ConcurrentQueue<string> events) : IValidateOptions<BellhopOptions>
{
    private int _validated;

    public ValidateOptionsResult Validate(string? name, BellhopOptions options)
    {
        if (Interlocked.Exchange(ref _validated, 1) == 0)
        {
            events.Enqueue("options validated");
        }

        return ValidateOptionsResult.Success;
    }
}
