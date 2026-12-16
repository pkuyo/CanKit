using System;
using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Abstractions.SPI.Common;
using CanKit.Abstractions.SPI.Factories;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Adapter.Virtual;
using CanKit.Core;
using CanKit.Core.Definitions;
using CanKit.Core.Registry;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

public class CanBusOpenDisposesDeviceOnFailureTests
{
    private static readonly DeviceType TestDeviceType = DeviceType.Register("CanKit.Tests.BusCreationFailure");

    [Fact]
    public void Open_Disposes_Device_When_Bus_Factory_Throws()
    {
        var factory = new ThrowingBusFactory();
        CanRegistry.Registry.RegisterProvider(new TestProvider(factory));

        Action open = () => CanBus.Open(TestDeviceType);

        open.Should().Throw<InvalidOperationException>();
        factory.Device!.DisposeCount.Should().Be(1);
    }

    private sealed class TestProvider(ThrowingBusFactory factory) : ICanModelProvider
    {
        public DeviceType DeviceType => TestDeviceType;
        public CanFeature StaticFeatures => CanFeature.CanClassic;
        public ICanFactory Factory => factory;

        public (IDeviceOptions, IDeviceInitOptionsConfigurator) GetDeviceOptions()
        {
            var options = new NullDeviceOptions(this);
            var configurator = new NullDeviceInitOptionsConfigurator();
            configurator.Init(options);
            return (options, configurator);
        }

        public (IBusOptions, IBusInitOptionsConfigurator) GetChannelOptions()
        {
            var options = new VirtualBusOptions(this);
            var configurator = new VirtualBusInitConfigurator();
            configurator.Init(options);
            return (options, configurator);
        }
    }

    private sealed class ThrowingBusFactory : ICanFactory
    {
        public TrackingDevice? Device { get; private set; }

        public ICanDevice CreateDevice(IDeviceOptions options)
        {
            Device = new TrackingDevice(options);
            return Device;
        }

        public ICanBus CreateBus(ICanDevice device, IBusOptions options, ITransceiver transceiver,
            ICanModelProvider provider)
            => throw new InvalidOperationException("Bus creation failed.");

        public ITransceiver CreateTransceivers(IDeviceRTOptionsConfigurator deviceOptions,
            IBusInitOptionsConfigurator busOptions)
            => new VirtualFactory().CreateTransceivers(deviceOptions, busOptions);

        public bool Support(DeviceType deviceType) => deviceType == TestDeviceType;
    }

    private sealed class TrackingDevice(IDeviceOptions options) : ICanDevice
    {
        private readonly NullDevice<NullDeviceOptions> _inner = new(options);

        public IDeviceRTOptionsConfigurator Options => _inner.Options;
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
            _inner.Dispose();
        }
    }
}
