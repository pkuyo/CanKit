using CanKit.Abstractions.SPI.Factories;
using CanKit.Abstractions.SPI.Providers;
using CanKit.Abstractions.SPI.Registry.Core;
using CanKit.Abstractions.SPI.Registry.Core.Endpoints;
using CanKit.Core.Registry;

namespace CanKit.Adapter.Ixxat.Registers;

internal sealed class IxxatRegister : ICanRegisterFactory, ICanRegisterProviders, IRawRegisterEndpoint
{
    public (string FactoryId, ICanFactory Factory) Factory => ("Ixxat", new IxxatFactory());

    public IEnumerable<ICanModelProvider> Providers => [new IxxatProvider()];

    public RawEndpointRegistration Endpoint => new("ixxat", IxxatEndpoint.Open, IxxatEndpoint.Prepare)
    {
        Enumerate = IxxatEndpoint.Enumerate
    };
}
