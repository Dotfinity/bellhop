using Bellhop.Notifications;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// What a digest says compares by value: its counts, and its subjects as a sequence, ordinally, whatever list holds them,
/// so a digest read back from a store equals the one the store returned.
/// </summary>
public sealed class NotificationDigestTests
{
    private static readonly NotificationDigest _said = new() { SuppressedDeliveries = 6, SuppressedSubjects = 5, Subjects = ["s11", "s12", "s13", "s14", "s15"] };

    public static TheoryData<string, NotificationDigest> Different => new()
    {
        { "deliveries", _said with { SuppressedDeliveries = 7 } },
        { "subject count", _said with { SuppressedSubjects = 6 } },
        { "order", _said with { Subjects = ["s12", "s11", "s13", "s14", "s15"] } },
        { "case", _said with { Subjects = ["S11", "s12", "s13", "s14", "s15"] } },
        { "one fewer", _said with { Subjects = ["s11", "s12", "s13", "s14"] } },
        { "one more", _said with { Subjects = ["s11", "s12", "s13", "s14", "s15", "s16"] } },
        { "none", _said with { Subjects = [] } },
    };

    [Fact]
    [Trait("Req", "REQ-414")]
    public void TwoDigestsSayingTheSame_AreEqual_AndHashAlike_WhateverListHoldsTheirSubjects()
    {
        var copy = new NotificationDigest { SuppressedDeliveries = 6, SuppressedSubjects = 5, Subjects = new List<string> { "s11", "s12", "s13", "s14", "s15" } };

        copy.Should().Be(_said);
        (copy == _said).Should().BeTrue();
        copy.GetHashCode().Should().Be(_said.GetHashCode());
        new HashSet<NotificationDigest> { _said, copy }.Should().ContainSingle();
        _said.Equals(_said).Should().BeTrue();
    }

    [Theory]
    [Trait("Req", "REQ-414")]
    [MemberData(nameof(Different))]
    public void TwoDigestsThatDiffer_AreNotEqual(string difference, NotificationDigest other)
    {
        other.Should().NotBe(_said, "they differ in {0}", difference);
        (other != _said).Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    public void ADigest_IsNotEqualToNull_AndDeliveriesCompareTheirDigestsByValue()
    {
        _said.Equals(null).Should().BeFalse();
        var delivery = new NotificationDelivery
        {
            Id = 1,
            Rule = "dead-letters",
            Subject = NotificationDelivery.DigestSubject,
            State = NotificationDeliveryState.Pending,
            IsDigest = true,
            Digest = _said,
            CreatedAt = ConformanceTime.Start,
            UpdatedAt = ConformanceTime.Start,
            Node = "a1",
        };

        NotificationDigest same = new() { SuppressedDeliveries = 6, SuppressedSubjects = 5, Subjects = new List<string> { "s11", "s12", "s13", "s14", "s15" } };

        (delivery with { Digest = same }).Should().Be(delivery);
        (delivery with { Digest = null }).Should().NotBe(delivery);
    }
}
