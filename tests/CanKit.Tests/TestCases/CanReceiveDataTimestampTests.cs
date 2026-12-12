using System;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using Xunit;

namespace CanKit.Tests.TestCases;

public class CanReceiveDataTimestampTests
{
    [Fact]
    public void Frame_Constructor_Defaults_To_Current_Utc_Time()
    {
        using var frame = CanFrame.Classic(0x123);
        var before = DateTime.UtcNow;
        var received = new CanReceiveData(frame);
        var after = DateTime.UtcNow;

        Assert.Equal(DateTimeKind.Utc, received.SystemTimestamp.Kind);
        Assert.InRange(received.SystemTimestamp, before, after);
        Assert.Equal(DateTimeKind.Utc, new CanReceiveDataView(received).SystemTimestamp.Kind);
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Utc)]
    public void Explicit_System_Timestamp_Is_Preserved_In_Data_And_View(DateTimeKind kind)
    {
        using var frame = CanFrame.Classic(0x123);
        var timestamp = new DateTime(2026, 1, 15, 12, 0, 0, kind);
        var received = new CanReceiveData(frame) { SystemTimestamp = timestamp };
        var view = new CanReceiveDataView(received);

        Assert.Equal(timestamp.Ticks, received.SystemTimestamp.Ticks);
        Assert.Equal(kind, received.SystemTimestamp.Kind);
        Assert.Equal(timestamp.Ticks, view.SystemTimestamp.Ticks);
        Assert.Equal(kind, view.SystemTimestamp.Kind);
    }
}
