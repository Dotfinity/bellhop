using System.Globalization;
using System.Text;

namespace Bellhop.Analyzers.Tests.TestSupport;

/// <summary>
/// Schedule texts for the property that the analyzer and the parser agree: valid 5- and 6-field cron expressions and
/// intervals with a few mutations each, near-cron field soup, and random strings.
/// </summary>
public static class ScheduleLiterals
{
    private const string _alphabet = "0123456789*/-, \t@everyMONsunJANdec.:LW?#\"\\é";

    private static readonly string[] _valid =
    [
        "* * * * *",
        "0 3 * * *",
        "*/15 * * * *",
        "0 9-17 * * MON-FRI",
        "30 0 3 * * *",
        "*/20 * * * * *",
        "0 0 1,15 * *",
        "0 0 29 2 *",
        "0 12 * JAN-MAR SUN",
        "15 10 1-7 * 1",
        "0 0 * * 7",
        "5/10 2/3 * * *",
        "@every 00:15:00",
        "@every 1.00:00:00",
        "@every 00:00:01",
    ];

    private static readonly string[] _fields =
    ["*", "0", "7", "12", "23", "29", "30", "31", "59", "60", "99", "*/5", "*/0", "1-5", "5-1", "1,2,3", "MON", "jan", "SUN-SAT", "2/3", "", "-", "/", "1-", "*/", "1--2"];

    public static string Next(Random random) => random.Next(10) switch
    {
        < 6 => Mutate(_valid[random.Next(_valid.Length)], random),
        < 8 => FieldSoup(random),
        _ => RandomText(random),
    };

    private static string Mutate(string text, Random random)
    {
        var mutations = random.Next(4);
        for (var mutation = 0; mutation < mutations; mutation++)
        {
            text = random.Next(6) switch
            {
                0 when text.Length > 0 => text.Remove(random.Next(text.Length), 1),
                1 => text.Insert(random.Next(text.Length + 1), _alphabet[random.Next(_alphabet.Length)].ToString()),
                2 when text.Length > 0 => Replace(text, random.Next(text.Length), _alphabet[random.Next(_alphabet.Length)]),
                3 => ReplaceField(text, random),
                4 => text + " " + _fields[random.Next(_fields.Length)],
                _ => DropField(text, random),
            };
        }

        return text;
    }

    private static string FieldSoup(Random random)
    {
        var count = random.Next(4, 8);
        return string.Join(random.Next(5) == 0 ? "\t" : " ", Enumerable.Range(0, count).Select(_ => _fields[random.Next(_fields.Length)]));
    }

    private static string RandomText(Random random)
    {
        var text = new StringBuilder();
        var length = random.Next(21);
        for (var i = 0; i < length; i++)
        {
            text.Append(random.Next(8) == 0 ? (char)random.Next(0x20, 0x3000) : _alphabet[random.Next(_alphabet.Length)]);
        }

        return text.ToString();
    }

    private static string Replace(string text, int index, char c) => text[..index] + c + text[(index + 1)..];

    private static string ReplaceField(string text, Random random)
    {
        var fields = text.Split(' ');
        fields[random.Next(fields.Length)] = random.Next(3) == 0
            ? random.Next(100).ToString(CultureInfo.InvariantCulture)
            : _fields[random.Next(_fields.Length)];
        return string.Join(' ', fields);
    }

    private static string DropField(string text, Random random)
    {
        var fields = text.Split(' ').ToList();
        fields.RemoveAt(random.Next(fields.Count));
        return string.Join(' ', fields);
    }
}
