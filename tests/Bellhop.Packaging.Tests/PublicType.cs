namespace Bellhop.Packaging.Tests;

public sealed record PublicType(string Namespace, string Name, bool IsStaticClass)
{
    public override string ToString() => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
}
