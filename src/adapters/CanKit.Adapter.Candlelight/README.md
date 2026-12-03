# CanKit.Adapter.Candlelight

Candlelight USB-CAN adapter for CanKit using the Candle native library.

## Requirements

- Windows with a candlelight-compatible device and its WinUSB driver.
- `Candle.dll` on the native library search path or beside the application executable. The DLL is not included in this package. Use a process and DLL of matching architecture.

## Usage

```csharp
using CanKit.Abstractions.API.Can.Definitions;
using CanKit.Core;

using var bus = CanBus.Open("candlelight://0/0", cfg => cfg.Baud(500_000));
bus.Transmit(CanFrame.Classic(0x123, new byte[] { 0x11, 0x22 }));
foreach (var item in bus.Receive(1, 100))
	Console.WriteLine($"0x{item.CanFrame.ID:X}");
```

Endpoints use `candlelight://<device-index>/<channel-index>`; the channel defaults to zero. `candlelight://0#ch1` is also supported. Device indexes follow the current Candle device scan order and can change when devices are connected or disconnected. Enumerating `candlelight` reports channel zero for each discovered device without opening it; additional channels can be opened explicitly.

Each bus has a native receive staging queue and an async receive queue. Each queue holds up to 1024 frames by default; `SetAsyncBufferCapacity` changes the capacity of both queues. When either queue is full, its oldest frame is dropped to make room for the new frame. The native reader does not wait for slow subscribers, and device reader faults are still reported if the staging queue is full.

With `EnableErrorInfo()` configured and an `ErrorFrameReceived` subscriber, staging-queue drops and the device's gs_usb overflow flag are reported as `FrameErrorType.Controller` with `CanControllerStatus.RxOverflow` and receive direction. These notifications are delivered by the bus receive worker, not the shared device reader. They are synthetic: `Frame` and `DeviceTimeSpan` are absent, they do not distinguish the source or count lost frames, and multiple overflows can be coalesced. The flag is reported even if its associated frame is filtered, suppressed, or evicted. Error reporting requires device support for bus error reporting. Drops from the separate async receive queue are not reported by this event.

## Capabilities

The included native API exposes classic CAN only, with up to eight data bytes. Listen-only, one-shot transmission, error reporting, and hardware timestamps depend on the channel's capabilities. Software filtering and periodic transmission are available through CanKit's fallback options. The native API does not expose CAN FD, termination control, bus state, error counters, or bus load. The configured transmit timeout is not applied by Candle.dll. Timestamp values are device-relative microseconds when the device supports hardware timestamps; otherwise they may be zero. The underlying 32-bit timestamp wraps.

Receive echo confirmations are delivered in `ChannelWorkMode.Echo`; normal and listen-only modes omit transmit confirmations. Remote frames cannot retain a nonzero requested DLC in CanKit's frame representation.
