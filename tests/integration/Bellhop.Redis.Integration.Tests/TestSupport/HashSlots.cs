using System.Text;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Redis Cluster's key hashing, written from the Cluster specification so the tests do not take the store's own word for
/// it: a key's hash tag is the text between its first <c>{</c> and the first <c>}</c> after it, when not empty, else the
/// whole key; its slot is CRC16-XMODEM of the tag modulo 16384.
/// </summary>
internal static class HashSlots
{
    public const int Count = 16384;

    public static string Tag(string key)
    {
        var open = key.IndexOf('{', StringComparison.Ordinal);
        if (open < 0)
        {
            return key;
        }

        var close = key.IndexOf('}', open + 1);
        return close < 0 || close == open + 1 ? key : key[(open + 1)..close];
    }

    public static int Slot(string key) => Crc16(Encoding.UTF8.GetBytes(Tag(key))) % Count;

    /// <summary>CRC16-CCITT as XMODEM computes it: polynomial 0x1021, initial value 0.</summary>
    public static int Crc16(byte[] data)
    {
        var crc = 0;
        foreach (var b in data)
        {
            crc ^= b << 8;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1;
                crc &= 0xFFFF;
            }
        }

        return crc;
    }
}
