using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.SPI.Tests;
using CanKit.Core.Definitions;

namespace CanKit.Adapter.CANsub.Tests;

/// <summary>
/// Hardware tests: CAN1 and CAN2 of the CANsub at CANSUB_ADDRESS (hostname or IP) connected to each other.
/// </summary>
public class TestDataProvider : ITestDataProvider
{
    private static readonly string Address = Environment.GetEnvironmentVariable("CANSUB_ADDRESS") ?? "localhost";

    public IEnumerable<(string epA, string epB, bool isFd)> EndpointPairs { get; } =
        [($"cansub://{Address}/1", $"cansub://{Address}/2", true)];

    public IEnumerable<(ITestDataProvider.FilterMask[] filters, ITestDataProvider.FilterFrame[] frames, int exceptResult)> MaskFilterCases { get; } = [];

    public IEnumerable<(CanFrame frame, TimeSpan period, int count)> PeriodicCountCases { get; } = [];

    public IEnumerable<(CanFrame frame, TimeSpan period, float deviation)> PeriodicPeriodCases { get; } = [];

    public (int aBit, int dBit)? BaudRate { get; } = (500_000, 2_000_000);

    public Action<IBusInitOptionsConfigurator>? TestBusInitFunc { get; } = null;
}
