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

- `cansub://<address>/<channel>`
  - `address`: device hostname (`<id>-usb.local`, `<id>-eth.local`) or IP address. With an IP address the
    certificate chain is verified, but not the hostname.
  - `channel`: 1 (CAN1) to 4. Defaults to 1.
  - Optional query `port` for a non-default HTTPS port.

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
- Mask and range filters are programmed into the device.
- Error frames (bit, ACK, form, stuff, CRC) are reported through `ErrorFrameReceived` when error info is enabled.
- Work modes: Normal, ListenOnly, Echo (transmit acknowledgements from the device, `IsEcho = true`).
- Periodic transmit uses the software scheduler.
- Only one client can open a channel at a time.
