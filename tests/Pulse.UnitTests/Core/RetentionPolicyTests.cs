using System.Globalization;
using Pulse.Core.Retention;

namespace Pulse.UnitTests.Core;

public sealed class RetentionPolicyTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(7, true)]
    [InlineData(30, true)]
    [InlineData(90, true)]
    [InlineData(0, false)]
    [InlineData(14, false)]
    [InlineData(365, false)]
    [InlineData(-7, false)]
    public void IsAllowed_AcceptsOnlyTheRetentionClasses(int days, bool expected) =>
        RetentionPolicy.IsAllowed(days).ShouldBe(expected);

    [Fact]
    public void DefaultDays_IsAnAllowedClass() =>
        RetentionPolicy.IsAllowed(RetentionPolicy.DefaultDays).ShouldBeTrue();

    [Theory]
    [InlineData(1, "2026-12-09")]
    [InlineData(7, "2026-12-03")]
    [InlineData(30, "2026-11-10")]
    public void OldestKeptDay_KeepsAtLeastTheFullRetentionPeriod(int days, string expected) =>
        RetentionPolicy.OldestKeptDay(new DateOnly(2026, 12, 10), days)
            .ShouldBe(DateOnly.Parse(expected, CultureInfo.InvariantCulture));

    [Fact]
    public void OldestKeptDay_RejectsUnknownPeriods() =>
        Should.Throw<ArgumentOutOfRangeException>(() => RetentionPolicy.OldestKeptDay(new DateOnly(2026, 12, 10), 14));
}
