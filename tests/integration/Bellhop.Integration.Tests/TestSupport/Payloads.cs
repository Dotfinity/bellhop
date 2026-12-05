using Bellhop.Jobs;

namespace Bellhop.Tests.TestSupport;

internal static class Payloads
{
    /// <summary>The overhead of a BlobJob's payload: <c>{"Data":""}</c>.</summary>
    private const int _blobOverhead = 11;

    /// <summary>A BlobJob whose payload, as the default serializer writes it, is exactly <paramref name="bytes"/> UTF-8 bytes.</summary>
    public static BlobJob Blob(long bytes) => new(new string('x', checked((int)(bytes - _blobOverhead))));

    /// <summary>The id the in-memory store gives its <paramref name="n"/>th job, so a test can tell how many it stored.</summary>
    public static JobId NthId(long n) => new(n.ToString("D19", System.Globalization.CultureInfo.InvariantCulture));
}
