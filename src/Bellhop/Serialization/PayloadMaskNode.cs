using System.Text.Json.Serialization.Metadata;

namespace Bellhop.Serialization;

/// <summary>
/// What a payload mask knows of one type, read from its System.Text.Json metadata: the JSON names of its sensitive
/// members, the types of its other members, and the type of its elements or dictionary values. A polymorphic type's
/// derived types are its alternatives, which apply to the same JSON value.
/// </summary>
/// <remarks>Built and linked by <see cref="PayloadMasks"/>, then only read, from any thread.</remarks>
internal sealed class PayloadMaskNode(JsonTypeInfoKind kind)
{
    private readonly HashSet<string> _sensitive = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<PayloadMaskNode>> _members = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PayloadMaskNode> _alternatives = [];

    /// <summary>Whether the JSON value is an object of members, an array of elements or an object of dictionary values.</summary>
    public JsonTypeInfoKind Kind { get; } = kind;

    /// <summary>The type of every element of an enumerable, or of every value of a dictionary.</summary>
    public PayloadMaskNode? Items { get; set; }

    /// <summary>Whether a sensitive member is reachable from this type, so its JSON has anything to mask.</summary>
    public bool Reaches { get; private set; }

    /// <summary>
    /// Whether the type's [JsonExtensionData] member is sensitive: its entries are members of this type's own JSON object,
    /// under names the type does not declare, so no name tells them apart.
    /// </summary>
    public bool HasSensitiveExtensionData { get; set; }

    public void AddSensitive(string name) => _sensitive.Add(name);

    public void AddMember(string name, PayloadMaskNode node)
    {
        if (!_members.TryGetValue(name, out var nodes))
        {
            _members[name] = nodes = [];
        }

        nodes.Add(node);
    }

    public void AddAlternative(PayloadMaskNode node) => _alternatives.Add(node);

    /// <summary>Whether a member with this JSON name, in any letter case, is sensitive in this type.</summary>
    public bool IsSensitive(string name) => _sensitive.Contains(name);

    /// <summary>Adds the types of the members with this JSON name, in any letter case, that reach a sensitive member.</summary>
    public void CollectMembers(string name, List<PayloadMaskNode> into)
    {
        if (_members.TryGetValue(name, out var nodes))
        {
            foreach (var node in nodes)
            {
                if (node.Reaches)
                {
                    into.Add(node);
                }
            }
        }
    }

    /// <summary>Adds this type and, transitively, its alternatives that reach a sensitive member, each once.</summary>
    public void Expand(List<PayloadMaskNode> into)
    {
        if (!Reaches || into.Contains(this))
        {
            return;
        }

        into.Add(this);
        foreach (var alternative in _alternatives)
        {
            alternative.Expand(into);
        }
    }

    /// <summary>
    /// Marks every node from which a sensitive member is reachable, repeating until nothing changes, so types that refer
    /// to each other are judged by the whole cycle.
    /// </summary>
    public static void MarkReaching(IReadOnlyCollection<PayloadMaskNode> nodes)
    {
        bool changed;
        do
        {
            changed = false;
            foreach (var node in nodes)
            {
                if (!node.Reaches && node.ReachesNow())
                {
                    node.Reaches = true;
                    changed = true;
                }
            }
        }
        while (changed);
    }

    private bool ReachesNow() =>
        _sensitive.Count > 0
        || Items is { Reaches: true }
        || _alternatives.Exists(static n => n.Reaches)
        || _members.Values.Any(static nodes => nodes.Exists(static n => n.Reaches));
}
