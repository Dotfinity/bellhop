namespace Bellhop.Packaging.Tests.PublicApi;

public sealed record PublicType(string Namespace, string Name, bool IsStaticClass)
{
    public override string ToString() => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
}
