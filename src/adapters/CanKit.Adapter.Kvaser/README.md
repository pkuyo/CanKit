# CanKit.Adapter.Kvaser

Kvaser CANlib adapter for CanKit. Provides a unified .NET API to Kvaser devices via CANlib.

- Repository: https://github.com/pkuyo/CanKit
- Package: `CanKit.Adapter.Kvaser`
- Depends on: `CanKit.Core`

## Requirements

- Install Kvaser CANlib drivers/runtime from Kvaser (Windows and Linux).
- Windows loads `canlib32`; Linux loads `libcanlib.so`.
- Ensure CANlib is installed and the runtime is available on the machine.
简体中文
- 需要安装 Kvaser CANlib 驱动/运行库（Windows 与 Linux）。
- Windows 加载 `canlib32`，Linux 加载 `libcanlib.so`。
- 请确认目标机器已安装并能加载 CANlib 运行库。
## Install

```bash
# Core + Kvaser adapter
dotnet add package CanKit.Core
dotnet add package CanKit.Adapter.Kvaser
```

## Endpoint Formats

- `kvaser://0` (open by channel number)
- `kvaser://?ch=1` (query parameter)

## Quick Start

```csharp
using CanKit.Core;
using CanKit.Core.Definitions;

// Open Kvaser channel 0 at 500 kbps (Classical CAN)
using var bus = CanBus.Open("kvaser://0", cfg => cfg.Baud(500_000));

// Send a frame
var tx = CanFrame.Classic(0x321, new byte[] { 0xAA, 0xBB });
bus.Transmit(tx);

// Receive
foreach (var rx in bus.Receive(1, 100))
{
    var f = rx.CanFrame;
    Console.WriteLine($"RX 0x{f.ID:X} dlc={f.Dlc}");
}
```

## Bus Usage (Bus Load)

- Before calling `BusUsage()`, you must request statistics and wait briefly; or simply use `BusUsageAsync()` which handles the request + wait.

```csharp
var kbus = (CanKit.Adapter.Kvaser.KvaserBus)bus;

// Option 1: manual request + read
kbus.RequestBusUsage();
await Task.Delay(250);
var load1 = kbus.BusUsage();

// Option 2: async helper
var load2 = await kbus.BusUsageAsync();
```

## Discover Endpoints

```csharp
using CanKit.Core.Endpoints;

foreach (var ep in BusEndpointEntry.Enumerate("kvaser"))
{
    Console.WriteLine($"{ep.Title}: {ep.Endpoint}");
}
```

## Notes

- Bit timing and FD support depend on the device and CANlib capabilities.
- With `EnableErrorInfo()`, HW/SW receive overruns flagged by CANlib are reported via `ErrorFrameReceived` (`ControllerStatus.RxOverflow`). Each report is a loss indication, not a lost-frame count.
- After a native receive failure, dispose the bus and open a new one; `Reset()` does not restart reception.

## Controller status

`BusState` maps the status flags returned by a successful `canReadStatus` call.
A failed query reports `Unknown`, even if output flags appear active. A query
returns the driver's latest known status, not a complete transition history.
Neither `Unknown` nor a successful `Reset()` call confirms bus-off recovery.

See [CANlib canReadStatus](https://kvaser.com/canlib-webhelp/group___c_a_n.htm).
