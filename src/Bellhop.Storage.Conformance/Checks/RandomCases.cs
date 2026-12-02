namespace Bellhop.Storage.Conformance.Checks;

/// <summary>Seeded random cases, so a failure names the seed that reproduces it.</summary>
internal static class RandomCases
{
    public static void ForAll(int cases, Action<Random> check, int firstSeed = 1)
    {
        for (var seed = firstSeed; seed < firstSeed + cases; seed++)
        {
            try
            {
                check(new Random(seed));
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Property failed for seed {seed}: {exception.Message}", exception);
            }
        }
    }

    public static async Task ForAllAsync(int cases, Func<Random, Task> check, int firstSeed = 1)
    {
        for (var seed = firstSeed; seed < firstSeed + cases; seed++)
        {
            try
            {
                await check(new Random(seed));
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Property failed for seed {seed}: {exception.Message}", exception);
            }
        }
    }

    public static T Pick<T>(this Random random, IReadOnlyList<T> items) => items[random.Next(items.Count)];

    public static bool Chance(this Random random) => random.Next(2) == 0;
}
