#if FAKE
using System.Reflection;
using System.Threading.Tasks;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Adapter.ControlCAN;
using CanKit.Core;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

/// <summary>
/// Buses on different channels of one ControlCAN device share one open device, also when they
/// open or close at the same time.
/// </summary>
public class ControlCanDeviceMultiplexerTests
{
    // Dedicated fake device, not used by other tests.
    private const uint DevType = 4; // VCI_USBCAN2
    private const uint DevIndex = 7;
    private const string Ch0 = "controlcan://VCI_USBCAN2?index=7#ch0";
    private const string Ch1 = "controlcan://VCI_USBCAN2?index=7#ch1";

    public ControlCanDeviceMultiplexerTests()
    {
        // Keep the fake device's counters across closes.
        InvokeNative("PreserveRangeTablesOnClose", DevType, DevIndex, true);
    }

    [Fact]
    public void Parallel_First_Opens_Share_One_Open_Device()
    {
        // The interleaving is timing dependent, so repeat it.
        for (var i = 0; i < 50; i++)
        {
            var opensBefore = OpenCount();
            ICanBus? first = null;
            ICanBus? second = null;
            Parallel.Invoke(
                () => first = CanBus.Open(Ch0, Configure),
                () => second = CanBus.Open(Ch1, Configure));

            try
            {
                OpenCount().Should().Be(opensBefore + 1, "both buses must use the same open device");
                IsStarted(0).Should().BeTrue();
                IsStarted(1).Should().BeTrue();
            }
            finally
            {
                first?.Dispose();
                second?.Dispose();
            }
        }
    }

    [Fact]
    public void Opening_While_The_Last_Bus_Closes_Gets_An_Open_Device()
    {
        for (var i = 0; i < 100; i++)
        {
            var old = CanBus.Open(Ch0, Configure);
            ICanBus? fresh = null;

            Parallel.Invoke(
                () => old.Dispose(),
                () => fresh = CanBus.Open(Ch1, Configure));

            using (fresh)
            {
                IsStarted(1).Should().BeTrue("the new bus must not get the device that is being closed");
            }
        }
    }

    private static void Configure(IBusInitOptionsConfigurator cfg)
        => cfg.SetProtocolMode(CanProtocolMode.Can20).Baud(500_000);

    private static int OpenCount() => (int)InvokeNative("OpenCount", DevType, DevIndex)!;

    private static bool IsStarted(uint channel) => (bool)InvokeNative("IsStarted", DevType, DevIndex, channel)!;

    private static object? InvokeNative(string method, params object[] args)
        => typeof(ControlCanBus).Assembly.GetType("CanKit.Adapter.ControlCAN.Native.ControlCAN", true)!
            .GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);
}
#endif
