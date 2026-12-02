using Pulse.Data.Partitions;

namespace Pulse.UnitTests.Data;

public sealed class PartitionNamingTests
{
    [Fact]
    public void ClassPartition_NamesTheRetentionClass() =>
        PartitionManager.ClassPartition("spans", 30).ShouldBe("spans_r30");

    [Fact]
    public void DailyPartition_UsesACompactSortableDate() =>
        PartitionManager.DailyPartition("traces", 7, new DateOnly(2026, 1, 5)).ShouldBe("traces_r7_20260105");

    [Fact]
    public void PartitionNames_FitPostgresIdentifierLimit() =>
        PartitionManager.DailyPartition("traces", 90, DateOnly.MaxValue).Length.ShouldBeLessThanOrEqualTo(63);

    [Fact]
    public void Changes_ReportWhetherARunWasSkipped()
    {
        PartitionChanges.Skipped.WasSkipped.ShouldBeTrue();
        new PartitionChanges(0, 0).WasSkipped.ShouldBeFalse();
    }
}
