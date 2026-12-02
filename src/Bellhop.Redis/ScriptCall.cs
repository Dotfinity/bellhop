using StackExchange.Redis;

namespace Bellhop.Redis;

/// <summary>
/// The KEYS and ARGV of one script call as the store builds them: each key once, by its position in KEYS, which the
/// arguments then name; and the arguments from ARGV[2] on, as ARGV[1] is the call's time.
/// </summary>
internal sealed class ScriptCall
{
    private readonly List<RedisKey> _keys = [];
    private readonly Dictionary<string, int> _positions = new(StringComparer.Ordinal);
    private readonly List<RedisValue> _arguments = [];

    public RedisKey[] Keys => [.. _keys];

    public RedisValue[] Arguments => [.. _arguments];

    /// <summary>The stamp of the generation part's arguments, for a script that reads the marker; null for any other.</summary>
    public RedisGenerationStamp? Generation { get; set; }

    /// <summary>The ARGV position the next argument takes.</summary>
    public int NextArgument => _arguments.Count + 2;

    /// <summary>The key's position in KEYS, from 1, adding it when it is not there yet.</summary>
    public int Key(RedisKey key)
    {
        var name = (string)key!;
        if (!_positions.TryGetValue(name, out var position))
        {
            _keys.Add(key);
            position = _keys.Count;
            _positions.Add(name, position);
        }

        return position;
    }

    /// <summary>Adds a key at the end of KEYS, even when it is there already: for a run of keys a script reads by offset.</summary>
    public int KeyAtEnd(RedisKey key)
    {
        _keys.Add(key);
        _positions.TryAdd((string)key!, _keys.Count);
        return _keys.Count;
    }

    /// <summary>Adds an argument; returns its ARGV position.</summary>
    public int Add(RedisValue value)
    {
        _arguments.Add(value);
        return _arguments.Count + 1;
    }

    /// <summary>Adds an integer argument as a decimal string; returns its ARGV position.</summary>
    public int Add(long value) => Add(RedisText.Integer(value));

    /// <summary>Sets an argument added earlier, by its ARGV position.</summary>
    public void Set(int position, RedisValue value) => _arguments[position - 2] = value;
}
