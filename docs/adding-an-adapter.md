# Adding an adapter

This guide is a checklist for adding a new adapter package to CanKit. It describes how the existing adapters are built, using CANsub, Virtual, PCAN and Kvaser as references. Replace `X` with the adapter name throughout.

Since #47, adapters are registered statically at build time instead of being discovered by reflection. An adapter that does not ship the registration files below builds and passes tests that use project references, but it is **not registered when a consumer installs the NuGet package**.

## 1. Project layout and naming

Create the project under `src/adapters/CanKit.Adapter.X/`. The project name, assembly name and package ID are all `CanKit.Adapter.X`. The assembly name matters: project-reference builds derive the registration type from it (see section 4).

Typical files, following CANsub:

```
src/adapters/CanKit.Adapter.X/
  CanKit.Adapter.X.csproj
  CanKitRegistration.cs
  X.cs, XBus.cs, XEndpoint.cs, XFactory.cs, XProvider.cs, XTransceiver.cs
  Options.cs
  Definitions/XDeviceType.cs
  Registers/XRegister.cs
  Tests/TestDataProvider.cs
  Native/                 (only if the adapter calls a native library)
  buildTransitive/CanKit.Adapter.X.props
  README.md
```

## 2. Project file

`src/Directory.Build.props` applies to every project under `src/`. It sets the target frameworks `netstandard2.0;net8.0;net8.0-windows;net10.0;net10.0-windows`, C# 14, nullable, the analyzers, and `IsAotCompatible=true` for `net8.0` and later. Do not override these in the adapter project.

The adapter project itself sets the package metadata and references, as in `CanKit.Adapter.CANsub.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
    <PropertyGroup>
        <ImplicitUsings>enable</ImplicitUsings>
        <Version>$(CanKitAdapterXVersion)</Version>
        <Description>...</Description>
        <PackageTags>CAN;can bus;X;CanKit</PackageTags>
        <AssemblyVersion>1.0.0.0</AssemblyVersion>
        <FileVersion>$(CanKitSharedFileVersion)</FileVersion>
        <Authors>Pkuyo</Authors>
        <RepositoryUrl>https://github.com/pkuyo/CanKit</RepositoryUrl>
        <PackageReadmeFile>README.md</PackageReadmeFile>
        <Configurations>Debug;Release;Fake</Configurations>
        <Platforms>AnyCPU</Platforms>
    </PropertyGroup>

    <ItemGroup Condition="'$(UseLocalProjectReferences)'=='true'">
        <ProjectReference Include="..\..\core\CanKit.Core\CanKit.Core.csproj" />
    </ItemGroup>
    <ItemGroup Condition="'$(UseLocalProjectReferences)'!='true'">
        <PackageReference Include="CanKit.Core" Version="$(CanKitCoreDependencyVersion)" />
    </ItemGroup>

    <ItemGroup>
        <None Include="buildTransitive\**\*.*" Pack="true" PackagePath="buildTransitive\" />
        <None Include="README.md" Pack="true" PackagePath="" />
    </ItemGroup>
</Project>
```

- Keep both `buildTransitive` items. Without them the registration props are not part of the package.
- `AllowUnsafeBlocks` is optional (PCAN and Kvaser enable it for native structs).
- Add `<InternalsVisibleTo Include="CanKit.Tests" />` only if tests need internal members (CANsub and Kvaser do).

## 3. Static registration

Add `CanKitRegistration.cs` in the adapter's root namespace. Copy it from an existing adapter and change the names:

```csharp
using System.ComponentModel;
using System.Threading;
using CanKit.Adapter.X.Registers;
using CanKit.Core.Registry;

namespace CanKit.Adapter.X;

[EditorBrowsable(EditorBrowsableState.Never)]
public static class CanKitRegistration
{
    private static int _registered;

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0) return;
        CanRegistryBootstrap.AddAdapter("X", static () => new XRegister());
    }
}
```

Add `buildTransitive/CanKit.Adapter.X.props`:

```xml
<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <ItemGroup>
    <CanKitRegistrationType Include="CanKit.Adapter.X.CanKitRegistration" />
  </ItemGroup>
</Project>
```

When a consumer references the package, `CanKit.Core`'s `buildTransitive/CanKit.Core.targets` collects every `CanKitRegistrationType` item and generates `CanKit.Registrations.g.cs`, which calls each `Register()`. On .NET 5 and later this runs in a module initializer.

Not needed anymore:

- `buildTransitive/ILLink.Descriptors.xml` and `TrimmerRootDescriptor`. #47 removed them from all adapters.
- `CanKitAdapterAssemblyName` items. They belonged to the old mechanism and are ignored now.
- `[CanRegistryEntry]` on the register class. The attribute is obsolete and no longer scanned; using it produces warning CS0618.

## 4. Project-reference builds

Builds that use project references, such as `tests/CanKit.Tests` and the package smoke project with `UseLocalProjectReferences=true`, do not import the adapters' NuGet props. Instead they import `eng/CanKit.ProjectReferenceRegistration.targets`, which adds `<referenced dll name>.CanKitRegistration` for every referenced `CanKit.Adapter.*.dll`.

Because of this, tests can pass even when the package props are wrong. Always check registration through the packaged form as well (section 8).

## 5. Register class, endpoint and device type

The register class implements `ICanRegisterFactory`, `ICanRegisterProviders` and `IRawRegisterEndpoint`, as `Registers/CanSubRegister.cs` and `Registers/VirtualRegister.cs` do:

