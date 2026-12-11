# CanKit.Adapter.CANsub

CSS Electronics CANsub.2 / CANsub.4 (USB or Ethernet CAN FD interface) adapter for CanKit. It uses the device REST and
WebSocket API over TLS (verified against the CANsub root certificate), so no vendor driver or native library is
needed.

- Repository: https://github.com/pkuyo/CanKit
- Package: `CanKit.Adapter.CANsub`
- Depends on: `CanKit.Core`

## Install

```bash
dotnet add package CanKit.Core
dotnet add package CanKit.Adapter.CANsub
```

## Endpoint Format

- `cansub://<address>[:<port>]/<channel>`
  - `address`: device hostname (`<id>-usb.local`, `<id>-eth.local`) or IP address. With an IP address the
    certificate chain is verified, but not the hostname: any CANsub certificate is accepted for that IP, so use a
    hostname on untrusted networks. The device has IPv4 addresses only.
  - `channel`: 1 (CAN1) to 4. Defaults to 1.
  - `port`: HTTPS port, 443 unless set (in the address or as query `?port=<port>`).

## Quick Start

```csharp
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Abstractions.API.Common.Definitions;
using CanKit.Core;

using var bus = CanBus.Open("cansub://192.168.1.10/1",
    cfg => cfg.SetProtocolMode(CanProtocolMode.CanFd).Fd(500_000, 2_000_000));
bus.Transmit(CanFrame.Fd(0x123, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, BRS: true));
var frames = bus.Receive(10, timeOut: 100);
```

## Notes

- Bit timing is calculated for the 80 MHz CAN clock (80% sample point unless set). For classic CAN the device
  keeps its default data phase timing.
- Mask and range filters are programmed into the device. Mask bits set to 1 are compared (`AccMask`), as in the
  other adapters. A range that starts above the 11/29-bit ID range is rejected.
- `Transmit` queues frames in a send queue of 1024 frames. `timeOut` (ms) is how long to wait for queue space:
  0 queues what fits, a negative value waits indefinitely. It returns the number of frames queued.
- Error frames (bit, ACK, form, stuff, CRC) are reported through `ErrorFrameReceived` when error info is enabled.
- Work modes: Normal, ListenOnly (transmit throws), Echo (transmit acknowledgements from the device, `IsEcho = true`).
- Periodic transmit uses the software scheduler.
- `ReceiveTimestamp` is the device clock in microseconds since 2025-01-01 00:00 UTC (add 1735689600 s for Unix
  time). The clock starts at 2025-01-01 when the device powers up, unless it is set through the REST API or PTP.
- `BusState`, `ErrorCounters()` and `BusUsage()` read the status from the device (a blocking HTTPS request).
- Only one client can open a channel at a time.
- The device API version must match exactly (currently `05.00`): a new API version (major or minor) may change the
  API, so a new firmware API needs an adapter update.
- A lost connection (e.g. unplugged cable) is detected by TCP keep-alive and raised through `FaultOccurred` on .NET
  Framework and .NET 8+. .NET Core 3.1 to .NET 7 (end of life) are not supported for this: there, a lost connection
  may not be detected.

## Hardware Tests

Connect CAN1 and CAN2 of the CANsub (terminated) and set `CANSUB_ADDRESS` to its hostname or IP address (default
`localhost`) together with `CANKIT_TEST_ADAPTERS=CanKit.Adapter.CANsub`.
