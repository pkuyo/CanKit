using CanKit.Abstractions.Attributes;
using CanKit.Abstractions.SPI.Factories;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Abstractions.SPI.Registry.Core;
using CanKit.Abstractions.SPI.Registry.Core.Endpoints;
using CanKit.Core.Registry;

namespace CanKit.Adapter.CANsub.Registers;

[CanRegistryEntry(CanRegistryEntryKind.Adapter, "CANsub")]
internal sealed class CanSubRegister : ICanRegisterFactory, ICanRegisterProviders, IRawRegisterEndpoint
{
    public (string FactoryId, ICanFactory Factory) Factory => ("CANsub", new CanSubFactory());

    public IEnumerable<ICanModelProvider> Providers => [new CanSubProvider()];

    public RawEndpointRegistration Endpoint => new("cansub", CanSubEndpoint.Open, CanSubEndpoint.Prepare);
}
