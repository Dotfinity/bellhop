using System.Globalization;
using System.Text;

namespace Bellhop.Nodes;

/// <summary>
/// The id of this Bellhop node: what claims record as the lease owner and transitions as the node that made them.
/// </summary>
/// <remarks>
/// It is the machine name (the pod name in Kubernetes), the process id and a random suffix, such as
/// <c>web-7f9c:4312:3fa85f64</c>. The suffix tells apart two Bellhop instances in one process and a restarted process
/// that reuses an id. The application cannot set it, so two nodes never share one.
/// </remarks>
internal sealed class NodeIdentity
{
    private const int _maxMachineNameLength = 100;

    public NodeIdentity()
        : this(Environment.MachineName, Environment.ProcessId, Guid.NewGuid())
    {
    }

    internal NodeIdentity(string machineName, int processId, Guid instance)
    {
        Id = $"{Clean(machineName)}:{processId.ToString(CultureInfo.InvariantCulture)}:{instance.ToString("N")[..8]}";
    }

    public string Id { get; }

    public override string ToString() => Id;

    // A host name is plain ASCII, but nothing in the platform promises it; anything else would fail every store call.
    private static string Clean(string machineName)
    {
        var cleaned = new StringBuilder(Math.Min(machineName.Length, _maxMachineNameLength));
        foreach (var c in machineName)
        {
            if (cleaned.Length == _maxMachineNameLength)
            {
                break;
            }

            cleaned.Append(c is > ' ' and < '\u007f' ? c : '-');
        }

        return cleaned.Length == 0 ? "node" : cleaned.ToString();
    }
}
