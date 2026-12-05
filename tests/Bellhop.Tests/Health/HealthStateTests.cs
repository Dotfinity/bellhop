using Bellhop.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Bellhop.Tests.Health;

/// <summary>
/// The node's health moved on one run at a time, by whether a check that reports Unhealthy failed and whether a
/// threshold that reports Degraded was exceeded on that run.
/// </summary>
public sealed class HealthStateTests
{
    private const int _defaults = 3;

    // One run's outcome: a check that reports Unhealthy failed, a threshold was exceeded, or every check passed.
    private static readonly (bool Unhealthy, bool Degraded) _pass = (false, false);
    private static readonly (bool Unhealthy, bool Degraded) _threshold = (false, true);
    private static readonly (bool Unhealthy, bool Degraded) _failing = (true, false);

    [Fact]
    [Trait("Req", "REQ-35")]
    public void NodeThatHasJustStarted_IsUnhealthy_WithNoPassingRun() =>
        HealthState.Initial.Should().Be(new HealthState(HealthStatus.Unhealthy, 0));

    [Fact]
    [Trait("Req", "REQ-50")]
    [Trait("Req", "REQ-35")]
    [Trait("Req", "REQ-58")]
    public void DefaultPasses_FromStart_ReportDegradedThenHealthyOnTheThirdPassingRun_CountingTheRunThatLeftUnhealthy() =>
        Run(HealthState.Initial, _defaults, _pass, _pass, _pass, _pass).Should().Equal(
            HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy, HealthStatus.Healthy);

    [Theory]
    [Trait("Req", "REQ-50")]
    [Trait("Req", "REQ-35")]
    [InlineData(true)]
    [InlineData(false)]
    public void CheckFailingOnTheSecondPassingRun_StartsTheCountAgain(bool unhealthy)
    {
        var second = unhealthy ? _failing : _threshold;

        var statuses = Run(HealthState.Initial, _defaults, _pass, second, _pass, _pass, _pass, _pass);

        statuses.Should().Equal(
            HealthStatus.Degraded,
            unhealthy ? HealthStatus.Unhealthy : HealthStatus.Degraded,
            HealthStatus.Degraded,
            HealthStatus.Degraded,
            HealthStatus.Healthy,
            HealthStatus.Healthy);
    }

    [Fact]
    [Trait("Req", "REQ-50")]
    [Trait("Req", "REQ-35")]
    public void FivePassesConfigured_NeedsFivePassingRunsInARow() =>
        Run(HealthState.Initial, 5, _pass, _pass, _pass, _pass, _pass).Should().Equal(
            HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy);

    [Fact]
    [Trait("Req", "REQ-35")]
    [Trait("Req", "REQ-58")]
    public void OnePassConfigured_StillGoesFromUnhealthyThroughDegraded() =>
        Run(HealthState.Initial, 1, _pass, _pass).Should().Equal(HealthStatus.Degraded, HealthStatus.Healthy);

    [Theory]
    [Trait("Req", "REQ-30")]
    [Trait("Req", "REQ-31")]
    [Trait("Req", "REQ-32")]
    [Trait("Req", "REQ-33")]
    [Trait("Req", "REQ-44")]
    [Trait("Req", "REQ-34")]
    [InlineData(HealthStatus.Healthy, false)]
    [InlineData(HealthStatus.Healthy, true)]
    [InlineData(HealthStatus.Degraded, false)]
    [InlineData(HealthStatus.Degraded, true)]
    [InlineData(HealthStatus.Unhealthy, false)]
    [InlineData(HealthStatus.Unhealthy, true)]
    public void CheckThatReportsUnhealthyFailing_ReportsUnhealthy_WithTheCountStartedAgain_WhateverTheThresholds(
        HealthStatus status, bool degraded)
    {
        var state = new HealthState(status, status == HealthStatus.Unhealthy ? 0 : 2);

        state.Next(unhealthy: true, degraded, _defaults).Should().Be(new HealthState(HealthStatus.Unhealthy, 0));
    }

    [Theory]
    [Trait("Req", "REQ-34")]
    [Trait("Req", "REQ-35")]
    [InlineData(HealthStatus.Healthy)]
    [InlineData(HealthStatus.Degraded)]
    public void ThresholdExceeded_WithNoUnhealthyCheckFailing_ReportsDegraded_AndTheRunIsNotAPass(HealthStatus status)
    {
        var state = new HealthState(status, 2);

        state.Next(unhealthy: false, degraded: true, _defaults).Should().Be(new HealthState(HealthStatus.Degraded, 0));
    }

    [Theory]
    [Trait("Req", "REQ-58")]
    [Trait("Req", "REQ-35")]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void UnhealthyNode_WhoseUnhealthyChecksPass_ReportsDegraded_CountingThePassOnlyWithoutAThreshold(bool degraded, int passes) =>
        HealthState.Initial.Next(unhealthy: false, degraded, _defaults).Should().Be(new HealthState(HealthStatus.Degraded, passes));

    [Fact]
    [Trait("Req", "REQ-34")]
    public void HealthyNode_WithEveryCheckPassing_StaysHealthy() =>
        new HealthState(HealthStatus.Healthy, _defaults).Next(unhealthy: false, degraded: false, _defaults)
            .Should().Be(new HealthState(HealthStatus.Healthy, _defaults));

    [Fact]
    [Trait("Req", "REQ-35")]
    [Trait("Req", "REQ-58")]
    [Trait("Req", "REQ-34")]
    [Trait("Req", "REQ-50")]
    public void OverRandomRunOutcomes_HealthyOnlyAfterEnoughPassesInARow_AndUnhealthyIsNeverFollowedByHealthy()
    {
        RandomCases.ForAll(500, random =>
        {
            var needed = random.Next(1, 7);
            var state = HealthState.Initial;
            var passesInARow = 0;
            var wasUnhealthy = true;
            for (var run = 0; run < 60; run++)
            {
                var unhealthy = random.Next(5) == 0;
                var degraded = !unhealthy && random.Next(4) == 0;
                var previous = state;

                state = state.Next(unhealthy, degraded, needed);

                passesInARow = unhealthy || degraded ? 0 : passesInARow + 1;
                var context = $"run {run} with {needed} passes needed, from {previous}, unhealthy {unhealthy}, degraded {degraded}";
                (state.Status == HealthStatus.Unhealthy).Should().Be(unhealthy, context);
                if (degraded)
                {
                    state.Status.Should().Be(HealthStatus.Degraded, context);
                }

                if (state.Status == HealthStatus.Healthy)
                {
                    passesInARow.Should().BeGreaterThanOrEqualTo(needed, context);
                    previous.Status.Should().NotBe(HealthStatus.Unhealthy, context);
                }
                else if (!unhealthy && !degraded && !wasUnhealthy && passesInARow >= needed)
                {
                    state.Status.Should().Be(HealthStatus.Healthy, $"{context}: every check passed on the last {needed} runs");
                }

                wasUnhealthy = state.Status == HealthStatus.Unhealthy;
            }
        });
    }

    private static List<HealthStatus> Run(HealthState state, int healthyAfterPasses, params (bool Unhealthy, bool Degraded)[] runs)
    {
        var statuses = new List<HealthStatus>();
        foreach (var (unhealthy, degraded) in runs)
        {
            state = state.Next(unhealthy, degraded, healthyAfterPasses);
            statuses.Add(state.Status);
        }

        return statuses;
    }
}
