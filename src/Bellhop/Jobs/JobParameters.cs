using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Bellhop.Serialization;
using Bellhop.Storage;

namespace Bellhop.Jobs;

/// <summary>
/// The typed per-job parameters of a job: values stored with the job under a key, read and set by execution
/// middleware and the handler through the same instance.
/// </summary>
/// <remarks>
/// <para>
/// Each value is written by the registered <see cref="IJobSerializer"/> as a JSON document when it is set, and read back
/// through it, so <see cref="Get{T}"/> returns what the next attempt would read, not the instance that was set. A
/// trimmed or Native AOT application includes the parameter types in its serializer's context.
/// </para>
/// <para>
/// Values set during an execution are stored with the job by the write that records the attempt's outcome. A value set
/// after the execution ended is not stored. Safe to use from several threads at once.
/// </para>
/// </remarks>
public sealed class JobParameters
{
    /// <summary>The longest key, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxKeyLength = 200;

    /// <summary>
    /// The key of the parameter that holds the principal name of the operator who launched the job from the dashboard's
    /// launch page, a JSON string written by the node's serializer, such as <c>"apikey:deploy-bot"</c>. Enqueue
    /// middleware sees it on <see cref="EnqueueContext.Parameters"/>. A job created any other way does not have it.
    /// </summary>
    public const string LaunchedByKey = "Bellhop.LaunchedBy";

    internal static readonly IReadOnlyDictionary<string, string> None = ReadOnlyDictionary<string, string>.Empty;

    private const string _nullJson = "null";

    private readonly Lock _gate = new();
    private IJobSerializer? _serializer;
    private readonly Dictionary<string, string> _values;
    private bool _changed;

    /// <param name="serializer">The serializer; the default one, created on first use, when null.</param>
    /// <param name="stored">The parameters stored with the job.</param>
    internal JobParameters(IJobSerializer? serializer, IReadOnlyDictionary<string, string> stored)
    {
        _serializer = serializer;
        _values = new Dictionary<string, string>(stored, StringComparer.Ordinal);
    }

    /// <summary>Reads a parameter.</summary>
    /// <typeparam name="T">The type to read the value as.</typeparam>
    /// <param name="key">The parameter's key.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="KeyNotFoundException">The job has no parameter with the key.</exception>
    /// <exception cref="InvalidOperationException">The stored value cannot be read as <typeparamref name="T"/>.</exception>
    public T Get<T>(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!TryGet<T>(key, out var value))
        {
            throw new KeyNotFoundException($"The job has no parameter {Quote(key)}.");
        }

        return value;
    }

    /// <summary>Reads a parameter if the job has one with the key.</summary>
    /// <typeparam name="T">The type to read the value as.</typeparam>
    /// <param name="key">The parameter's key.</param>
    /// <param name="value">The value, or the default of <typeparamref name="T"/> when there is none.</param>
    /// <returns>True when the job has a parameter with the key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The stored value cannot be read as <typeparamref name="T"/>.</exception>
    public bool TryGet<T>(string key, [MaybeNullWhen(false)] out T value)
    {
        ArgumentNullException.ThrowIfNull(key);
        string? json;
        lock (_gate)
        {
            _values.TryGetValue(key, out json);
        }

        if (json is null)
        {
            value = default;
            return false;
        }

        var serializer = Serializer;
        object? read;
        try
        {
            read = serializer.Deserialize(json, typeof(T));
        }
        catch (Exception exception)
        {
#pragma warning disable MA0054 // The caught exception's message can carry stored data; Describe keeps only its type and position.
            throw new InvalidOperationException(
                $"The parameter {Quote(key)} could not be read as {typeof(T).FullName} by {serializer.GetType().FullName}: {JobPayloads.Describe(exception)}.");
#pragma warning restore MA0054
        }

        switch (read)
        {
            case T typed:
                value = typed;
                return true;
            case null when default(T) is null:
                value = default!;
                return true;
            default:
                var actual = read is null ? "null" : $"a {read.GetType().FullName}";
                throw new InvalidOperationException(
                    $"{serializer.GetType().FullName} read the parameter {Quote(key)} as {actual}, not a {typeof(T).FullName}.");
        }
    }

    /// <summary>Sets a parameter, replacing any value the key had.</summary>
    /// <typeparam name="T">The value's type, which the value is written as.</typeparam>
    /// <param name="key">
    /// The parameter's key: 1 to <see cref="MaxKeyLength"/> characters, with no control character and no white space at
    /// either end.
    /// </param>
    /// <param name="value">The value; null is stored as JSON null.</param>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException">The key is not valid, or the serializer cannot write the value.</exception>
    public void Set<T>(string key, T value)
    {
        RequireKey(key, nameof(key));
        var json = value is null ? _nullJson : Write(key, value, typeof(T));
        lock (_gate)
        {
            _values[key] = json;
            _changed = true;
        }
    }

    // Created on first use, so a test context whose job sets no parameter needs no reflection-based serializer.
    private IJobSerializer Serializer => _serializer ??= DefaultJobSerializer.Create();

    /// <summary>The parameters as they are now, or null when nothing was set since the execution started.</summary>
    internal IReadOnlyDictionary<string, string>? TakeChanges()
    {
        lock (_gate)
        {
            return _changed ? new Dictionary<string, string>(_values, StringComparer.Ordinal).AsReadOnly() : null;
        }
    }

    /// <summary>Why a key cannot be stored, or null when it can. It never quotes the key.</summary>
    internal static string? FindKeyProblem(string key) => NewJob.FindIdentifierProblem(key, MaxKeyLength);

    /// <summary>Why a stored value cannot be stored, or null when it can. It never quotes the value.</summary>
    internal static string? FindValueProblem(string value) => StoreText.FindProblem(value, int.MaxValue, allowBlank: false);

    private static void RequireKey(string key, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(key, parameterName);
        if (FindKeyProblem(key) is { } problem)
        {
            throw new ArgumentException($"The parameter key is not valid. {problem}", parameterName);
        }
    }

    private string Write(string key, object value, Type type)
    {
        var serializer = Serializer;
        string? json;
        try
        {
            json = serializer.Serialize(value, type);
        }
        catch (Exception exception)
        {
#pragma warning disable MA0054 // The caught exception's message can carry stored data; Describe keeps only its type and position.
            throw new ArgumentException(
                $"The value of parameter {Quote(key)} could not be written as {type.FullName} by {serializer.GetType().FullName}: {JobPayloads.Describe(exception)}.",
                nameof(value));
#pragma warning restore MA0054
        }

        if ((json is null ? "The serializer returned null." : FindValueProblem(json)) is { } problem)
        {
            throw new ArgumentException(
                $"{serializer.GetType().FullName} wrote the value of parameter {Quote(key)} as text no store can keep. {problem}",
                nameof(value));
        }

        return json!;
    }

    // A key that could never be stored may hold control characters, so it is not quoted.
    private static string Quote(string key) => FindKeyProblem(key) is null ? $"\"{key}\"" : "with an invalid key";
}
