namespace Bellhop.Tests.TestSupport;

/// <summary>Fails the test run when any test host leaked a canary secret.</summary>
public sealed class SecretScanFixture : IDisposable
{
    public void Dispose()
    {
        if (!SecretScan.Findings.IsEmpty)
        {
            throw new InvalidOperationException(
                $"{SecretScan.Findings.Count} secret(s) found in logs or start failures:{Environment.NewLine}" +
                string.Join(Environment.NewLine, SecretScan.Findings));
        }
    }
}