```csharp
internal sealed class XRegister : ICanRegisterFactory, ICanRegisterProviders, IRawRegisterEndpoint
{
    public (string FactoryId, ICanFactory Factory) Factory => ("X", new XFactory());
    public IEnumerable<ICanModelProvider> Providers => [new XProvider()];
    public RawEndpointRegistration Endpoint => new("x", XEndpoint.Open, XEndpoint.Prepare);
}
```

- The endpoint scheme is lowercase (`cansub`, `virtual`, `pcan`). `RawEndpointRegistration` also supports `Alias` (PCAN uses `pcanbasic` and `peak`) and `Enumerate` (Virtual, PCAN).
- Device types are registered in `Definitions/XDeviceType.cs`, for example `DeviceType.Register("CSS.CANsub")`.

## 6. Native interop

- Adapters that call a vendor library use `[DllImport]` on `static extern` methods, for example `[DllImport("PCANBasic.dll", EntryPoint = "CAN_Write")]`. Kvaser keeps the library names in `KvaserNativeLibraries` (`canlib32` on Windows, `libcanlib.so` on Linux).
- Wrap a missing or wrong-bitness library at the first native call: catch when `NativeLibraryLoad.IsFailure(ex)` is true and throw an adapter-specific exception with `CanKitErrorCode.NativeLibraryNotFound`, as Kvaser and PCAN do.
- Fake builds: the `Fake` configuration defines `FAKE`. Native adapters keep the real interop under `#if !FAKE` and provide fake implementations in `Native/*.Fake.cs` (Kvaser, PCAN).

## 7. AOT and trimming

- `IsAotCompatible` turns on the trim and AOT analyzers for the adapter, so AOT and trim problems show up as build warnings.
- Avoid reflection-based discovery, `Activator.CreateInstance`, `Type.GetType` with type names, and assembly scanning. Registration must go through `CanKitRegistration.Register()`.
- Declare native structs with explicit `StructLayout`, as PCAN does.

## 8. Repository wiring

| File | Change |
| --- | --- |
| `CanKit.sln` | Add the project and nest it under the `adapters` solution folder. |
| `CanKitAdapters.slnf` | Add the project path. |
| `eng/package-versions.props` | Add `CanKitAdapterXVersion`. |
| `eng/packages.json` | Add the package entry with `dependsOn: ["CanKit.Core"]`. |
| `eng/package-smoke/CanKit.PackageSmoke.csproj` | Add the adapter as `ProjectReference` and as `PackageReference`. |
| `eng/release-notes/CanKit.Adapter.X/<version>.md` | Add the package release notes. |
| `tests/CanKit.Tests/CanKit.Tests.csproj` | Add a `ProjectReference` to the adapter. |

`eng/scripts/Test-NuGetPackages.ps1` runs in the `pack_validate` job of the NuGet pipeline. It checks that every package in `eng/packages.json` was built, builds and runs the package smoke project against the freshly built packages, and publishes `eng/aot-smoke` as Native AOT and as a trimmed app. The AOT smoke project references only Core and Virtual, so it does not exercise a new adapter. To confirm that the package registers the adapter, restore a small consumer against the packed `.nupkg` files and check that the adapter's endpoint resolves.

## 9. Tests

- Put shared test data in `Tests/TestDataProvider.cs` in the namespace `CanKit.Adapter.X.Tests`. `TestCaseProvider` loads the assembly named by `CANKIT_TEST_ADAPTERS` and instantiates `<assembly>.Tests.TestDataProvider`.
- Run the adapter's tests with `CANKIT_TEST_ADAPTERS=CanKit.Adapter.X dotnet test -c Fake` for hardware-free runs, or `-c Release` against hardware.
- Add adapter-specific tests under `tests/CanKit.Tests/TestCases/`, as `CanSubAdapterTests.cs` does.
- Most adapters have their own workflow in `.github/workflows/` (for example `kvaser-ci.yml`) that runs the tests with `CANKIT_TEST_ADAPTERS` set. CANsub has none.

## 10. Documentation

- `README.md` in the adapter folder. It is packed as the package readme.
- Root `README.md` (and `README_CN.md`): add the adapter to the adapter list, the `dotnet add package` list and the endpoint examples.
- `CHANGELOG.md`: add an entry under the current version.

## Pre-PR checklist

- [ ] `CanKitRegistration.cs` exists and calls `CanRegistryBootstrap.AddAdapter`.
- [ ] `buildTransitive/CanKit.Adapter.X.props` contains `CanKitRegistrationType`, and the csproj packs `buildTransitive`.
- [ ] No `ILLink.Descriptors.xml`, `CanKitAdapterAssemblyName` or `[CanRegistryEntry]`.
- [ ] The packed `.nupkg` contains `buildTransitive/CanKit.Adapter.X.props`.
- [ ] A consumer that references the packed packages resolves the adapter's endpoint scheme.
- [ ] `dotnet build` shows no trim or AOT analyzer warnings (IL2xxx/IL3xxx) and no CS0618 from `[CanRegistryEntry]`.
- [ ] Solution, solution filter, versions, `packages.json`, package smoke and tests are updated.
- [ ] Tests pass with `CANKIT_TEST_ADAPTERS` set, in `Fake` and, where possible, against hardware.
- [ ] README files, release notes and `CHANGELOG.md` are updated.
