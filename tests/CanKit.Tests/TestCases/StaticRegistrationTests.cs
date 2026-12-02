using System;
using CanKit.Abstractions.SPI.Registry.Core;
using CanKit.Core.Registry;
using FluentAssertions;
using Xunit;

namespace CanKit.Tests.TestCases;

public class StaticRegistrationTests
{
    [Theory]
    [InlineData("ControlCAN")]
    [InlineData("KVASER")]
    [InlineData("PCAN")]
    [InlineData("SocketCAN")]
    [InlineData("VECTOR")]
    [InlineData("Virtual")]
    [InlineData("Zlg")]
    public void AllAdapters_AreRegistered_ViaStaticRegistration(string factoryId)
    {
        CanRegistry.Registry.Factory(factoryId).Should().NotBeNull();
    }

    [Fact]
    public void AdapterRegister_IsIdempotent_AfterRegistryInitialization()
    {
        _ = CanRegistry.Registry;

        Action repeat = () =>
        {
            CanKit.Adapter.ControlCAN.CanKitRegistration.Register();
            CanKit.Adapter.Kvaser.CanKitRegistration.Register();
            CanKit.Adapter.PCAN.CanKitRegistration.Register();
            CanKit.Adapter.SocketCAN.CanKitRegistration.Register();
            CanKit.Adapter.Vector.CanKitRegistration.Register();
            CanKit.Adapter.Virtual.CanKitRegistration.Register();
            CanKit.Adapter.ZLG.CanKitRegistration.Register();
        };

        repeat.Should().NotThrow();
    }

    [Fact]
    public void CanRegistryBootstrap_Throws_WhenAddingAfterFreeze()
    {
        _ = CanRegistry.Registry;

        Action lateAdd = () => CanRegistryBootstrap.AddAdapter("LateAdapter", static () => new DummyRegister());

        lateAdd.Should().Throw<InvalidOperationException>();
    }

    private sealed class DummyRegister : ICanRegister;
}
