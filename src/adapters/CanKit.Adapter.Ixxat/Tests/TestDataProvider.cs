using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.SPI.Tests;
using CanKit.Core.Definitions;

namespace CanKit.Adapter.Ixxat.Tests;

public class TestDataProvider : ITestDataProvider
{
    public IEnumerable<(string epA, string epB, bool isFd)> EndpointPairs { get; } =
        [("ixxat://0/0", "ixxat://0/1", true)];

    /// <summary>Same cases as SocketCAN: AccMask bits set to 1 are compared.</summary>
    public IEnumerable<(ITestDataProvider.FilterMask[] filters, ITestDataProvider.FilterFrame[] frames, int exceptResult)> MaskFilterCases { get; } =
    [
        // 11-bit exact match
        ([new(AccCode: 0x123, AccMask: 0x7FF, Ide: 0)],
            [new(Id: 0x123, Ide: 0), new(Id: 0x124, Ide: 0), new(Id: 0x123, Ide: 1)], 1),
        // 11-bit, top 3 bits compared
        ([new(AccCode: 0x100, AccMask: 0x700, Ide: 0)],
            [new(Id: 0x100, Ide: 0), new(Id: 0x1AB, Ide: 0), new(Id: 0x200, Ide: 0), new(Id: 0x150, Ide: 1)], 2),
        // 29-bit exact match
        ([new(AccCode: 0x01ABCDE, AccMask: 0x1FFFFFFF, Ide: 1)],
            [new(Id: 0x01ABCDE, Ide: 1), new(Id: 0x01ABCDD, Ide: 1), new(Id: 0x01ABCDE, Ide: 0)], 1),
        // 29-bit block
        ([new(AccCode: 0x01ABC000, AccMask: 0x1FFF000, Ide: 1)],
            [new(Id: 0x01ABC123, Ide: 1), new(Id: 0x01ABCF00, Ide: 1), new(Id: 0x01ABD123, Ide: 1), new(Id: 0x01ABC123, Ide: 0)], 2),
        // two 11-bit filters
        ([new(AccCode: 0x055, AccMask: 0x7FF, Ide: 0), new(AccCode: 0x5AA, AccMask: 0x7FF, Ide: 0)],
            [new(Id: 0x055, Ide: 0), new(Id: 0x5AA, Ide: 0), new(Id: 0x123, Ide: 0), new(Id: 0x5AA, Ide: 1)], 2),
        // mask 0 accepts every ID of that type
        ([new(AccCode: 0, AccMask: 0, Ide: 0), new(AccCode: 0, AccMask: 0, Ide: 1)],
            [new(Id: 0x000, Ide: 0), new(Id: 0x7FF, Ide: 0), new(Id: 0x01ABCDE, Ide: 1), new(Id: 0x1FFFFFFF, Ide: 1)], 4)
    ];

    public IEnumerable<(CanFrame frame, TimeSpan period, int count)> PeriodicCountCases { get; } =
    [
        (CanFrame.Classic(0x501, new byte[] { 0x5, 0x1 }), TimeSpan.FromMilliseconds(5), 10),
        (CanFrame.Fd(0x501, new byte[] { 0x5, 0x1 }, true), TimeSpan.FromMilliseconds(5), 10),
        (CanFrame.Classic(0x1ABCDEFF, new byte[] { 0x5, 0x1 }, true), TimeSpan.FromMilliseconds(5), 10),
        (CanFrame.Fd(0x1ABCDEFF, new byte[] { 0x5, 0x1 }, true, false, true), TimeSpan.FromMilliseconds(5), 10)
    ];

    public IEnumerable<(CanFrame frame, TimeSpan period, float deviation)> PeriodicPeriodCases { get; } = [];

    public (int aBit, int dBit)? BaudRate { get; } = (500_000, 2_000_000);

    public Action<IBusInitOptionsConfigurator>? TestBusInitFunc { get; } = null;
}
