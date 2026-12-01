namespace Bellhop.Notifications;

/// <summary>
/// What a digest delivery says: the deliveries its rule's cap suppressed during one rule cooldown, and for which
/// subjects. Deliveries suppressed as duplicates within a subject's cooldown are not in it.
/// </summary>
public sealed record NotificationDigest
{
    /// <summary>The most subjects a digest lists.</summary>
    public const int MaxSubjects = 100;

    /// <summary>Gets how many deliveries the cap suppressed during the rule cooldown, at least 1.</summary>
    public required int SuppressedDeliveries { get; init; }

    /// <summary>Gets how many distinct subjects those deliveries were for.</summary>
    public required int SuppressedSubjects { get; init; }

    /// <summary>
    /// Gets the distinct subjects, in the order each was first suppressed: the first <see cref="MaxSubjects"/> of them.
    /// </summary>
    public required IReadOnlyList<string> Subjects { get; init; }

    /// <summary>Compares two digests by value, their subjects by sequence.</summary>
    /// <param name="other">The digest to compare with.</param>
    /// <returns>True when both say the same.</returns>
    public bool Equals(NotificationDigest? other) =>
        other is not null
        && SuppressedDeliveries == other.SuppressedDeliveries
        && SuppressedSubjects == other.SuppressedSubjects
        && (ReferenceEquals(Subjects, other.Subjects)
            || (Subjects is not null && other.Subjects is not null && Subjects.SequenceEqual(other.Subjects, StringComparer.Ordinal)));

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(SuppressedDeliveries);
        hash.Add(SuppressedSubjects);
        foreach (var subject in Subjects ?? [])
        {
            hash.Add(subject, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }
}
