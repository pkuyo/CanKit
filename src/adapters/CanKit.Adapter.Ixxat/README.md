# CanKit.Adapter.Ixxat

Use Ixxat CAN interfaces on Windows through the native HMS VCI V4 driver.

## Setup

Install the [HMS VCI V4 Windows driver](https://support.hms-networks.com/hc/en-us/articles/6369431122194-Downloading-VCI-Driver-for-Windows)
and add the adapter package to the application.

```sh
dotnet add package CanKit.Adapter.Ixxat
```

Classic CAN uses `vcinpl.dll`. CAN FD uses `vcinpl2.dll`. Discovery uses `vcinpl.dll`.
The driver must match the process architecture. The package contains no vendor binaries
and requires no managed VCI wrapper.

## Channels

`ixxat://<device>/<channel>` uses the zero-based VCI enumeration index and the
zero-based CAN controller index on that device. Device order may change when
interfaces are reconnected. Check the discovered endpoints before transmitting.

```csharp
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Core;
using CanKit.Core.Endpoints;

foreach (var entry in BusEndpointEntry.Enumerate("ixxat"))
    Console.WriteLine($"{entry.Endpoint} {entry.Title}");

using var bus = CanBus.Open("ixxat://0/0", cfg => cfg.Baud(500_000));
bus.Transmit(CanFrame.Classic(0x123, new byte[] { 1, 2, 3 }));
foreach (var rx in bus.Receive(1, 100))
{
    using var frame = rx.CanFrame;
    Console.WriteLine($"0x{frame.ID:X} {frame.Len} bytes");
}
```

For a CAN FD controller use `CanBus.Open("ixxat://0/0", cfg => cfg.Fd(500_000, 2_000_000))`.
The equivalent typed helper is `CanKit.Adapter.Ixxat.Ixxat.Open(0, 0, cfg => cfg.Fd(500_000, 2_000_000))`.

## Supported settings

| Phase | Presets in kbit/s |
| --- | --- |
| Classic CAN | 10, 20, 50, 100, 125, 250, 500, 666.667 (also accepted as 667), 800, 1000 |
| CAN FD arbitration | 250, 500, 1000 |
| CAN FD data | 500, 1000, 2000, 4000, 5000, 8000 |

Supply rates in bit/s. VCI checks the selected controller's capabilities.
Custom clocks, sample points and raw timing segments are unsupported.
CAN FD payloads are zero-padded to the next valid DLC length.

- Normal, listen-only and self-reception (echo) modes. Listen-only rejects transmission.
- Software mask and range filters. Software periodic transmission is enabled by default.
- Device timestamps, optional error notifications via `EnableErrorInfo()` and `ErrorFrameReceived`.
- `ClearBuffer()` drains the receive queues. `Reset()` stops and restarts the controller.
- No native bus load, error counters, termination or retry configuration. Bus state is reported as unknown.

## Testing

The Fake configuration connects channels 0 and 1 of one simulated device.
It requires no driver. Run from the repository root in PowerShell.

```powershell
$env:CANKIT_TEST_ADAPTERS = 'CanKit.Adapter.Ixxat'
dotnet test --project tests/CanKit.Tests/CanKit.Tests.csproj -c Fake -f net10.0
```

For hardware validation use a dedicated, terminated test bus connecting the two
CAN FD channels on device 0. Check the endpoint order before running the same
command with `-c Release`. The shared tests actively transmit frames at 500 kbit/s
and use 2 Mbit/s for the FD data phase.
