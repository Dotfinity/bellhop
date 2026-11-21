using System.Globalization;
using System.Text;

namespace Bellhop.Storage;

/// <summary>
/// What a store keeps for the result of a job's last success: the serialized result, or the mark that it was larger than
/// <see cref="BellhopOptions.ResultSizeLimit"/> and so was dropped. Equal when they hold the same thing.
/// </summary>
/// <remarks>Its text form gives the size alone, never the result, which is application data that ends up in logs.</remarks>
public sealed record StoredResult
{
    private StoredResult(string? json, long size)
    {
        Json = json;
        Size = size;
    }

    /// <summary>Gets the serialized result, a JSON document; null when the result was dropped for size.</summary>
    public string? Json { get; }

    /// <summary>Gets the serialized result's size in UTF-8 bytes, also when it was dropped.</summary>
    public long Size { get; }

    /// <summary>Gets whether the result was larger than the limit, so only this mark was kept.</summary>
    public bool DroppedForSize => Json is null;

    /// <summary>A serialized result, kept whole.</summary>
    /// <param name="json">The serialized result.</param>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="json"/> is empty or white space, or holds a NUL character or an unpaired surrogate, which no store
    /// can keep. The message gives the position, never the text.
    /// </exception>
    public static StoredResult Of(string json)
    {
        StoreText.Validate(json, int.MaxValue, allowBlank: false, nameof(json));
        return new StoredResult(json, Encoding.UTF8.GetByteCount(json));
    }

    /// <summary>The mark of a result that was dropped for its size.</summary>
    /// <param name="size">The dropped result's size in UTF-8 bytes.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is less than 1.</exception>
    public static StoredResult Dropped(long size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        return new StoredResult(null, size);
    }

    /// <summary>The size, and whether the result was dropped; never the result itself.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"StoredResult {{ Size = {Size}, DroppedForSize = {DroppedForSize} }}");
}
