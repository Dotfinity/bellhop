using Bellhop.Notifications;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// What a digest says compares by value: its counts, and its subjects as a sequence, ordinally, whatever list holds them,
/// so a digest read back from a store equals the one the store returned.
/// </summary>
public sealed class NotificationDigestTests
{
    private static readonly NotificationDigest Said = new() { SuppressedDeliveries = 6, SuppressedSubjects = 5, Subjects = ["s11", "s12", "s13", "s14", "s15"] };

    public static TheoryData<string, NotificationDigest> Different => new()
    {
        { "deliveries", Said with { SuppressedDeliveries = 7 } },
        { "subject count", Said with { SuppressedSubjects = 6 } },
        { "order", Said with { Subjects = ["s12", "s11", "s13", "s14", "s15"] } },
        { "case", Said with { Subjects = ["S11", "s12", "s13", "s14", "s15"] } },
        { "one fewer", Said with { Subjects = ["s11", "s12", "s13", "s14"] } },
        { "one more", Said with { Subjects = ["s11", "s12", "s13", "s14", "s15", "s16"] } },
        { "none", Said with { Subjects = [] } },
    };

    [Fact]
    [Trait("Req", "REQ-414")]
    public void TwoDigestsSayingTheSame_AreEqual_AndHashAlike_WhateverListHoldsTheirSubjects()
    {
        var copy = new NotificationDigest { SuppressedDeliveries = 6, SuppressedSubjects = 5, Subjects = new List<string> { "s11", "s12", "s13", "s14", "s15" } };

        copy.Should().Be(Said);
        (copy == Said).Should().BeTrue();
        copy.GetHashCode().Should().Be(Said.GetHashCode());
        new HashSet<NotificationDigest> { Said, copy }.Should().ContainSingle();
        Said.Equals(Said).Should().BeTrue();
    }

    [Theory]
    [Trait("Req", "REQ-414")]
    [MemberData(nameof(Different))]
    public void TwoDigestsThatDiffer_AreNotEqual(string difference, NotificationDigest other)
    {
        other.Should().NotBe(Said, "they differ in {0}", difference);
        (other != Said).Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    public void ADigest_IsNotEqualToNull_AndDeliveriesCompareTheirDigestsByValue()
    {
        Said.Equals(null).Should().BeFalse();
        var delivery = new NotificationDelivery
        {
            Id = 1,
            Rule = "dead-letters",
            Subject = NotificationDelivery.DigestSubject,
            State = NotificationDeliveryState.Pending,
            IsDigest = true,
            Digest = Said,
            CreatedAt = JobNode.Start,
            UpdatedAt = JobNode.Start,
            Node = "a1",
        };

        NotificationDigest same = new() { SuppressedDeliveries = 6, SuppressedSubjects = 5, Subjects = new List<string> { "s11", "s12", "s13", "s14", "s15" } };

        (delivery with { Digest = same }).Should().Be(delivery);
        (delivery with { Digest = null }).Should().NotBe(delivery);
    }
}
